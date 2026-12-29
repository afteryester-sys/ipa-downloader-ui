using System.Reflection;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>
/// Loads the bundled catalog (Apps_ID_List.txt from the IPA_Downloader repo,
/// ~570 apps in "Name: AppStoreID" format) and enriches it with metadata and
/// icons from the public iTunes Lookup API. Results are cached on disk so the
/// catalog appears instantly on subsequent launches.
/// </summary>
public sealed class CatalogService
{
    private const string ResourceName = "IPAStudio.Core.Resources.Apps_ID_List.txt";
    private const int LookupBatchSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly ToolLocator _tools;
    private readonly HttpClient _http;
    private readonly AuthService _auth;

    public CatalogService(ToolLocator tools, HttpClient http, AuthService auth)
    {
        _tools = tools;
        _http = http;
        _auth = auth;
    }

    /// <summary>Raised for each batch of apps whose metadata was refreshed.</summary>
    public event EventHandler<IReadOnlyList<AppEntry>>? MetadataUpdated;

    /// <summary>
    /// Parses the embedded catalog file into bare entries (name + ID), sorted by name.
    /// </summary>
    public IReadOnlyList<AppEntry> LoadBundledCatalog()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource not found: {ResourceName}");
        using var reader = new StreamReader(stream);

        var entries = new List<AppEntry>();
        while (reader.ReadLine() is { } line)
        {
            var idx = line.LastIndexOf(':');
            if (idx <= 0) continue;

            var name = line[..idx].Trim();
            if (!long.TryParse(line[(idx + 1)..].Trim(), out var id)) continue;

            entries.Add(new AppEntry { Name = name, AppStoreId = id });
        }

        return entries
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The catalog as the user sees it: the bundled list plus anything they added by
    /// hand from the download screen.
    ///
    /// User entries win on a duplicate id so a hand-added app keeps the name the user
    /// saw when adding it.
    /// </summary>
    public IReadOnlyList<AppEntry> LoadCatalog()
    {
        var entries = LoadBundledCatalog().ToList();
        var user = LoadUserCatalog();
        if (user.Count == 0) return entries;

        var byId = new Dictionary<long, AppEntry>();
        foreach (var entry in entries) byId[entry.AppStoreId] = entry;
        foreach (var entry in user) byId[entry.AppStoreId] = entry;

        return byId.Values
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Reads the hand-added apps. Returns empty when absent or unreadable.</summary>
    public IReadOnlyList<AppEntry> LoadUserCatalog()
    {
        if (!File.Exists(_tools.UserCatalogFile)) return Array.Empty<AppEntry>();
        try
        {
            using var stream = File.OpenRead(_tools.UserCatalogFile);
            var stored = JsonSerializer.Deserialize<List<UserApp>>(stream, JsonOptions);
            if (stored is null) return Array.Empty<AppEntry>();

            return stored
                .Where(a => a.AppStoreId > 0 && !string.IsNullOrWhiteSpace(a.Name))
                .Select(a => new AppEntry
                {
                    Name = a.Name!,
                    AppStoreId = a.AppStoreId,
                    BundleId = a.BundleId,
                    IconUrl = a.IconUrl,
                    IconUrlLarge = a.IconUrlLarge,
                    Category = a.Category,
                    LatestVersion = a.LatestVersion,
                    Developer = a.Developer,
                    FileSizeBytes = a.FileSizeBytes,
                    MinimumOsVersion = a.MinimumOsVersion,
                })
                .ToList();
        }
        catch
        {
            return Array.Empty<AppEntry>(); // Corrupt file: behave as if empty.
        }
    }

    /// <summary>True when the id is already in the catalog (bundled or hand-added).</summary>
    public bool IsInCatalog(long appStoreId)
        => LoadBundledCatalog().Any(e => e.AppStoreId == appStoreId)
           || LoadUserCatalog().Any(e => e.AppStoreId == appStoreId);

    /// <summary>
    /// Adds an app to the user catalog and pins its icon so it renders immediately.
    /// Returns false when it was already present.
    /// </summary>
    public async Task<bool> AddToUserCatalogAsync(AppEntry entry, CancellationToken ct = default)
    {
        if (IsInCatalog(entry.AppStoreId)) return false;

        _tools.EnsureFolders();

        var stored = LoadUserCatalog().Select(UserApp.From).ToList();
        stored.Add(UserApp.From(entry));

        await using (var stream = File.Create(_tools.UserCatalogFile))
        {
            await JsonSerializer.SerializeAsync(stream, stored, JsonOptions, ct).ConfigureAwait(false);
        }

        // Pin the icon now, while we still hold the artwork URL from the lookup that
        // found this app. Without this the entry would sit icon-less until the next
        // full metadata refresh.
        await TryPinIconAsync(entry, ct).ConfigureAwait(false);
        return true;
    }

    private readonly SemaphoreSlim _catalogGate = new(1, 1);

    /// <summary>
    /// Inspects a downloaded .ipa file, extracts its real display name, bundle ID, version,
    /// Store ID, and icon, and adds or enriches the entry in the user catalog (user-apps.json).
    /// Thread-safe and atomic.
    /// </summary>
    public async Task<AppEntry?> EnrichFromIpaAsync(string ipaPath, long fallbackId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ipaPath) || !File.Exists(ipaPath)) return null;

        _tools.EnsureFolders();

        // 1. Read IPA metadata (concise display name, bundle id, version, store id)
        var info = IpaMetadata.Read(ipaPath);
        var targetStoreId = info.StoreId is { } sId && sId > 0 ? sId : fallbackId;

        // 2. Extract and cache icon as {targetStoreId}.png in _tools.IconCacheFolder
        string? iconPath = null;
        if (targetStoreId > 0)
        {
            var destination = Path.Combine(_tools.IconCacheFolder, $"{targetStoreId}.png");
            iconPath = IpaMetadata.ExtractIconToFile(ipaPath, destination) ?? destination;
            if (!File.Exists(iconPath)) iconPath = null;
        }

        // 3. Atomically update user-apps.json under SemaphoreSlim lock
        await _catalogGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var userEntries = LoadUserCatalog().Select(UserApp.From).ToList();
            var existingIndex = userEntries.FindIndex(u =>
                (targetStoreId > 0 && u.AppStoreId == targetStoreId) ||
                (!string.IsNullOrEmpty(info.BundleId) && string.Equals(u.BundleId, info.BundleId, StringComparison.OrdinalIgnoreCase)));

            var appName = !string.IsNullOrWhiteSpace(info.Name) ? info.Name : Path.GetFileNameWithoutExtension(ipaPath);

            AppEntry resultEntry;
            long? fileSize = null;
            try { fileSize = new FileInfo(ipaPath).Length; } catch { }

