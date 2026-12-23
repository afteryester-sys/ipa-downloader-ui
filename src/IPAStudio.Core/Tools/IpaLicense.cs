using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace IPAStudio.Core.Tools;

/// <summary>
/// What an IPA carries in the way of a FairPlay licence, which decides whether the app
/// will actually start once installed.
/// </summary>
/// <param name="HasMetadata">
/// Whether <c>iTunesMetadata.plist</c> is present at the archive root. installd reads the
/// account identity from it; without it the app is installed unlicensed.
/// </param>
/// <param name="SinfCount">How many <c>.sinf</c> licence blobs the archive contains.</param>
/// <param name="RequiredSinfPaths">
/// The main executable's blob path, taken from the app's own <c>SC_Info/Manifest.plist</c>.
///
/// Only the main binary is counted. The manifest also lists a replication path for every
/// framework and extension in the bundle, but the store issues a single blob for the app and
/// those nested paths are where the device copies it to, not separate licences that were
/// meant to be in the archive. Counting them made every normal IPA look nine tenths
/// unlicensed — 1/11, 1/41, 1/123 — and buried the one case that is genuinely broken.
/// </param>
/// <param name="MissingSinfPaths">
/// Those of <paramref name="RequiredSinfPaths"/> that are absent from the archive. Advisory
/// only: see the remarks on <see cref="IpaLicense"/> for why this does not block an install.
/// </param>
/// <param name="ReadError">Set when the archive could not be examined at all.</param>
public sealed record IpaLicenseReport(
    bool HasMetadata,
    int SinfCount,
    string? AppleId,
    string? AccountDsId,
    IReadOnlyList<string> RequiredSinfPaths,
    IReadOnlyList<string> MissingSinfPaths,
    string? ReadError,
    bool HasProvisioningProfile = false)
{
    /// <summary>
    /// True when the archive is definitely missing the licence, so the app would install
    /// cleanly and then refuse to launch.
    ///
    /// Deliberately narrow: it covers only the two unambiguous cases (no metadata at all, or
    /// not a single blob anywhere), UNLESS the archive has a valid provisioning profile
    /// (enterprise / ad-hoc / developer signed).
    /// </summary>
    public bool IsDefinitelyUnlicensed =>
        ReadError is null
        && !HasProvisioningProfile
        && (!HasMetadata || SinfCount == 0);

    /// <summary>
    /// True when the archive carries blobs but not the one the manifest names for the main
    /// executable. Rare, and unlike the framework paths this genuinely should stop it running.
    /// </summary>
    public bool IsPartiallyLicensed =>
        ReadError is null
        && !HasProvisioningProfile
        && SinfCount > 0
        && MissingSinfPaths.Count > 0;

    /// <summary>One log line describing what was found.</summary>
    public string Describe()
    {
        if (ReadError is not null) return $"licence check skipped: {ReadError}";

        if (HasProvisioningProfile)
            return $"provisioning profile: yes, iTunesMetadata.plist: {(HasMetadata ? "yes" : "NO")}";

        var who = AppleId is not null ? $", account {AppleId}"
                : AccountDsId is not null ? $", DSID {AccountDsId}"
                : "";

        var required = RequiredSinfPaths.Count > 0 ? $"/{RequiredSinfPaths.Count}" : "";
        var missing = MissingSinfPaths.Count > 0
            ? $", missing: {string.Join(", ", MissingSinfPaths.Take(4))}"
            : "";

        return $"iTunesMetadata.plist: {(HasMetadata ? "yes" : "NO")}, " +
               $"sinf: {SinfCount}{required}{missing}{who}";
    }
}

/// <summary>
/// Single-pass inspection result bundling both the FairPlay licence report and the
/// pre-built XML <c>client_options</c> plist for <c>instproxy_install</c>, plus archive size
/// estimates used for Johnson's rule batch ordering.
/// </summary>
public sealed record IpaInstallInspection(
    IpaLicenseReport License,
    string ClientOptionsXml,
    long UncompressedSizeBytes,
    int EntryCount);

