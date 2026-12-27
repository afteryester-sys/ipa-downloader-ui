using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using IPAStudio.Core.Diagnostics;

namespace IPAStudio.Core.Services;

/// <summary>Parsed metadata from an Apple <c>.mobileprovision</c> profile.</summary>
public sealed record ProvisioningProfileInfo(
    string Name,
    string TeamName,
    string TeamIdentifier,
    string ApplicationIdentifier,
    DateTimeOffset? ExpirationDate,
    IReadOnlyList<string> ProvisionedUdids,
    bool ProvisionsAllDevices)
{
    public bool IsExpired => ExpirationDate.HasValue && ExpirationDate.Value <= DateTimeOffset.UtcNow;

    public int DaysRemaining => ExpirationDate.HasValue
        ? (int)Math.Floor((ExpirationDate.Value - DateTimeOffset.UtcNow).TotalDays)
        : 0;

    public bool SupportsUdid(string? udid)
    {
        if (ProvisionsAllDevices) return true;
        if (string.IsNullOrWhiteSpace(udid)) return false;
        var clean = udid.Trim();
        return ProvisionedUdids.Any(u => string.Equals(u.Trim(), clean, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Persisted record of a signed custom IPA for 1-click Wi-Fi re-signing.</summary>
public sealed record SignedAppRecord(
    string Id,
    string DisplayName,
    string BundleId,
    string SourceIpaPath,
    string? LastSignedIpaPath,
    string CertPath,
    string ProvisionPath,
    string? TargetUdid,
    DateTimeOffset LastSignedAtUtc,
    DateTimeOffset? ExpiresAtUtc)
{
    public int DaysRemaining => ExpiresAtUtc.HasValue
        ? (int)Math.Floor((ExpiresAtUtc.Value - DateTimeOffset.UtcNow).TotalDays)
        : 0;
}

/// <summary>Outcome of signing (and optionally installing) a custom IPA.</summary>
public sealed record IpaSignResult(
    bool Success,
    string? SignedIpaPath = null,
    bool Installed = false,
    string? Error = null,
    string? LogOutput = null);

/// <summary>
/// Signs and re-signs custom/self-written IPA files using <c>zsign.exe</c> with a developer
/// <c>.p12</c> certificate and <c>.mobileprovision</c> profile, then optionally installs directly
/// onto a connected iPhone/iPad over USB or Wi-Fi via <see cref="InstallService"/>.
/// </summary>
public sealed class IpaSignerService
{
    private readonly InstallService _install;
    private readonly string _historyPath;
    private readonly string _signedOutputDir;
    private readonly string _localZsignDir;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public IpaSignerService(InstallService install)
    {
        _install = install;
        var dataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IPAStudio");
        _historyPath = Path.Combine(dataRoot, "signed_apps.json");
        _signedOutputDir = Path.Combine(dataRoot, "signed_ipas");
        _localZsignDir = Path.Combine(dataRoot, "tools", "zsign");
    }

    /// <summary>Returns the resolved path to <c>zsign.exe</c>, or null if not installed yet.</summary>
    public string? FindZsignPath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "tools", "zsign", "zsign.exe"),
            Path.Combine(baseDir, "tools", "zsign.exe"),
            Path.Combine(_localZsignDir, "zsign.exe"),
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }

        // Check PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "zsign.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        return null;
    }

    /// <summary>
    /// Downloads the latest Windows build of <c>zsign.exe</c> from GitHub Releases into
    /// <c>%LocalAppData%\IPAStudio\tools\zsign\zsign.exe</c>.
    /// </summary>
    public async Task<(bool Ok, string? Path, string? Error)> TryDownloadZsignAsync(
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        try
        {
            status?.Report("Поиск последней версии zsign для Windows…");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "IPAStudio");

            var releaseJson = await http.GetStringAsync(
                "https://api.github.com/repos/zhlynn/zsign/releases/latest", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(releaseJson);
            if (!doc.RootElement.TryGetProperty("assets", out var assets))
                return (false, null, "В релизе zhlynn/zsign не найден Windows-архив.");

            string? downloadUrl = null;
            string? assetName = null;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Contains("win", StringComparison.OrdinalIgnoreCase) &&
                    (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                {
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    assetName = name;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(assetName))
                return (false, null, "В последнем релизе zsign нет сборки для Windows. Укажите путь к zsign.exe вручную.");

            Directory.CreateDirectory(_localZsignDir);
            status?.Report($"Скачивание {assetName}…");
            var bytes = await http.GetByteArrayAsync(downloadUrl, ct).ConfigureAwait(false);

            var destExe = Path.Combine(_localZsignDir, "zsign.exe");
            if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                await File.WriteAllBytesAsync(destExe, bytes, ct).ConfigureAwait(false);
                return (true, destExe, null);
            }

            var tempZip = Path.Combine(_localZsignDir, "zsign_download.zip");
            await File.WriteAllBytesAsync(tempZip, bytes, ct).ConfigureAwait(false);
            try
            {
                ZipFile.ExtractToDirectory(tempZip, _localZsignDir, overwriteFiles: true);
                var found = Directory.EnumerateFiles(_localZsignDir, "zsign.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found is null)
                    return (false, null, "Архив скачан, но zsign.exe внутри не найден.");
                if (!string.Equals(found, destExe, StringComparison.OrdinalIgnoreCase))
                    File.Copy(found, destExe, overwrite: true);
                return (true, destExe, null);
            }
            finally
            {
                try { File.Delete(tempZip); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            return (false, null, "Загрузка отменена.");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"IpaSignerService: zsign download failed: {ex.Message}");
            return (false, null, ex.Message);
        }
    }

    /// <summary>Extracts and parses the XML plist embedded in a <c>.mobileprovision</c> CMS blob.</summary>
    public static ProvisioningProfileInfo? ParseMobileProvisionFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        return ParseMobileProvisionBytes(File.ReadAllBytes(path));
    }

    public static ProvisioningProfileInfo? ParseMobileProvisionBytes(byte[] rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0) return null;
        var text = Encoding.UTF8.GetString(rawBytes);
        var start = text.IndexOf("<?xml", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = text.IndexOf("<plist", StringComparison.OrdinalIgnoreCase);
        var end = text.IndexOf("</plist>", StringComparison.OrdinalIgnoreCase);
        if (start < 0 || end < 0 || end <= start) return null;

        var xml = text.Substring(start, (end + "</plist>".Length) - start);
        return ParseMobileProvisionXml(xml);
    }

    public static ProvisioningProfileInfo? ParseMobileProvisionXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml);
            var rootDict = doc.Root?.Element("dict");
            if (rootDict is null) return null;

            var name = ReadDictString(rootDict, "Name") ?? "Profile";
            var teamName = ReadDictString(rootDict, "TeamName") ?? "";
            var teamIds = ReadDictStringArray(rootDict, "TeamIdentifier");
            var teamId = teamIds.FirstOrDefault() ?? "";
            var udids = ReadDictStringArray(rootDict, "ProvisionedDevices");
            var allDevices = ReadDictBool(rootDict, "ProvisionsAllDevices");
            var expStr = ReadDictString(rootDict, "ExpirationDate", expectedTag: "date");
            DateTimeOffset? expiration = DateTimeOffset.TryParse(
                expStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : null;

            var entitlements = ReadDictElement(rootDict, "Entitlements", "dict");
            var appId = entitlements != null ? ReadDictString(entitlements, "application-identifier") ?? "" : "";

            return new ProvisioningProfileInfo(
                name, teamName, teamId, appId, expiration, udids, allDevices);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"IpaSignerService: failed to parse mobileprovision XML: {ex.Message}");
            return null;
        }
    }

    /// <summary>Loads persisted signed-app history for 1-click Wi-Fi re-signing.</summary>
    public List<SignedAppRecord> LoadHistory()
    {
        try
        {
            if (!File.Exists(_historyPath)) return new List<SignedAppRecord>();
            var json = File.ReadAllText(_historyPath);
            return JsonSerializer.Deserialize<List<SignedAppRecord>>(json, JsonOptions) ?? new List<SignedAppRecord>();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"IpaSignerService: failed to load signed apps history: {ex.Message}");
            return new List<SignedAppRecord>();
        }
    }

    public void SaveHistory(IReadOnlyList<SignedAppRecord> records)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
            File.WriteAllText(_historyPath, JsonSerializer.Serialize(records, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"IpaSignerService: failed to save signed apps history: {ex.Message}");
        }
    }

    /// <summary>
    /// Signs <paramref name="sourceIpaPath"/> with <c>zsign.exe</c>, optionally installs it to
    /// <paramref name="targetUdid"/> over USB or Wi-Fi, and updates the Wi-Fi re-sign history.
    /// </summary>
    public async Task<IpaSignResult> SignAndInstallAsync(
        string sourceIpaPath,
        string p12Path,
        string p12Password,
        string mobileProvisionPath,
        string? customBundleId = null,
        string? customDisplayName = null,
        string? targetUdid = null,
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceIpaPath) || !File.Exists(sourceIpaPath))
            return new IpaSignResult(false, Error: "Файл .ipa не найден.");
        if (string.IsNullOrWhiteSpace(p12Path) || !File.Exists(p12Path))
            return new IpaSignResult(false, Error: "Файл сертификата .p12 не найден.");
        if (string.IsNullOrWhiteSpace(mobileProvisionPath) || !File.Exists(mobileProvisionPath))
            return new IpaSignResult(false, Error: "Файл профиля .mobileprovision не найден.");

        var zsignPath = FindZsignPath();
        if (zsignPath is null)
            return new IpaSignResult(false, Error: "zsign.exe не найден. Нажмите «Скачать zsign» или установите его в tools\\zsign\\zsign.exe.");

        var profile = ParseMobileProvisionFile(mobileProvisionPath);
        if (profile is { IsExpired: true })
            return new IpaSignResult(false, Error: $"Срок действия профиля «{profile.Name}» истёк ({profile.ExpirationDate:dd.MM.yyyy}).");

        Directory.CreateDirectory(_signedOutputDir);
        var stem = Path.GetFileNameWithoutExtension(sourceIpaPath);
        var safeStem = string.Concat(stem.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var outputIpa = Path.Combine(_signedOutputDir, $"{safeStem}_signed_{DateTime.Now:yyyyMMdd_HHmmss}.ipa");

        status?.Report("Подпись IPA с помощью zsign…");

        var args = new StringBuilder();
        args.Append($"-k \"{p12Path}\" ");
        args.Append($"-p \"{p12Password ?? ""}\" ");
        args.Append($"-m \"{mobileProvisionPath}\" ");
        if (!string.IsNullOrWhiteSpace(customBundleId))
            args.Append($"-b \"{customBundleId.Trim()}\" ");
        if (!string.IsNullOrWhiteSpace(customDisplayName))
            args.Append($"-n \"{customDisplayName.Trim()}\" ");
        args.Append($"-z 5 -o \"{outputIpa}\" \"{sourceIpaPath}\"");

        var psi = new ProcessStartInfo
        {
            FileName = zsignPath,
            Arguments = args.ToString(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var outputLog = new StringBuilder();
        try
        {
            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить zsign.exe.");

            var stdOutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stdErrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdOut = await stdOutTask.ConfigureAwait(false);
            var stdErr = await stdErrTask.ConfigureAwait(false);
            outputLog.AppendLine(stdOut);
            if (!string.IsNullOrWhiteSpace(stdErr)) outputLog.AppendLine(stdErr);

            if (proc.ExitCode != 0 || !File.Exists(outputIpa) || new FileInfo(outputIpa).Length == 0)
            {
                var errMsg = string.IsNullOrWhiteSpace(stdErr) ? stdOut.Trim() : stdErr.Trim();
                if (string.IsNullOrWhiteSpace(errMsg)) errMsg = $"zsign завершился с кодом {proc.ExitCode}.";
                AppLog.Warn($"IpaSignerService: zsign failed ({proc.ExitCode}): {errMsg}");
                return new IpaSignResult(false, Error: errMsg, LogOutput: outputLog.ToString());
            }
        }
        catch (OperationCanceledException)
        {
            return new IpaSignResult(false, Error: "Подпись отменена.");
        }
        catch (Exception ex)
        {
            return new IpaSignResult(false, Error: ex.Message, LogOutput: outputLog.ToString());
        }

        var installed = false;
        if (!string.IsNullOrWhiteSpace(targetUdid))
        {
            status?.Report("Установка подписанного IPA на iPhone…");
            var installProgress = new Progress<InstallProgress>(p =>
            {
                status?.Report($"Установка: {p.Percent:0}%");
            });

            InstallResult installResult;
            try
            {
                installResult = await _install.InstallAsync(
                    targetUdid,
                    outputIpa,
                    installProgress,
                    ct,
                    bundleId: string.IsNullOrWhiteSpace(customBundleId) ? null : customBundleId.Trim(),
                    allowAccountMismatch: true,
                    skipLicenseCheck: true).ConfigureAwait(false);
            }
            finally
            {
                _install.ReleaseAfcSession(targetUdid);
            }

            if (!installResult.Success)
            {
                return new IpaSignResult(
                    false,
                    SignedIpaPath: outputIpa,
                    Installed: false,
                    Error: $"IPA подписан, но установка не удалась: {installResult.Error}",
                    LogOutput: outputLog.ToString());
            }
            installed = true;
        }

        // Save/update history entry for 1-click Wi-Fi re-signing
        var displayName = !string.IsNullOrWhiteSpace(customDisplayName)
            ? customDisplayName.Trim()
            : stem;
        var bundleId = !string.IsNullOrWhiteSpace(customBundleId)
            ? customBundleId.Trim()
            : (profile?.ApplicationIdentifier ?? "");

        var history = LoadHistory();
        var existingIdx = history.FindIndex(h =>
            string.Equals(h.SourceIpaPath, sourceIpaPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(h.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));

        var record = new SignedAppRecord(
            Id: existingIdx >= 0 ? history[existingIdx].Id : Guid.NewGuid().ToString("N"),
            DisplayName: displayName,
            BundleId: bundleId,
            SourceIpaPath: sourceIpaPath,
            LastSignedIpaPath: outputIpa,
            CertPath: p12Path,
            ProvisionPath: mobileProvisionPath,
            TargetUdid: targetUdid,
            LastSignedAtUtc: DateTimeOffset.UtcNow,
            ExpiresAtUtc: profile?.ExpirationDate);

        if (existingIdx >= 0) history[existingIdx] = record;
        else history.Insert(0, record);
        SaveHistory(history);

        status?.Report(installed ? "Готово! Приложение подписано и установлено." : "Готово! IPA успешно подписан.");
        return new IpaSignResult(true, SignedIpaPath: outputIpa, Installed: installed, LogOutput: outputLog.ToString());
    }

    private static XElement? ReadDictElement(XElement dict, string key, string expectedTag)
    {
        var items = dict.Elements().ToList();
        for (var i = 0; i + 1 < items.Count; i++)
        {
            if (items[i].Name.LocalName == "key" &&
                string.Equals(items[i].Value, key, StringComparison.Ordinal) &&
                string.Equals(items[i + 1].Name.LocalName, expectedTag, StringComparison.OrdinalIgnoreCase))
            {
                return items[i + 1];
            }
        }
        return null;
    }

    private static string? ReadDictString(XElement dict, string key, string expectedTag = "string")
        => ReadDictElement(dict, key, expectedTag)?.Value?.Trim();

    private static bool ReadDictBool(XElement dict, string key)
    {
        var items = dict.Elements().ToList();
        for (var i = 0; i + 1 < items.Count; i++)
        {
            if (items[i].Name.LocalName == "key" &&
                string.Equals(items[i].Value, key, StringComparison.Ordinal))
            {
                return string.Equals(items[i + 1].Name.LocalName, "true", StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    private static List<string> ReadDictStringArray(XElement dict, string key)
    {
        var arr = ReadDictElement(dict, key, "array");
        if (arr is null) return new List<string>();
        return arr.Elements("string").Select(e => e.Value.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToList();
    }
}