            if (existingIndex >= 0)
            {
                var existing = userEntries[existingIndex];
                var updated = new UserApp
                {
                    Name = !string.IsNullOrWhiteSpace(appName) ? appName : existing.Name,
                    AppStoreId = targetStoreId > 0 ? targetStoreId : existing.AppStoreId,
                    BundleId = !string.IsNullOrWhiteSpace(info.BundleId) ? info.BundleId : existing.BundleId,
                    LatestVersion = !string.IsNullOrWhiteSpace(info.Version) ? info.Version : existing.LatestVersion,
                    IconUrl = existing.IconUrl,
                    IconUrlLarge = existing.IconUrlLarge,
                    Category = existing.Category,
                    Developer = existing.Developer,
                    FileSizeBytes = fileSize ?? existing.FileSizeBytes,
                    MinimumOsVersion = existing.MinimumOsVersion,
                };
                userEntries[existingIndex] = updated;

                resultEntry = new AppEntry
                {
                    Name = updated.Name ?? appName,
                    AppStoreId = updated.AppStoreId,
                    BundleId = updated.BundleId,
                    LatestVersion = updated.LatestVersion,
                    CachedIconPath = iconPath,
                    Developer = updated.Developer,
                    Category = updated.Category,
                    FileSizeBytes = updated.FileSizeBytes,
                    LocalIpaPath = ipaPath,
                    IsDownloaded = true,
                    HasLocalMetadata = true,
                };
            }
            else
            {
                var newApp = new UserApp
                {
                    Name = appName,
                    AppStoreId = targetStoreId,
                    BundleId = info.BundleId ?? "",
                    LatestVersion = info.Version ?? "",
                    FileSizeBytes = fileSize,
                };
                userEntries.Add(newApp);

                resultEntry = new AppEntry
                {
                    Name = newApp.Name,
                    AppStoreId = newApp.AppStoreId,
                    BundleId = newApp.BundleId,
                    LatestVersion = newApp.LatestVersion,
                    CachedIconPath = iconPath,
                    FileSizeBytes = newApp.FileSizeBytes,
                    LocalIpaPath = ipaPath,
                    IsDownloaded = true,
                    HasLocalMetadata = true,
                };
            }

            var tempFile = $"{_tools.UserCatalogFile}.{Guid.NewGuid():N}.tmp";
            await using (var stream = File.Create(tempFile))
            {
                await JsonSerializer.SerializeAsync(stream, userEntries, JsonOptions, ct).ConfigureAwait(false);
            }
            File.Move(tempFile, _tools.UserCatalogFile, overwrite: true);

            // Notify UI that catalog metadata has been refreshed
            MetadataUpdated?.Invoke(this, new[] { resultEntry });