/// <summary>
/// Reads the FairPlay licence parts out of an IPA.
///
/// Apps from the App Store are encrypted, and the key material does not travel inside the
/// signed bundle: it sits beside it as <c>iTunesMetadata.plist</c> at the archive root and
/// one <c>SC_Info/*.sinf</c> blob per encrypted binary. ideviceinstaller lifts both out of
/// the archive and passes them to installd as the <c>iTunesMetadata</c> and
/// <c>ApplicationSINF</c> install options; installd stores them in the app container, where
/// fairplayd needs them at every launch.
///
/// When they are absent the install still reports success — the bundle's Apple signature is
/// intact, and that is all installd checks — and the app then dies immediately on launch,
/// with nothing on screen to say why. Detecting it here is what turns that into a message.
///
/// Everything is read from the zip directory and a couple of small entries, so this is cheap
/// even on a multi-gigabyte archive: no entry is decompressed except the two plists.
///
/// The blobs are per-binary and cannot be derived from one another, so nothing here tries to
/// repair an archive — a licence that was never downloaded can only be fetched again. The
/// point of this type is to say so before half a gigabyte is pushed to a phone.
/// </summary>
public static partial class IpaLicense
{
    private const string MetadataEntry = "iTunesMetadata.plist";
    private const int InspectionCacheMaxEntries = 64;

    private static readonly ConcurrentDictionary<(string FullPath, long Length, long LastWriteTicks), IpaInstallInspection>
        InspectionCache = new();

    /// <summary>
    /// Cached wrapper around <see cref="InspectAndBuildClientOptions"/> keyed by file path,
    /// length, and last-write timestamp so repeated checks on the same IPA avoid re-opening the ZIP.
    /// </summary>
    public static IpaInstallInspection InspectAndBuildClientOptionsCached(string ipaPath)
    {
        try
        {
            var fullPath = Path.GetFullPath(ipaPath);
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
                return InspectAndBuildClientOptions(ipaPath);

            var key = (fullPath, fi.Length, fi.LastWriteTimeUtc.Ticks);
            if (InspectionCache.TryGetValue(key, out var cached))
                return cached;

            var inspected = InspectAndBuildClientOptions(fullPath);
            if (inspected.License.ReadError is null)
            {
                if (InspectionCache.Count >= InspectionCacheMaxEntries)
                    InspectionCache.Clear();
                InspectionCache[key] = inspected;
            }
            return inspected;
        }
        catch
        {
            return InspectAndBuildClientOptions(ipaPath);
        }
    }