            return resultEntry;
        }
        finally
        {
            _catalogGate.Release();
        }
    }

    /// <summary>Downloads and pins one entry's icon. Failure is not an error.</summary>
    private async Task TryPinIconAsync(AppEntry entry, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(entry.IconUrl)) return;

        var path = Path.Combine(_tools.IconCacheFolder, $"{entry.AppStoreId}.png");
        try
        {
            if (!File.Exists(path))
            {
                var bytes = await _http.GetByteArrayAsync(entry.IconUrl, ct).ConfigureAwait(false);
                var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            entry.CachedIconPath = path;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* icon is cosmetic; the entry is already saved */ }
    }

    /// <summary>
    /// Applies the on-disk metadata cache to <paramref name="entries"/>.
    /// Returns true when a cache existed.
    /// </summary>
    public async Task<bool> ApplyCachedMetadataAsync(IReadOnlyList<AppEntry> entries, CancellationToken ct = default)
    {
        // Icons are pinned on disk under their own file name, so they survive a missing
        // or corrupt metadata cache. Attaching them first is what makes the catalog show
        // artwork on every launch: previously this ran inside the cache loop below, so a
        // missing catalog-cache.json returned early and the whole catalog rendered
        // icon-less even though every icon was already downloaded.
        AttachCachedIcons(entries);

        if (!File.Exists(_tools.CatalogCacheFile)) return false;

        try
        {
            await using var stream = File.OpenRead(_tools.CatalogCacheFile);
            var cache = await JsonSerializer
                .DeserializeAsync<Dictionary<long, CachedMeta>>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
            if (cache is null) return false;

            foreach (var entry in entries)
            {
                if (!cache.TryGetValue(entry.AppStoreId, out var meta)) continue;
                meta.ApplyTo(entry);
            }
            return true;
        }
        catch
        {
            return false; // Corrupt cache; will be rebuilt on next refresh.
        }
    }

    /// <summary>
    /// Refreshes metadata for all entries from the iTunes Lookup API in batches of 100,
    /// downloads missing icons into the local cache, and persists the metadata cache.
    /// </summary>
    public async Task RefreshMetadataAsync(
        IReadOnlyList<AppEntry> entries,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        _tools.EnsureFolders();
        var byId = entries.ToDictionary(e => e.AppStoreId);
        var ids = entries.Select(e => e.AppStoreId).ToList();
        var processed = 0;

        for (var offset = 0; offset < ids.Count; offset += LookupBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = ids.Skip(offset).Take(LookupBatchSize).ToList();
            var updated = new List<AppEntry>();

            // The Lookup API answers per storefront: ids not sold in the queried
            // country are simply absent from the response. Querying only the default
            // (US) storefront therefore left apps published elsewhere with no
            // metadata and no size at all. Ids still unresolved after a storefront
            // are retried against the next one.
            var pending = new HashSet<long>(batch);

            foreach (var storefront in ItunesStorefront.Candidates)
            {
                if (pending.Count == 0) break;
                ct.ThrowIfCancellationRequested();

                try
                {
                    // No entity filter. An id is already unambiguous, and "entity=software" is a
                    // search parameter that Apple also honours on lookups, where it silently drops
                    // apps whose listing it does not classify as plain iPhone software - zero
                    // results for an id that plainly exists in the storefront being queried. Those
                    // apps then looked delisted to the entire app: no name, no size, no icon.
                    var url = $"https://itunes.apple.com/lookup?id={string.Join(',', pending)}"
                              + ItunesStorefront.CountryParam(storefront);
                    using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

                    if (doc.RootElement.TryGetProperty("results", out var results))
                    {
                        foreach (var item in results.EnumerateArray())
                        {
                            if (!item.TryGetProperty("trackId", out var trackId)) continue;
                            var id = trackId.GetInt64();
                            if (!byId.TryGetValue(id, out var entry)) continue;
                            // Already filled from an earlier storefront.
                            if (!pending.Remove(id)) continue;

                            entry.BundleId = GetString(item, "bundleId");
                            entry.IconUrl = GetString(item, "artworkUrl100");
                            entry.IconUrlLarge = GetString(item, "artworkUrl512");
                            entry.Category = GetString(item, "primaryGenreName");
                            entry.LatestVersion = GetString(item, "version");
                            entry.Developer = GetString(item, "sellerName");
                            entry.MinimumOsVersion = GetString(item, "minimumOsVersion");
                            if (item.TryGetProperty("fileSizeBytes", out var size))
                                entry.FileSizeBytes = size.ValueKind == JsonValueKind.String
                                    ? long.TryParse(size.GetString(), out var parsed) ? parsed : null
                                    : size.GetInt64();

                            updated.Add(entry);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // Network hiccup on this storefront; fall through to the next and,
                    // failing that, on to the remaining batches.
                }
            }

            // Download missing icons for this batch (small parallelism).
            await Parallel.ForEachAsync(
                updated.Where(e => e.IconUrl is not null && e.CachedIconPath is null),
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (entry, token) =>
                {
                    var path = Path.Combine(_tools.IconCacheFolder, $"{entry.AppStoreId}.png");
                    if (!File.Exists(path))
                    {
                        try
                        {
                            var bytes = await _http.GetByteArrayAsync(entry.IconUrl!, token).ConfigureAwait(false);

                            // Write to a private temp name and move into place. The catalog
                            // is loaded by more than one screen, so two refreshes can target
                            // the same icon at once; writing in place let them collide and
                            // one of them would give up, leaving that app icon-less. A move
                            // is atomic, so the loser simply overwrites with identical bytes.
                            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                            await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
                            File.Move(temp, path, overwrite: true);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { return; }
                    }
                    entry.CachedIconPath = path;
                }).ConfigureAwait(false);

            processed += batch.Count;
            progress?.Report((double)processed / ids.Count * 100);
            if (updated.Count > 0)
                MetadataUpdated?.Invoke(this, updated);
        }

        await SaveCacheAsync(entries, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks up an app in the App Store by its Bundle ID using the iTunes Lookup API.
    /// Returns the found entries (usually 0 or 1).
    /// </summary>
    public Task<IReadOnlyList<AppEntry>> SearchByBundleIdAsync(
        string bundleId,
        CancellationToken ct = default)
        => LookupAsync($"bundleId={Uri.EscapeDataString(bundleId)}", bundleId, ct);

    /// <summary>
    /// Looks up an app by its numeric App Store id — the id a user gets from a store
    /// link (apps.apple.com/…/id389801252) or from the Share sheet.
    /// </summary>
    public Task<IReadOnlyList<AppEntry>> LookupByAppStoreIdAsync(
        long appStoreId,
        CancellationToken ct = default)
        => LookupAsync($"id={appStoreId}", appStoreId.ToString(), ct);

    /// <summary>
    /// Resolves whatever the user typed (bundle id, numeric id or store link) into
    /// catalog entries. Unrecognized input yields an empty list rather than a network call.
    /// </summary>
    public async Task<IReadOnlyList<AppEntry>> FindAsync(AppQuery query, CancellationToken ct = default)
    {
        // Typed explicitly: the arms are IReadOnlyList and AppEntry[], and leaving the
        // compiler to reconcile them is a needless way to break the build.
        IReadOnlyList<AppEntry> found = query.Kind switch
        {
            AppQueryKind.BundleId   => await SearchByBundleIdAsync(query.BundleId!, ct).ConfigureAwait(false),
            AppQueryKind.AppStoreId => await LookupByAppStoreIdAsync(query.AppStoreId, ct).ConfigureAwait(false),
            _                       => Array.Empty<AppEntry>(),
        };

        if (found.Count > 0) return found;

        // Nothing in any storefront. That is not the same as "no such app": the lookup API
        // lists only what is currently on sale, so an app pulled from sale, limited to a
        // storefront, or never listed publicly comes back empty here while the App Store
        // still serves it to an Apple ID that owns it. Reporting it as non-existent was
        // wrong for exactly the apps a user is most likely to be rescuing.
        //
        // So the identifier the user gave is carried forward as a provisional entry and the
        // download is allowed to be the judge — it talks to the authenticated store, which
        // is the only thing that actually knows. A numeric id is enough on its own; a bundle
        // id makes ipatool resolve it through the store, which may still fail, but failing
        // at the download says something true instead of guessing beforehand.
        var provisional = ProvisionalEntry(query);
        return provisional is null ? found : new[] { provisional };
    }

    /// <summary>
    /// An entry standing in for an app the public catalog does not list. Null when the query
    /// names nothing identifiable.
    ///
    /// The catalog already on disk is read before falling back to the bare identifier. It
    /// carries a name for every app it lists — including apps Apple has since pulled, which
    /// is exactly what reaches this point — so ignoring it made a delisted app come back
    /// titled with the number the user had just typed, while the same screen simultaneously
    /// reported it as "already in the catalog". Both statements described one entry; only one
    /// of them had bothered to read it.
    /// </summary>
    private AppEntry? ProvisionalEntry(AppQuery query)
    {
        var known = FindInLocalCatalog(query)
                    ?? (query.Kind == AppQueryKind.BundleId
                        ? ResolveLocalAppStoreEntry(query.BundleId, appName: null)
                        : null);

        return query.Kind switch
        {
            AppQueryKind.BundleId => new AppEntry
            {
                // The identifier is shown only when nothing else is known, rather than
                // inventing a name.
                Name = known?.Name ?? query.BundleId!,
                // A catalog hit contributes its store id: it names the exact app, and the
                // downloader prefers it precisely because it still resolves for apps that
                // are no longer listed, which a bundle id cannot do.
                AppStoreId = known?.AppStoreId ?? 0,
                BundleId = query.BundleId,
                IconUrl = known?.IconUrl,
                IconUrlLarge = known?.IconUrlLarge,
                CachedIconPath = known?.CachedIconPath,
                Developer = known?.Developer,
                LatestVersion = known?.LatestVersion,
                IsProvisional = true,
                HasLocalMetadata = known is not null,
            },
            AppQueryKind.AppStoreId => new AppEntry
            {
                Name = known?.Name ?? query.AppStoreId.ToString(),
                AppStoreId = query.AppStoreId,
                BundleId = known?.BundleId,
                IconUrl = known?.IconUrl,
                IconUrlLarge = known?.IconUrlLarge,
                CachedIconPath = known?.CachedIconPath,
                Developer = known?.Developer,
                LatestVersion = known?.LatestVersion,
                IsProvisional = true,
                HasLocalMetadata = known is not null,
            },
            _ => null,
        };
    }

    /// <summary>
    /// Bundle identifiers whose App Store id cannot be discovered at runtime, mapped to the
    /// id that does work.
    ///
    /// These are apps Apple has pulled from every public storefront: the lookup API answers
    /// "not found" for the bundle id, the bundled catalog carries no bundle identifiers to
    /// match against, and the home-screen name is too short or too common to resolve by name
    /// without risking the wrong app. The numeric id, however, keeps working for an account
    /// that owns the app — it is exactly what the user types into the working "Download IPA"
    /// screen — so recording the pair is the only way the device list can reach it.
    ///
    /// Deliberately a hard-coded table and not a heuristic: guessing an id would mean
    /// downloading several hundred megabytes of some other app under the right name.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, long> KnownBundleAppStoreIds =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            // "Онлайн" — Sberbank Online, delisted from the RU storefront. ipatool answers
            // "app not found for bundle identifier com.inv.gen in storefront RU", while
            // "-i 6769745089" downloads it.
            ["com.inv.gen"] = 6769745089,
            // «Купер»: the public lookup no longer resolves ru.moiseev by bundle id,
            // while the numeric id is accepted by the same account and storefront.
            ["ru.moiseev"] = 6505025679,
        };

    /// <summary>
    /// The App Store id known to work for <paramref name="bundleId"/>, or null when there is
    /// no recorded pair. See <see cref="KnownBundleAppStoreIds"/> for why this table exists.
    /// </summary>
    public long? FindKnownAppStoreId(string? bundleId)
    {
        if (string.IsNullOrWhiteSpace(bundleId)) return null;

        return KnownBundleAppStoreIds.TryGetValue(bundleId.Trim(), out var id) && id > 0
            ? id
            : null;
    }

    /// <summary>
    /// Looks the query up in the bundled and hand-added catalogs. Bundled entries hold a name
    /// and store id only, so a bundle-id query can match nothing but a hand-added app.
    /// </summary>
    private AppEntry? FindInLocalCatalog(AppQuery query)
    {
        try
        {
            return query.Kind switch
            {
                AppQueryKind.AppStoreId =>
                    LoadCatalog().FirstOrDefault(e => e.AppStoreId == query.AppStoreId),
                AppQueryKind.BundleId =>
                    LoadCatalog().FirstOrDefault(e => string.Equals(
                        e.BundleId, query.BundleId, StringComparison.OrdinalIgnoreCase)),
                _ => null,
            };
        }
        catch
        {
            // The catalog is an optional courtesy here; a lookup must not fail over it.
            return null;
        }
    }

    /// <summary>
    /// Catalog entries whose name looks like <paramref name="name"/>, best first.
    ///
    /// This exists because the bundled catalog is a "name: id" list with no bundle
    /// identifiers in it, so an app can only ever be found there by name. A device reports
    /// the opposite pair — bundle id and home-screen name — which is why an app sitting in
    /// the catalog with a perfectly good store id was still reported as missing when the
    /// request came from the device list.
    ///
    /// Matching is deliberately loose in one direction only: either name may be a prefix of
    /// the other, so the device's "СберБанк" reaches "Сбербанк Онлайн (Оригинал)". It is not
    /// loose enough to decide anything on its own — that same probe matches nine catalog
    /// entries, all different apps — so the list is returned for a human to choose from
    /// rather than resolved to a guess.
    /// </summary>
    public IReadOnlyList<AppEntry> FindLocalCandidatesByName(string? name, int limit = 12)
    {
        if (limit <= 0) return Array.Empty<AppEntry>();

        var wanted = NormalizeName(name);

        // Two characters match half the catalog; a probe that short says nothing.
        if (wanted.Length < 3) return Array.Empty<AppEntry>();

        try
        {
            var scored = new List<(AppEntry Entry, int Rank)>();

            foreach (var entry in LoadCatalog())
            {
                if (entry.AppStoreId <= 0) continue;

                // Each alias is tried, not just the full name: "Альфото" reaches
                // "Альфа-Банк (Альфото - Умная Камера)" only through the bracketed alias, and
                // then only by prefix, the catalog spelling it out in full.
                var rank = -1;

                foreach (var candidate in NameAliases(entry.Name))
                {
                    // Rank, not filter: an exact hit has to outrank the longer names that merely
                    // start the same way, or "Сбербанк" would lose to "Сбербанк Онлайн …".
                    var aliasRank =
                        candidate.Equals(wanted, StringComparison.Ordinal) ? 0
                        : candidate.StartsWith(wanted, StringComparison.Ordinal) ? 1
                        : wanted.StartsWith(candidate, StringComparison.Ordinal) ? 2
                        : -1;

                    // The best alias represents the entry, so one weak alias cannot bury an
                    // entry that also matches exactly.
                    if (aliasRank >= 0 && (rank < 0 || aliasRank < rank)) rank = aliasRank;
                }

                if (rank >= 0) scored.Add((entry, rank));
            }

            return scored
                .OrderBy(s => s.Rank)
                .ThenBy(s => s.Entry.Name.Length)
                .ThenBy(s => s.Entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(s => s.Entry)
                // The catalog ships duplicate ids under different names; one row each.
                .GroupBy(e => e.AppStoreId)
                .Select(g => g.First())
                .Take(limit)
                .ToList();
        }
        catch
        {
            // A suggestion list is a courtesy; failing to build it must not fail the caller.
            return Array.Empty<AppEntry>();
        }
    }

    /// <summary>
    /// The one catalog entry whose name is the same as <paramref name="name"/> once spacing
    /// and punctuation are ignored, or null when there is none or more than one.
    ///
    /// Kept separate from <see cref="FindLocalCandidatesByName"/> because only this degree of
    /// certainty is safe to act on without asking: a prefix match is frequently several
    /// unrelated apps, and silently picking one of those would download the wrong app —
    /// several hundred megabytes of it — under the right name.
    /// </summary>
    public AppEntry? FindLocalExactByName(string? name)
    {
        var wanted = NormalizeName(name);
        if (wanted.Length < 3) return null;

        try
        {
            var catalog = LoadCatalog().Where(e => e.AppStoreId > 0).ToList();

            // The whole name comes first: when one entry is named exactly this, a second entry
            // that merely carries the name inside its brackets must not make it ambiguous.
            var byFullName = SingleById(
                catalog.Where(e => NormalizeName(e.Name).Equals(wanted, StringComparison.Ordinal)));
            if (byFullName is not null) return byFullName;

            // "АгроСкан" is in the catalog only as "Россельхозбанк (АгроСкан)". Acting on that
            // still requires the alias to lead to a single id, because the vendor half of the
            // same pattern is shared by a dozen unrelated apps.
            return SingleById(
                catalog.Where(e => NameAliases(e.Name).Contains(wanted)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The one app this name can mean, or null when the catalog offers a choice.
    ///
    /// An exact name is preferred, but a looser match is equally safe to act on when the whole
    /// catalog yields a single app: "Апгрейд" appears only as
    /// "Альфа-Банк (Апгрейд - Умный помощник)", so it matches nothing exactly while still being
    /// unambiguous. Requiring an exact match here is what left those apps failing: the name the
    /// device shows is the short one, and the catalog spells it out in full.
    ///
    /// Ambiguity is still refused rather than guessed - "Альфа-Банк" alone is 13 different apps,
    /// and downloading the wrong one of those is several hundred megabytes under the right name.
    /// </summary>
    public AppEntry? FindLocalUniqueByName(string? name)
    {
        var exact = FindLocalExactByName(name);
        if (exact is not null) return exact;

        // Two is enough to know it is ambiguous, and stops the scan early.
        var candidates = FindLocalCandidatesByName(name, limit: 2);
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Returns the single catalog entry whose title contains every distinctive token extracted
    /// from <paramref name="bundleId"/> (e.g. <c>com.birds.voices.app</c> ->
    /// <c>Т-Банк (The Birds Voices)</c>), or null when no unique bundle-compatible match exists.
    /// </summary>
    public AppEntry? FindLocalUniqueByBundleTokens(string? bundleId)
    {
        var cleanBundle = bundleId?.Trim();
        var tokens = CloudAppService.ExtractDistinctiveBundleTokens(cleanBundle);
        if (tokens.Count < 2) return null;

        try
        {
            var matches = LoadCatalog().Where(e =>
                e.AppStoreId > 0
                && IsBundleCompatible(e.BundleId, cleanBundle)
                && CloudAppService.MatchesBundleTokens(e.Name, tokens));
            return SingleById(matches);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves a delisted/renamed app to a local catalog entry without hitting the network:
    /// 1) exact <paramref name="bundleId"/> in user catalog,
    /// 2) hard-coded <see cref="FindKnownAppStoreId"/> table,
    /// 3) unique bundle-compatible normalized name match in bundled/user catalog,
    /// 4) unique bundle-compatible distinctive BundleId token match in bundled/user catalog.
    /// </summary>
    public AppEntry? ResolveLocalAppStoreEntry(string? bundleId, string? appName)
    {
        var cleanBundle = bundleId?.Trim();

        if (!string.IsNullOrWhiteSpace(cleanBundle))
        {
            try
            {
                var exactBundle = LoadCatalog().FirstOrDefault(e =>
                    e.AppStoreId > 0
                    && !string.IsNullOrWhiteSpace(e.BundleId)
                    && string.Equals(e.BundleId.Trim(), cleanBundle, StringComparison.OrdinalIgnoreCase));
                if (exactBundle is not null)
                    return exactBundle;
            }
            catch { /* fall through */ }

            if (FindKnownAppStoreId(cleanBundle) is { } knownId)
            {
                try
                {
                    var fromCatalog = LoadCatalog().FirstOrDefault(e => e.AppStoreId == knownId);
                    if (fromCatalog is not null)
                        return fromCatalog;
                }
                catch { /* fall through */ }

                return new AppEntry
                {
                    Name = string.IsNullOrWhiteSpace(appName) ? cleanBundle : appName!.Trim(),
                    AppStoreId = knownId,
                    // Left unset on purpose so callers prefer "-i <id>" and never fall back
                    // to the bundle id the store has already rejected.
                    BundleId = null,
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(appName))
        {
            var byName = FindLocalUniqueByName(appName);
            if (byName is not null && IsBundleCompatible(byName.BundleId, cleanBundle))
                return byName;
        }

        return FindLocalUniqueByBundleTokens(cleanBundle);
    }

    /// <summary>
    /// Resolves only the numeric App Store ID from the local catalog / known mapping table.
    /// </summary>
    public long? ResolveLocalAppStoreId(string? bundleId, string? appName)
    {
        var entry = ResolveLocalAppStoreEntry(bundleId, appName);
        return entry is { AppStoreId: > 0 } ? entry.AppStoreId : null;
    }

    private static bool IsBundleCompatible(string? entryBundleId, string? requestedBundleId) =>
        string.IsNullOrWhiteSpace(requestedBundleId)
        || string.IsNullOrWhiteSpace(entryBundleId)
        || string.Equals(entryBundleId.Trim(), requestedBundleId.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The single app among <paramref name="matches"/>, or null when there is none or when the
    /// matches are genuinely different apps. Entries repeating one id under different names are
    /// one app, and the catalog does ship those.
    /// </summary>
    private static AppEntry? SingleById(IEnumerable<AppEntry> matches)
    {
        var distinct = matches
            .GroupBy(e => e.AppStoreId)
            .Select(g => g.First())
            .Take(2)
            .ToList();

        return distinct.Count == 1 ? distinct[0] : null;
    }

    /// <summary>
    /// An app name reduced to letters and digits, lower-cased, for comparison only.
    ///
    /// Spacing and punctuation carry no meaning here: a device may call an app "СберБанк"
    /// where the catalog writes "Сбербанк Онлайн (Оригинал)", and "Yandex.Maps" and
    /// "Yandex Maps" are the same app. ToLowerInvariant is used rather than the current
    /// culture so the result does not depend on the machine's locale.
    /// </summary>
    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch)) builder.Append(char.ToLowerInvariant(ch));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Every normalized form a catalog name may reasonably be recognised by: the whole name,
    /// whatever stands inside each pair of brackets, and the name with the bracketed parts
    /// removed.
    ///
    /// This exists because 249 of the catalog's 569 entries are written "Vendor (App)" —
    /// "Россельхозбанк (АгроСкан)", "Альфа-Банк (Альфото - Умная Камера)" — while the device
    /// reports only the app: "АгроСкан", "Альфото". Neither string is a prefix of the other,
    /// the app name being at the end, so comparing whole names or prefixes misses close to
    /// half the catalog. Both of those apps resolve to exactly one entry through the bracketed
    /// alias.
    ///
    /// The vendor alias this also produces is the ambiguous one — "альфабанк" is 13 different
    /// apps, "совкомбанк" 14 — which is why the caller demands a single matching id before
    /// acting on an alias, instead of trusting the match.
    /// </summary>
    private static IReadOnlyCollection<string> NameAliases(string? name)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(name)) return aliases;

        void Add(string? value)
        {
            var normalized = NormalizeName(value);
            // Two characters match half the catalog; a probe that short says nothing.
            if (normalized.Length >= 3) aliases.Add(normalized);
        }

        Add(name);

        var outside = new StringBuilder(name.Length);
        var inside = new StringBuilder();
        var depth = 0;

        foreach (var ch in name)
        {
            if (ch is '(' or '[')
            {
                // Nested brackets are treated as one region: splitting them would yield
                // fragments that are not names in their own right.
                if (depth++ == 0) inside.Clear();
                continue;
            }

            if (ch is ')' or ']')
            {
                if (depth > 0 && --depth == 0) Add(inside.ToString());
                continue;
            }

            if (depth > 0) inside.Append(ch);
            else outside.Append(ch);
        }

        // An unclosed bracket still carries a usable name after it.
        if (depth > 0) Add(inside.ToString());

        Add(outside.ToString());
        return aliases;
    }

    /// <summary>
    /// Shared iTunes Lookup call. <paramref name="queryParam"/> is the already-escaped
    /// selector ("bundleId=..." or "id=..."); <paramref name="fallbackName"/> is used as
    /// the display name when Apple returns an entry without one.
    /// </summary>
    private async Task<IReadOnlyList<AppEntry>> LookupAsync(
        string queryParam,
        string fallbackName,
        CancellationToken ct = default)
    {
        var results = new List<AppEntry>();

        // Per-storefront API: an app absent from the queried country yields no rows,
        // so stopping at the default (US) storefront made region-limited apps look
        // like they simply don't exist. First storefront with a hit wins.
        foreach (var storefront in ItunesStorefront.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // See the batch lookup above: an entity filter on a lookup can hide an app
                // that the queried storefront really does carry.
                var url = $"https://itunes.apple.com/lookup?{queryParam}"
                          + ItunesStorefront.CountryParam(storefront);
                using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

                if (doc.RootElement.TryGetProperty("results", out var arr))
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (!item.TryGetProperty("trackId", out var trackId)) continue;
                        var name = GetString(item, "trackName") ?? GetString(item, "trackCensoredName") ?? fallbackName;
                        var entry = new AppEntry
                        {
                            Name = name,
                            AppStoreId = trackId.GetInt64(),
                            BundleId = GetString(item, "bundleId"),
                            Category = GetString(item, "primaryGenreName"),
                            LatestVersion = GetString(item, "version"),
                            Developer = GetString(item, "sellerName"),
                            IconUrl = GetString(item, "artworkUrl100"),
                            MinimumOsVersion = GetString(item, "minimumOsVersion"),
                        };
                        if (item.TryGetProperty("fileSizeBytes", out var size))
                            entry.FileSizeBytes = size.ValueKind == JsonValueKind.String
                                ? long.TryParse(size.GetString(), out var parsed) ? parsed : null
                                : size.GetInt64();
                        results.Add(entry);
                    }
                }

                if (results.Count > 0) return results;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* network failure on this storefront — try the next */ }
        }

        return results;
    }

    /// <summary>
    /// Result of checking whether a batch of store IDs and bundle IDs exist in any public
    /// App Store storefront. Distinguishes "App Store answered with 0 results" from
    /// "network/HTTP failed" via <see cref="NetworkSucceeded"/>.
    /// </summary>
    public sealed record StoreAvailabilityLookupResult(
        IReadOnlyDictionary<long, AppEntry> FoundById,
        IReadOnlyDictionary<string, AppEntry> FoundByBundleId,
        bool NetworkSucceeded,
        IReadOnlySet<long>? FailedIds = null,
        IReadOnlySet<string>? FailedBundleIds = null);

    public async Task<StoreAvailabilityLookupResult> CheckStoreAvailabilityAsync(
        IReadOnlyList<long> appStoreIds,
        IReadOnlyList<string> bundleIds,
        CancellationToken ct = default,
        IReadOnlyList<string>? storefronts = null,
        IProgress<(int Done, int Total)>? progress = null)
    {
        var activeStorefronts = storefronts is { Count: > 0 }
            ? storefronts
            : ItunesStorefront.AvailabilityCandidates;

        var foundById = new Dictionary<long, AppEntry>();
        var foundByBundle = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        var failedIds = new HashSet<long>();
        var failedBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var networkSucceeded = false;

        var distinctIds = appStoreIds.Where(id => id > 0).Distinct().ToList();
        var distinctBundleCount = bundleIds
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var totalEstimate = Math.Max(distinctIds.Count + distinctBundleCount, 1);
        var checkedSoFar = 0;

        for (var offset = 0; offset < distinctIds.Count; offset += LookupBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = distinctIds.Skip(offset).Take(LookupBatchSize).ToList();
            var pending = new HashSet<long>(batch);
            var batchResponded = false;

            foreach (var storefront in activeStorefronts)
            {
                if (pending.Count == 0) break;
                ct.ThrowIfCancellationRequested();

                try
                {
                    var url = $"https://itunes.apple.com/lookup?id={string.Join(',', pending)}"
                              + ItunesStorefront.CountryParam(storefront);
                    using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                    networkSucceeded = true;
                    batchResponded = true;

                    if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (!item.TryGetProperty("trackId", out var trackId)) continue;
                            var id = trackId.GetInt64();
                            pending.Remove(id);

                            var entry = ParseLookupEntry(item, id.ToString());
                            foundById.TryAdd(id, entry);
                            if (!string.IsNullOrWhiteSpace(entry.BundleId))
                                foundByBundle.TryAdd(entry.BundleId, entry);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* try next storefront */ }
            }

            if (!batchResponded)
            {
                foreach (var unresolvedId in pending)
                    failedIds.Add(unresolvedId);
            }

            checkedSoFar += batch.Count;
            progress?.Report((Math.Min(checkedSoFar, totalEstimate), totalEstimate));
        }

        var missingBundles = bundleIds
            .Where(b => !string.IsNullOrWhiteSpace(b) && !foundByBundle.ContainsKey(b))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var resolvedTotal = Math.Max(distinctIds.Count + missingBundles.Count, 1);
        progress?.Report((Math.Min(checkedSoFar, resolvedTotal), resolvedTotal));

        if (missingBundles.Count > 0)
        {
            var bundleGate = new object();
            await Parallel.ForEachAsync(
                missingBundles,
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (bundleId, token) =>
                {
                    var (entries, responded) = await LookupWithStatusAsync(
                        $"bundleId={Uri.EscapeDataString(bundleId)}", bundleId, activeStorefronts, token).ConfigureAwait(false);

                    int doneNow;
                    lock (bundleGate)
                    {
                        if (responded) networkSucceeded = true;
                        if (entries.Count > 0)
                        {
                            var first = entries[0];
                            foundByBundle.TryAdd(bundleId, first);
                            if (first.AppStoreId > 0)
                                foundById.TryAdd(first.AppStoreId, first);
                        }
                        else if (!responded)
                        {
                            failedBundles.Add(bundleId);
                        }
                        checkedSoFar++;
                        doneNow = checkedSoFar;
                    }
                    progress?.Report((Math.Min(doneNow, resolvedTotal), resolvedTotal));
                }).ConfigureAwait(false);
        }

        return new StoreAvailabilityLookupResult(
            foundById,
            foundByBundle,
            networkSucceeded,
            failedIds,
            failedBundles);
    }

    private async Task<(IReadOnlyList<AppEntry> Entries, bool Responded)> LookupWithStatusAsync(
        string queryParam, string fallbackName, IReadOnlyList<string> storefronts, CancellationToken ct)
    {
        var results = new List<AppEntry>();
        var responded = false;

        foreach (var storefront in storefronts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var url = $"https://itunes.apple.com/lookup?{queryParam}"
                          + ItunesStorefront.CountryParam(storefront);
                using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                responded = true;

                if (doc.RootElement.TryGetProperty("results", out var arr))
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (!item.TryGetProperty("trackId", out var trackId)) continue;
                        results.Add(ParseLookupEntry(item, fallbackName));
                    }
                }

                if (results.Count > 0) return (results, true);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* try next storefront */ }
        }

        return (results, responded);
    }

    private static AppEntry ParseLookupEntry(JsonElement item, string fallbackName)
    {
        var id = item.TryGetProperty("trackId", out var trackId) ? trackId.GetInt64() : 0;
        var name = GetString(item, "trackName") ?? GetString(item, "trackCensoredName") ?? fallbackName;
        var entry = new AppEntry
        {
            Name = name,
            AppStoreId = id,
            BundleId = GetString(item, "bundleId"),
            Category = GetString(item, "primaryGenreName"),
            LatestVersion = GetString(item, "version"),
            Developer = GetString(item, "sellerName"),
            IconUrl = GetString(item, "artworkUrl100"),
            MinimumOsVersion = GetString(item, "minimumOsVersion"),
        };
        if (item.TryGetProperty("fileSizeBytes", out var size))
            entry.FileSizeBytes = size.ValueKind == JsonValueKind.String
                ? long.TryParse(size.GetString(), out var parsed) ? parsed : null
                : size.GetInt64();
        return entry;
    }

    /// <summary>
    /// Marks entries whose IPA already exists in the local Apps folder.
    /// File name convention (same as the original project): Name_AppID_Version.ipa
    /// </summary>
    public void RefreshDownloadedFlags(IReadOnlyList<AppEntry> entries)
    {
        _tools.EnsureFolders();
        var files = Directory.EnumerateFiles(_tools.AppsFolder, "*.ipa").ToList();

        var signedInAs = _auth.CurrentAccount?.Email;

        foreach (var entry in entries)
        {
            if (entry.AppStoreId <= 0)
            {
                entry.IsDownloaded = false;
                entry.LocalIpaPath = null;
                continue;
            }
            // Keeping both copies of a re-download means one app can now own several
            // files ("App_123_1.0.ipa", "App_123_1.0 (2).ipa", …). Enumeration order is
            // not defined, so picking the first match could hand the installer an older
            // build; always take the most recently written one.
            var candidates = files
                .Where(f => Path.GetFileNameWithoutExtension(f)
                    .Contains($"_{entry.AppStoreId}", StringComparison.Ordinal))
                .OrderByDescending(SafeLastWriteUtc)
                .ToList();

            // A local copy is only marked as downloaded for the current account if it is
            // genuinely usable by that account. Blindly taking any file with the store id
            // (or falling back to another account's archive) made the queue skip downloading
            // and push another user's encrypted file to the phone, causing infinite auth loops.
            string? match = null;
            if (!string.IsNullOrWhiteSpace(signedInAs))
            {
                match = candidates.FirstOrDefault(f =>
                {
                    var rep = IpaLicense.Inspect(f);
                    return !rep.IsDefinitelyUnlicensed &&
                           string.Equals(rep.AppleId, signedInAs, StringComparison.OrdinalIgnoreCase);
                });
            }
            else
            {
                // When not signed in (offline or unauthenticated browsing), prefer archives
                // with valid metadata or the newest candidate.
                match = candidates.FirstOrDefault(f => !IpaLicense.Inspect(f).IsDefinitelyUnlicensed)
                        ?? candidates.FirstOrDefault();
            }

            entry.IsDownloaded = match is not null;
            entry.LocalIpaPath = match;
        }
    }

    /// <summary>
    /// Last write time, or <see cref="DateTime.MinValue"/> if the file vanished between
    /// the directory listing and this call (a download finishing concurrently, say).
    /// Sorting must never throw.
    /// </summary>
    private static DateTime SafeLastWriteUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    /// <summary>
    /// Points every entry at its pinned icon file, when one has already been downloaded.
    ///
    /// Reads the icon directory once instead of probing per entry, and is safe to call
    /// before any network work: icons are cached by App Store id, so a name or metadata
    /// change never invalidates them.
    /// </summary>
    public void AttachCachedIcons(IReadOnlyList<AppEntry> entries)
    {
        if (!Directory.Exists(_tools.IconCacheFolder)) return;

        var onDisk = new Dictionary<long, string>();
        foreach (var file in Directory.EnumerateFiles(_tools.IconCacheFolder, "*.png"))
        {
            if (long.TryParse(Path.GetFileNameWithoutExtension(file), out var id))
                onDisk[id] = file;
        }
        if (onDisk.Count == 0) return;

        foreach (var entry in entries)
        {
            if (entry.CachedIconPath is null && onDisk.TryGetValue(entry.AppStoreId, out var path))
                entry.CachedIconPath = path;
        }
    }

    /// <summary>
    /// Instant local-only hydration for <see cref="PurchasedApp"/> records from user catalog
    /// and local catalog cache (0 network requests).
    /// </summary>
    public async Task HydratePurchaseBundleIdsLocalAsync(
        IReadOnlyList<PurchasedApp> purchases,
        CancellationToken ct = default)
    {
        if (purchases.Count == 0) return;
        _tools.EnsureFolders();

        var byId = new Dictionary<long, PurchasedApp>();
        foreach (var p in purchases)
            byId.TryAdd(p.AppStoreId, p);

        try
        {
            foreach (var userApp in LoadUserCatalog())
            {
                if (!byId.TryGetValue(userApp.AppStoreId, out var target)) continue;
                target.BundleId ??= userApp.BundleId;
                target.Developer ??= userApp.Developer;
                target.Version ??= userApp.LatestVersion;
                target.Category ??= userApp.Category;
                target.FileSizeBytes ??= userApp.FileSizeBytes;
            }
        }
        catch { /* optional */ }

        if (File.Exists(_tools.CatalogCacheFile))
        {
            try
            {
                await using var stream = File.OpenRead(_tools.CatalogCacheFile);
                var cache = await JsonSerializer
                    .DeserializeAsync<Dictionary<long, CachedMeta>>(stream, JsonOptions, ct)
                    .ConfigureAwait(false);
                if (cache is not null)
                {
                    foreach (var p in purchases)
                    {
                        if (!cache.TryGetValue(p.AppStoreId, out var meta)) continue;
                        p.BundleId ??= meta.BundleId;
                        p.Developer ??= meta.Developer;
                        p.Version ??= meta.LatestVersion;
                        p.Category ??= meta.Category;
                        p.FileSizeBytes ??= meta.FileSizeBytes;
                    }
                }
            }
            catch { /* ignore corrupt cache */ }
        }
    }

    /// <summary>
    /// Fast metadata-only hydration for <see cref="PurchasedApp"/> records (populates missing
    /// <see cref="PurchasedApp.BundleId"/> from local catalog/cache and batched iTunes lookups
    /// without downloading icons). Supports an optional early-stop predicate when matching a
    /// small set of cloud apps so we stop querying iTunes the moment all targets are matched.
    /// </summary>
    public async Task HydratePurchaseBundleIdsAsync(
        IReadOnlyList<PurchasedApp> purchases,
        CancellationToken ct = default,
        Func<bool>? shouldStopEarly = null)
    {
        if (purchases.Count == 0) return;
        await HydratePurchaseBundleIdsLocalAsync(purchases, ct).ConfigureAwait(false);

        if (shouldStopEarly?.Invoke() == true)
            return;

        var byId = new Dictionary<long, PurchasedApp>();
        foreach (var p in purchases)
            byId.TryAdd(p.AppStoreId, p);

        var missingBundle = purchases
            .Where(p => string.IsNullOrWhiteSpace(p.BundleId))
            .Select(p => p.AppStoreId)
            .Distinct()
            .ToList();

        for (var offset = 0; offset < missingBundle.Count; offset += LookupBatchSize)
        {
            if (shouldStopEarly?.Invoke() == true)
                return;

            ct.ThrowIfCancellationRequested();
            var batch = missingBundle.Skip(offset).Take(LookupBatchSize).ToList();
            var pending = new HashSet<long>(batch);

            foreach (var storefront in ItunesStorefront.Candidates)
            {
                if (pending.Count == 0) break;
                ct.ThrowIfCancellationRequested();

                try
                {
                    var url = $"https://itunes.apple.com/lookup?id={string.Join(',', pending)}"
                              + ItunesStorefront.CountryParam(storefront);
                    using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

                    if (doc.RootElement.TryGetProperty("results", out var results))
                    {
                        foreach (var item in results.EnumerateArray())
                        {
                            if (!item.TryGetProperty("trackId", out var trackId)) continue;
                            var id = trackId.GetInt64();
                            if (!byId.TryGetValue(id, out var target)) continue;
                            if (!pending.Remove(id)) continue;

                            target.BundleId ??= GetString(item, "bundleId");
                            target.Developer ??= GetString(item, "sellerName");
                            target.Version ??= GetString(item, "version");
                            target.Category ??= GetString(item, "primaryGenreName");
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* try next storefront */ }
            }
        }
    }

    /// <summary>
    /// Enriches a list of purchased apps with Bundle IDs, developers, versions and icons
    /// from the local caches first and then in batches from the iTunes Lookup API.
    /// Delisted apps that the Lookup API omits keep their purchase metadata untouched.
    /// </summary>
    public async Task EnrichPurchasedAppsAsync(
        IReadOnlyList<PurchasedApp> purchases,
        Action<IReadOnlyList<PurchasedApp>>? onBatchUpdated = null,
        CancellationToken ct = default)
    {
        if (purchases.Count == 0) return;
        _tools.EnsureFolders();

        var byId = new Dictionary<long, PurchasedApp>();
        foreach (var p in purchases)
            byId.TryAdd(p.AppStoreId, p);

        // 1. Instant local hydration from user catalog, catalog cache, and pinned icon cache.
        var locallyHydrated = new List<PurchasedApp>();

        try
        {
            foreach (var userApp in LoadUserCatalog())
            {
                if (!byId.TryGetValue(userApp.AppStoreId, out var target)) continue;
                target.BundleId ??= userApp.BundleId;
                target.Developer ??= userApp.Developer;
                target.Version ??= userApp.LatestVersion;
                target.Category ??= userApp.Category;
                target.IconUrl ??= userApp.IconUrl;
                target.FileSizeBytes ??= userApp.FileSizeBytes;
                locallyHydrated.Add(target);
            }
        }
        catch { /* optional courtesy */ }

        if (File.Exists(_tools.CatalogCacheFile))
        {
            try
            {
                await using var stream = File.OpenRead(_tools.CatalogCacheFile);
                var cache = await JsonSerializer
                    .DeserializeAsync<Dictionary<long, CachedMeta>>(stream, JsonOptions, ct)
                    .ConfigureAwait(false);
                if (cache is not null)
                {
                    foreach (var p in purchases)
                    {
                        if (!cache.TryGetValue(p.AppStoreId, out var meta)) continue;
                        p.BundleId ??= meta.BundleId;
                        p.Developer ??= meta.Developer;
                        p.Version ??= meta.LatestVersion;
                        p.Category ??= meta.Category;
                        p.IconUrl ??= meta.IconUrl;
                        p.FileSizeBytes ??= meta.FileSizeBytes;
                        locallyHydrated.Add(p);
                    }
                }
            }
            catch { /* ignore corrupt cache */ }
        }

        if (Directory.Exists(_tools.IconCacheFolder))
        {
            foreach (var p in purchases)
            {
                if (p.CachedIconPath is not null) continue;
                var path = Path.Combine(_tools.IconCacheFolder, $"{p.AppStoreId}.png");
                if (File.Exists(path))
                {
                    p.CachedIconPath = path;
                    locallyHydrated.Add(p);
                }
            }
        }

        if (locallyHydrated.Count > 0)
            onBatchUpdated?.Invoke(locallyHydrated.Distinct().ToList());

        // 2. Network lookup for anything missing BundleId, Developer, or IconUrl.
        var toFetch = purchases
            .Where(p => string.IsNullOrWhiteSpace(p.BundleId)
                     || string.IsNullOrWhiteSpace(p.Developer)
                     || string.IsNullOrWhiteSpace(p.IconUrl))
            .Select(p => p.AppStoreId)
            .Distinct()
            .ToList();

        // Download any icons whose URL was already hydrated from local caches before hitting the network.
        var preseededIcons = purchases
            .Where(p => p.IconUrl is not null && p.CachedIconPath is null)
            .ToList();
        if (preseededIcons.Count > 0)
        {
            await DownloadPurchasedIconsAsync(preseededIcons, ct).ConfigureAwait(false);
            onBatchUpdated?.Invoke(preseededIcons);
        }

        for (var offset = 0; offset < toFetch.Count; offset += LookupBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = toFetch.Skip(offset).Take(LookupBatchSize).ToList();
            var pending = new HashSet<long>(batch);
            var updated = new List<PurchasedApp>();

            foreach (var storefront in ItunesStorefront.Candidates)
            {
                if (pending.Count == 0) break;
                ct.ThrowIfCancellationRequested();

                try
                {
                    var url = $"https://itunes.apple.com/lookup?id={string.Join(',', pending)}"
                              + ItunesStorefront.CountryParam(storefront);
                    using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

                    if (doc.RootElement.TryGetProperty("results", out var results))
                    {
                        foreach (var item in results.EnumerateArray())
                        {
                            if (!item.TryGetProperty("trackId", out var trackId)) continue;
                            var id = trackId.GetInt64();
                            if (!byId.TryGetValue(id, out var target)) continue;
                            if (!pending.Remove(id)) continue;

                            target.BundleId ??= GetString(item, "bundleId");
                            target.IconUrl ??= GetString(item, "artworkUrl100");
                            target.Category ??= GetString(item, "primaryGenreName");
                            target.Version ??= GetString(item, "version");
                            target.Developer ??= GetString(item, "sellerName");
                            if (target.FileSizeBytes is null && item.TryGetProperty("fileSizeBytes", out var size))
                            {
                                target.FileSizeBytes = size.ValueKind == JsonValueKind.String
                                    ? (long.TryParse(size.GetString(), out var parsed) ? parsed : null)
                                    : size.GetInt64();
                            }

                            updated.Add(target);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* try next storefront */ }
            }

            await DownloadPurchasedIconsAsync(
                updated.Where(p => p.IconUrl is not null && p.CachedIconPath is null),
                ct).ConfigureAwait(false);

            if (updated.Count > 0)
                onBatchUpdated?.Invoke(updated);
        }
    }

    private async Task DownloadPurchasedIconsAsync(IEnumerable<PurchasedApp> targets, CancellationToken ct)
    {
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (target, token) =>
            {
                var path = Path.Combine(_tools.IconCacheFolder, $"{target.AppStoreId}.png");
                if (!File.Exists(path))
                {
                    try
                    {
                        var bytes = await _http.GetByteArrayAsync(target.IconUrl!, token).ConfigureAwait(false);
                        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                        await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
                        File.Move(temp, path, overwrite: true);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { return; }
                }
                target.CachedIconPath = path;
            }).ConfigureAwait(false);
    }

    private async Task SaveCacheAsync(IReadOnlyList<AppEntry> entries, CancellationToken ct)
    {
        var cache = entries
            .Where(e => e.BundleId is not null)
            .ToDictionary(e => e.AppStoreId, CachedMeta.From);

        await using var stream = File.Create(_tools.CatalogCacheFile);
        await JsonSerializer.SerializeAsync(stream, cache, JsonOptions, ct).ConfigureAwait(false);
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>On-disk shape of a hand-added app.</summary>
    private sealed class UserApp
    {
        public string? Name { get; set; }
        public long AppStoreId { get; set; }
        public string? BundleId { get; set; }
        public string? IconUrl { get; set; }
        public string? IconUrlLarge { get; set; }
        public string? Category { get; set; }
        public string? LatestVersion { get; set; }
        public string? Developer { get; set; }
        public long? FileSizeBytes { get; set; }
        public string? MinimumOsVersion { get; set; }

        public static UserApp From(AppEntry e) => new()
        {
            Name = e.Name,
            AppStoreId = e.AppStoreId,
            BundleId = e.BundleId,
            IconUrl = e.IconUrl,
            IconUrlLarge = e.IconUrlLarge,
            Category = e.Category,
            LatestVersion = e.LatestVersion,
            Developer = e.Developer,
            FileSizeBytes = e.FileSizeBytes,
            MinimumOsVersion = e.MinimumOsVersion,
        };
    }

    private sealed class CachedMeta
    {
        public string? BundleId { get; set; }
        public string? IconUrl { get; set; }
        public string? IconUrlLarge { get; set; }
        public string? Category { get; set; }
        public string? LatestVersion { get; set; }
        public string? Developer { get; set; }
        public long? FileSizeBytes { get; set; }
        public string? MinimumOsVersion { get; set; }

        public static CachedMeta From(AppEntry e) => new()
        {
            BundleId = e.BundleId,
            IconUrl = e.IconUrl,
            IconUrlLarge = e.IconUrlLarge,
            Category = e.Category,
            LatestVersion = e.LatestVersion,
            Developer = e.Developer,
            FileSizeBytes = e.FileSizeBytes,
            MinimumOsVersion = e.MinimumOsVersion,
        };

        public void ApplyTo(AppEntry e)
        {
            e.BundleId = BundleId;
            e.IconUrl = IconUrl;
            e.IconUrlLarge = IconUrlLarge;
            e.Category = Category;
            e.LatestVersion = LatestVersion;
            e.Developer = Developer;
            e.FileSizeBytes = FileSizeBytes;
            e.MinimumOsVersion = MinimumOsVersion;
        }
    }
}