    /// <summary>
    /// Opens the IPA ZIP once to collect the FairPlay licence report, the Base64 XML
    /// <c>client_options</c> plist (<c>iTunesMetadata</c> + main <c>ApplicationSINF</c>),
    /// and basic archive stats for scheduling. Never throws.
    /// </summary>
    public static IpaInstallInspection InspectAndBuildClientOptions(string ipaPath)
    {
        byte[]? metadataBytes = null;
        byte[]? sinfBytes = null;
        long uncompressedTotal = 0;
        int entryCount = 0;

        try
        {
            using var zip = ZipFile.OpenRead(ipaPath);

            var hasMetadata = false;
            var hasProvisioningProfile = false;
            string? appleId = null;
            string? dsId = null;
            var sinfEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ZipArchiveEntry? manifest = null;
            ZipArchiveEntry? bestSinf = null;
            var bestSinfDepth = int.MaxValue;
            string? bundleRoot = null;

            foreach (var entry in zip.Entries)
            {
                entryCount++;
                if (entry.Length > 0) uncompressedTotal += entry.Length;

                var name = entry.FullName.Replace('\\', '/');

                if (!hasProvisioningProfile && name.EndsWith("embedded.mobileprovision", StringComparison.OrdinalIgnoreCase))
                {
                    hasProvisioningProfile = true;
                }

                if (!hasMetadata && name.Equals(MetadataEntry, StringComparison.OrdinalIgnoreCase))
                {
                    hasMetadata = true;
                    if (entry.Length is > 0 and < 4 * 1024 * 1024)
                    {
                        metadataBytes = ReadEntryBytesSafe(entry);
                        (appleId, dsId) = ParseAccountFromBytes(metadataBytes);
                    }
                    else
                    {
                        (appleId, dsId) = ReadAccount(entry);
                    }
                    continue;
                }

                if (name.EndsWith(".sinf", StringComparison.OrdinalIgnoreCase))
                {
                    sinfEntries.Add(name);

                    if (name.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase) &&
                        name.Contains("/SC_Info/", StringComparison.OrdinalIgnoreCase) &&
                        entry.Length is > 0 and < 2 * 1024 * 1024)
                    {
                        var depth = name.Count(c => c == '/');
                        if (bestSinf is null || (depth == 3 && bestSinfDepth != 3))
                        {
                            bestSinf = entry;
                            bestSinfDepth = depth;
                        }
                    }
                }

                var root = BundleRootOf(name);
                if (root is not null && (bundleRoot is null || root.Length < bundleRoot.Length))
                    bundleRoot = root;

                if (name.EndsWith("/SC_Info/Manifest.plist", StringComparison.OrdinalIgnoreCase))
                {
                    var root2 = BundleRootOf(name);
                    if (manifest is null || (root2 is not null && root2.Length <= (bundleRoot?.Length ?? int.MaxValue)))
                        manifest = entry;
                }
            }

            if (bestSinf is not null)
                sinfBytes = ReadEntryBytesSafe(bestSinf);

            var required = manifest is not null && bundleRoot is not null
                ? ReadRequiredSinfPaths(manifest, bundleRoot)
                : Array.Empty<string>();

            var missing = required
                .Where(p => !sinfEntries.Contains(p))
                .ToArray();

            var report = new IpaLicenseReport(
                HasMetadata: hasMetadata,
                SinfCount: sinfEntries.Count,
                AppleId: appleId,
                AccountDsId: dsId,
                RequiredSinfPaths: required,
                MissingSinfPaths: missing,
                ReadError: null,
                HasProvisioningProfile: hasProvisioningProfile);

            return new IpaInstallInspection(
                report,
                BuildClientOptionsXmlFromBytes(metadataBytes, sinfBytes),
                uncompressedTotal,
                entryCount);
        }
        catch (Exception ex)
        {
            var report = new IpaLicenseReport(
                HasMetadata: false,
                SinfCount: 0,
                AppleId: null,
                AccountDsId: null,
                RequiredSinfPaths: Array.Empty<string>(),
                MissingSinfPaths: Array.Empty<string>(),
                ReadError: ex.Message,
                HasProvisioningProfile: false);

            return new IpaInstallInspection(
                report,
                BuildClientOptionsXmlFromBytes(null, null),
                uncompressedTotal,
                entryCount);
        }
    }

    /// <summary>
    /// Formats XML <c>client_options</c> plist from raw <c>iTunesMetadata.plist</c> and
    /// <c>ApplicationSINF</c> bytes using Base64 &lt;data&gt;.
    /// </summary>
    public static string BuildClientOptionsXmlFromBytes(byte[]? metadataBytes, byte[]? sinfBytes)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\">");
        sb.AppendLine("<dict>");

        if (metadataBytes is { Length: > 0 })
        {
            sb.AppendLine("  <key>iTunesMetadata</key>");
            sb.Append("  <data>").Append(Convert.ToBase64String(metadataBytes)).AppendLine("</data>");
        }

        if (sinfBytes is { Length: > 0 })
        {
            sb.AppendLine("  <key>ApplicationSINF</key>");
            sb.Append("  <data>").Append(Convert.ToBase64String(sinfBytes)).AppendLine("</data>");
        }

        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");
        return sb.ToString();
    }

    private static byte[]? ReadEntryBytesSafe(ZipArchiveEntry entry)
    {
        try
        {
            using var s = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(Math.Max(0, entry.Length), int.MaxValue));
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static (string? AppleId, string? DsId) ParseAccountFromBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return (null, null);
        try
        {
            if (BinaryPlist.LooksBinary(bytes))
            {
                var plist = BinaryPlist.Parse(bytes);
                if (plist is not null)
                {
                    var appleId = BinaryPlist.FindString(plist, "apple-id", "appleId", "userName", "AppleID");
                    var dsId = BinaryPlist.FindString(plist, "DSPersonID", "dsPersonId", "ds-person-id");
                    return (appleId, dsId);
                }
            }

            var text = Encoding.UTF8.GetString(bytes);
            string? xmlAppleId = null, xmlDsId = null;
            foreach (var m in MetadataFieldRegex().Matches(text).Cast<Match>())
            {
                var value = m.Groups["v"].Value;
                if (m.Groups["k"].Value.Equals("appleId", StringComparison.OrdinalIgnoreCase))
                    xmlAppleId ??= value;
                else
                    xmlDsId ??= value;
            }
            return (xmlAppleId, xmlDsId);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Paths inside <c>Manifest.plist</c>. Matching on the raw bytes rather than parsing the
    /// plist deliberately: Apple ships this file as a binary plist in some builds and XML in
    /// others, and in both forms the paths are stored as plain ASCII, so one scan reads both
    /// without a format-specific parser. The surrounding framing bytes (a bplist length
    /// marker, or "&lt;string&gt;") fall outside the character class and bound each match.
    /// </summary>
    [GeneratedRegex(@"(?:[A-Za-z0-9._+\- ]+/)*SC_Info/[A-Za-z0-9._+\- ]+\.sinf",
        RegexOptions.ExplicitCapture)]
    private static partial Regex SinfPathRegex();

    /// <summary>appleId / dsPersonId out of the metadata plist, which ipatool writes as XML.</summary>
    [GeneratedRegex(@"<key>\s*(?<k>appleId|dsPersonId|DSPersonID)\s*</key>\s*<(?:string|integer)>\s*(?<v>[^<]+?)\s*</(?:string|integer)>",
        RegexOptions.IgnoreCase)]
    private static partial Regex MetadataFieldRegex();

    /// <summary>
    /// True when the archive on disk was fetched by a different Apple ID than
    /// <paramref name="signedInEmail"/>, with the account it does belong to reported in
    /// <paramref name="licensedTo"/>.
    ///
    /// A FairPlay licence is issued to exactly one account, so such a file is worthless to
    /// the account signed in now — it cannot be decrypted on that phone. The archives on
    /// disk are matched by store id alone, which is blind to who downloaded them, so this
    /// is what keeps one account's file from standing in for another's.
    ///
    /// Deliberately answers false whenever either side is unknown: no signed-in account,
    /// no account recorded in the archive, or an archive that cannot be read. Only a
    /// readable, genuine disagreement counts, so files that predate this check and files
    /// on a broken disk keep working exactly as before.
    /// </summary>
    public static bool BelongsToAnotherAccount(string ipaPath, string? signedInEmail, out string? licensedTo)
    {
        licensedTo = null;
        if (string.IsNullOrWhiteSpace(signedInEmail)) return false;

        // Inspect never throws, so there is nothing to catch here.
        var report = Inspect(ipaPath);
        if (string.IsNullOrWhiteSpace(report.AppleId)) return false;
        if (string.Equals(report.AppleId, signedInEmail, StringComparison.OrdinalIgnoreCase)) return false;

        licensedTo = report.AppleId;
        return true;
    }

    /// <summary>
    /// Examines an IPA. Never throws: an unreadable archive yields a report with
    /// <see cref="IpaLicenseReport.ReadError"/> set, because a failed licence check must not
    /// be able to stop a download or an install that would otherwise have worked.
    /// </summary>
    public static IpaLicenseReport Inspect(string ipaPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(ipaPath);

            var hasMetadata = false;
            var hasProvisioningProfile = false;
            string? appleId = null;
            string? dsId = null;
            var sinfEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ZipArchiveEntry? manifest = null;
            string? bundleRoot = null;

            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');

                if (!hasProvisioningProfile && name.EndsWith("embedded.mobileprovision", StringComparison.OrdinalIgnoreCase))
                {
                    hasProvisioningProfile = true;
                }

                if (!hasMetadata && name.Equals(MetadataEntry, StringComparison.OrdinalIgnoreCase))
                {
                    hasMetadata = true;
                    (appleId, dsId) = ReadAccount(entry);
                    continue;
                }

                if (name.EndsWith(".sinf", StringComparison.OrdinalIgnoreCase))
                    sinfEntries.Add(name);

                // The shortest "Payload/<name>.app/" prefix is the app itself; longer ones
                // belong to nested bundles such as extensions or a watch app.
                var root = BundleRootOf(name);
                if (root is not null && (bundleRoot is null || root.Length < bundleRoot.Length))
                    bundleRoot = root;

                if (name.EndsWith("/SC_Info/Manifest.plist", StringComparison.OrdinalIgnoreCase))
                {
                    var root2 = BundleRootOf(name);
                    // Keep the main bundle's manifest; it lists the nested blobs too.
                    if (manifest is null || (root2 is not null && root2.Length <= (bundleRoot?.Length ?? int.MaxValue)))
                        manifest = entry;
                }
            }

            var required = manifest is not null && bundleRoot is not null
                ? ReadRequiredSinfPaths(manifest, bundleRoot)
                : Array.Empty<string>();

            var missing = required
                .Where(p => !sinfEntries.Contains(p))
                .ToArray();

            return new IpaLicenseReport(
                HasMetadata: hasMetadata,
                SinfCount: sinfEntries.Count,
                AppleId: appleId,
                AccountDsId: dsId,
                RequiredSinfPaths: required,
                MissingSinfPaths: missing,
                ReadError: null,
                HasProvisioningProfile: hasProvisioningProfile);
        }
        catch (Exception ex)
        {
            return new IpaLicenseReport(
                HasMetadata: false,
                SinfCount: 0,
                AppleId: null,
                AccountDsId: null,
                RequiredSinfPaths: Array.Empty<string>(),
                MissingSinfPaths: Array.Empty<string>(),
                ReadError: ex.Message,
                HasProvisioningProfile: false);
        }
    }

    /// <summary>"Payload/Foo.app/Bar/Baz" -> "Payload/Foo.app/", else null.</summary>
    private static string? BundleRootOf(string entryName)
    {
        const string payload = "Payload/";
        if (!entryName.StartsWith(payload, StringComparison.OrdinalIgnoreCase)) return null;

        var appIdx = entryName.IndexOf(".app/", payload.Length, StringComparison.OrdinalIgnoreCase);
        return appIdx < 0 ? null : entryName[..(appIdx + ".app/".Length)];
    }

    /// <summary>
    /// Bundle-relative SinfPaths from Manifest.plist, rebased onto the archive so they can be
    /// compared with entry names directly.
    /// </summary>
    private static string[] ReadRequiredSinfPaths(ZipArchiveEntry manifest, string bundleRoot)
    {
        try
        {
            // Manifest.plist is a few hundred bytes; the cap only guards against a corrupt
            // header claiming something absurd.
            using var stream = manifest.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer, 64 * 1024);
            if (buffer.Length > 1 << 20) return Array.Empty<string>();

            // Latin1 maps every byte to a character one-for-one, so binary framing cannot
            // swallow or merge the ASCII path bytes the way a UTF-8 decode might.
            var text = Encoding.Latin1.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);

            return SinfPathRegex().Matches(text)
                .Select(m => m.Value.TrimStart('/'))
                // Keep only the main executable's own blob: "SC_Info/<App>.sinf" sits at the
                // bundle root, whereas a replication path always descends through a nested
                // bundle first ("Frameworks/X.framework/SC_Info/X.sinf"). Matching on that
                // shape works for both plist encodings, unlike scoping the scan to the
                // SinfPaths array, whose key is not adjacent to its values in a binary plist.
                .Where(p => p.StartsWith("SC_Info/", StringComparison.OrdinalIgnoreCase))
                .Select(p => bundleRoot + p)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            // A manifest we cannot read simply means the per-binary list is unknown; the
            // blob count still tells us whether there is a licence at all.
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Reads the account the licence was issued to, for the log. Only used to explain a
    /// mismatch after the fact, so a plist this cannot parse is not an error.
    /// </summary>
    private static (string? AppleId, string? DsId) ReadAccount(ZipArchiveEntry entry)
    {
        try
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            if (bytes.Length == 0) return (null, null);

            // 1. Binary plist format ("bplist00") written by official App Store packaging
            if (BinaryPlist.LooksBinary(bytes))
            {
                var plist = BinaryPlist.Parse(bytes);
                if (plist is not null)
                {
                    var appleId = BinaryPlist.FindString(plist, "apple-id", "appleId", "userName", "AppleID");
                    var dsId = BinaryPlist.FindString(plist, "DSPersonID", "dsPersonId", "ds-person-id");
                    return (appleId, dsId);
                }
            }

            // 2. XML plist format (text-based)
            var text = Encoding.UTF8.GetString(bytes);
            string? xmlAppleId = null, xmlDsId = null;
            foreach (var m in MetadataFieldRegex().Matches(text).Cast<Match>())
            {
                var value = m.Groups["v"].Value;
                if (m.Groups["k"].Value.Equals("appleId", StringComparison.OrdinalIgnoreCase))
                    xmlAppleId ??= value;
                else
                    xmlDsId ??= value;
            }
            return (xmlAppleId, xmlDsId);
        }
        catch
        {
            return (null, null);
        }
    }
}
