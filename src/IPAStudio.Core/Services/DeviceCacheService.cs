using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.HouseArrest;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.Plist;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

public enum DeviceCacheScope
{
    Device = 0,
    LocalPc = 1,
}

public enum DeviceCacheKind
{
    DeviceInstallStaging = 0,
    DeviceCrashLogs = 1,
    DeviceAppCaches = 2,
    LocalDeviceIcons = 3,
    LocalPhotoCache = 4,
    LocalAppCaches = 5,
    LocalDownloadedIpas = 6,
}

public sealed record DeviceCacheEntry(string Path, long Bytes, string? BundleId = null);

public sealed class DeviceCacheGroup
{
    public required DeviceCacheKind Kind { get; init; }
    public required DeviceCacheScope Scope { get; init; }
    public required string TitleKey { get; init; }
    public required string DisplayPath { get; init; }
    public required bool DefaultSelected { get; init; }
    public required IReadOnlyList<DeviceCacheEntry> Entries { get; init; }
    public long Bytes { get; init; }
    public int FileCount => Entries.Count;
    public bool IsUnavailable { get; init; }
}

public sealed class DeviceCacheScanReport
{
    public required string Udid { get; init; }
    public required IReadOnlyList<DeviceCacheGroup> Groups { get; init; }
    public long TotalBytes => Groups.Sum(g => g.Bytes);
    public int TotalFiles => Groups.Sum(g => g.FileCount);
}

/// <summary>
/// Scans and cleans disposable caches both on a connected iOS device (install staging
/// files, iOS crash reports, and container caches of sideloaded/developer apps) and in
/// IPA Studio's local PC cache folders.
/// </summary>
public sealed class DeviceCacheService
{
    private const int MaxRemoteDepth = 16;
    private readonly ToolLocator _tools;

    public DeviceCacheService(ToolLocator tools) => _tools = tools;

    public Task<DeviceCacheScanReport> ScanAsync(
        string udid,
        IReadOnlyList<InstalledApp>? installedApps = null,
        IProgress<string>? onStage = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            var groups = new List<DeviceCacheGroup>();

            if (!string.IsNullOrWhiteSpace(udid))
            {
                onStage?.Report("L.OnDevice.Cache.StageDeviceStaging");
                groups.Add(ScanDeviceStaging(udid, ct));

                onStage?.Report("L.OnDevice.Cache.StageCrashLogs");
                groups.Add(ScanDeviceCrashLogs(udid, ct));

                onStage?.Report("L.OnDevice.Cache.StageDeviceApps");
                groups.Add(ScanDeviceAppContainerCaches(udid, installedApps, ct));
            }

            onStage?.Report("L.OnDevice.Cache.StageLocal");
            groups.AddRange(ScanLocalGroups(udid, ct));

            var report = new DeviceCacheScanReport { Udid = udid, Groups = groups };
            AppLog.Info($"On-device cache scan ({udid}): {report.TotalFiles} files, {report.TotalBytes} bytes.");
            return report;
        }, ct);

    /// <summary>
    /// Scans IPA Studio's local PC cache folders, split into safe device/app caches and
    /// downloaded IPA archives. Exposed publicly for deterministic testing.
    /// </summary>
    public IReadOnlyList<DeviceCacheGroup> ScanLocalGroups(string? udid, CancellationToken ct = default)
    {
        var deviceIconsFolder = string.IsNullOrWhiteSpace(udid)
            ? _tools.DeviceIconCacheFolder
            : Path.Combine(_tools.DeviceIconCacheFolder, SanitizeCacheKey(udid));

        var deviceIcons = MeasureLocalFolders(
            DeviceCacheKind.LocalDeviceIcons,
            "L.OnDevice.Cache.Group.DeviceIcons",
            defaultSelected: true,
            new[] { deviceIconsFolder },
            ct);

        var photoCaches = MeasureLocalFolders(
            DeviceCacheKind.LocalPhotoCache,
            "L.OnDevice.Cache.Group.PhotoCache",
            defaultSelected: true,
            new[] { _tools.PhotoLibraryDbCacheFolder, _tools.PhotoThumbCacheFolder },
            ct);

        var appCacheEntries = new List<DeviceCacheEntry>();
        CollectLocalFolderEntries(_tools.IconCacheFolder, appCacheEntries, ct);
        CollectLocalFolderEntries(_tools.LocalIpaIconCacheFolder, appCacheEntries, ct);
        if (File.Exists(_tools.CatalogCacheFile))
            appCacheEntries.Add(new DeviceCacheEntry(_tools.CatalogCacheFile, SizeOf(_tools.CatalogCacheFile)));
        CollectLocalFolderEntries(_tools.TempFolder, appCacheEntries, ct);
        CollectStaleInstallers(appCacheEntries, ct);
        CollectOldLogs(appCacheEntries, ct);

        var appCaches = new DeviceCacheGroup
        {
            Kind = DeviceCacheKind.LocalAppCaches,
            Scope = DeviceCacheScope.LocalPc,
            TitleKey = "L.OnDevice.Cache.Group.AppCaches",
            DisplayPath = _tools.DataFolder,
            DefaultSelected = true,
            Entries = appCacheEntries,
            Bytes = appCacheEntries.Sum(e => e.Bytes),
        };

        var downloadedIpas = MeasureLocalFolders(
            DeviceCacheKind.LocalDownloadedIpas,
            "L.OnDevice.Cache.Group.DownloadedIpas",
            defaultSelected: false,
            new[] { _tools.AppsFolder },
            ct);

        return new[] { deviceIcons, photoCaches, appCaches, downloadedIpas };
    }

    public Task<CleanupResult> CleanAsync(
        string udid,
        IReadOnlyList<DeviceCacheGroup> selectedGroups,
        IProgress<CleanupProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            var active = selectedGroups.Where(g => g.FileCount > 0).ToList();
            long totalBytes = active.Sum(g => g.Bytes);
            int totalFiles = active.Sum(g => g.FileCount);
            long freed = 0;
            int deleted = 0;
            int skipped = 0;

            var clock = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;

            void Report(bool force)
            {
                if (progress is null) return;
                if (!force && clock.Elapsed - lastReport < TimeSpan.FromMilliseconds(60)) return;
                lastReport = clock.Elapsed;
                var fraction = totalBytes > 0 ? (double)freed / totalBytes
                             : totalFiles > 0 ? (double)deleted / totalFiles
                             : 1d;
                progress.Report(new CleanupProgress(
                    Math.Clamp(fraction, 0, 1), freed, totalBytes, deleted, totalFiles));
            }

            Report(force: true);

            foreach (var group in active)
            {
                ct.ThrowIfCancellationRequested();

                if (group.Scope == DeviceCacheScope.LocalPc)
                {
                    CleanLocalGroup(group, ref freed, ref deleted, ref skipped, () => Report(force: false), ct);
                }
                else
                {
                    CleanDeviceGroup(udid, group, ref freed, ref deleted, ref skipped, () => Report(force: false), ct);
                }
            }

            PruneLocalEmptyFolders(active);
            _tools.EnsureFolders();

            Report(force: true);
            AppLog.Info($"On-device cache clean ({udid}): {deleted} files deleted, {freed} bytes freed, {skipped} skipped.");
            return new CleanupResult(freed, deleted, skipped);
        }, ct);

    private static void CleanLocalGroup(
        DeviceCacheGroup group,
        ref long freed,
        ref int deleted,
        ref int skipped,
        Action onStep,
        CancellationToken ct)
    {
        foreach (var entry in group.Entries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var size = SizeOf(entry.Path);
                if (File.Exists(entry.Path))
                {
                    File.Delete(entry.Path);
                    freed += size > 0 ? size : entry.Bytes;
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                skipped++;
                AppLog.Warn($"Device cache clean: kept '{entry.Path}': {ex.Message}");
            }
            onStep();
        }
    }

    private void PruneLocalEmptyFolders(IReadOnlyList<DeviceCacheGroup> cleanedGroups)
    {
        foreach (var group in cleanedGroups.Where(g => g.Scope == DeviceCacheScope.LocalPc))
        {
            switch (group.Kind)
            {
                case DeviceCacheKind.LocalDeviceIcons:
                    PruneEmptyDirectories(_tools.DeviceIconCacheFolder);
                    break;
                case DeviceCacheKind.LocalPhotoCache:
                    PruneEmptyDirectories(_tools.PhotoLibraryDbCacheFolder);
                    PruneEmptyDirectories(_tools.PhotoThumbCacheFolder);
                    break;
                case DeviceCacheKind.LocalAppCaches:
                    PruneEmptyDirectories(_tools.IconCacheFolder);
                    PruneEmptyDirectories(_tools.LocalIpaIconCacheFolder);
                    PruneEmptyDirectories(_tools.TempFolder);
                    break;
                case DeviceCacheKind.LocalDownloadedIpas:
                    PruneEmptyDirectories(_tools.AppsFolder, keepRoot: true);
                    break;
            }
        }
    }

    // ─────────────────────────── Device AFC / CrashLogs / HouseArrest ───────────────────────────

    private static DeviceCacheGroup ScanDeviceStaging(string udid, CancellationToken ct)
    {
        var entries = new List<DeviceCacheEntry>();
        var unavailable = false;

        try
        {
            NativeDevice.EnsureLoaded();
            var afc = LibiMobileDevice.Instance.Afc;
            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                return UnavailableDeviceGroup(DeviceCacheKind.DeviceInstallStaging, "L.OnDevice.Cache.Group.DeviceStaging", "/PublicStaging");

            using (device)
            {
                if (afc.afc_client_start_service(device, out var client, "IPAStudio") != AfcError.Success)
                    return UnavailableDeviceGroup(DeviceCacheKind.DeviceInstallStaging, "L.OnDevice.Cache.Group.DeviceStaging", "/PublicStaging");

                using (client)
                {
                    WalkAfcDirectory(afc, client, "/PublicStaging", bundleId: null, entries, ct);
                    WalkAfcDirectory(afc, client, "/ApplicationArchives", bundleId: null, entries, ct);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            unavailable = true;
            AppLog.Warn($"Device staging scan failed: {ex.Message}");
        }

        return new DeviceCacheGroup
        {
            Kind = DeviceCacheKind.DeviceInstallStaging,
            Scope = DeviceCacheScope.Device,
            TitleKey = "L.OnDevice.Cache.Group.DeviceStaging",
            DisplayPath = "/PublicStaging, /ApplicationArchives",
            DefaultSelected = true,
            Entries = entries,
            Bytes = entries.Sum(e => e.Bytes),
            IsUnavailable = unavailable && entries.Count == 0,
        };
    }

    private static DeviceCacheGroup ScanDeviceCrashLogs(string udid, CancellationToken ct)
    {
        var entries = new List<DeviceCacheEntry>();
        var unavailable = false;

        try
        {
            NativeDevice.EnsureLoaded();
            var lockdown = LibiMobileDevice.Instance.Lockdown;
            var afc = LibiMobileDevice.Instance.Afc;

            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                return UnavailableDeviceGroup(DeviceCacheKind.DeviceCrashLogs, "L.OnDevice.Cache.Group.CrashLogs", "CrashReporter");

            using (device)
            {
                if (lockdown.lockdownd_client_new_with_handshake(device, out var ldClient, "IPAStudio") != LockdownError.Success)
                    return UnavailableDeviceGroup(DeviceCacheKind.DeviceCrashLogs, "L.OnDevice.Cache.Group.CrashLogs", "CrashReporter");

                using (ldClient)
                {
                    if (lockdown.lockdownd_start_service(ldClient, "com.apple.crashreportcopymobile", out var descriptor) != LockdownError.Success)
                        return UnavailableDeviceGroup(DeviceCacheKind.DeviceCrashLogs, "L.OnDevice.Cache.Group.CrashLogs", "CrashReporter");

                    using (descriptor)
                    {
                        if (afc.afc_client_new(device, descriptor, out var client) != AfcError.Success)
                            return UnavailableDeviceGroup(DeviceCacheKind.DeviceCrashLogs, "L.OnDevice.Cache.Group.CrashLogs", "CrashReporter");

                        using (client)
                        {
                            WalkAfcDirectory(afc, client, "/", bundleId: null, entries, ct);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            unavailable = true;
            AppLog.Warn($"Device crash logs scan failed: {ex.Message}");
        }

        return new DeviceCacheGroup
        {
            Kind = DeviceCacheKind.DeviceCrashLogs,
            Scope = DeviceCacheScope.Device,
            TitleKey = "L.OnDevice.Cache.Group.CrashLogs",
            DisplayPath = "/var/mobile/Library/Logs/CrashReporter",
            DefaultSelected = true,
            Entries = entries,
            Bytes = entries.Sum(e => e.Bytes),
            IsUnavailable = unavailable && entries.Count == 0,
        };
    }

    private static DeviceCacheGroup ScanDeviceAppContainerCaches(
        string udid,
        IReadOnlyList<InstalledApp>? installedApps,
        CancellationToken ct)
    {
        var entries = new List<DeviceCacheEntry>();

        // Only non-App-Store (sideloaded/developer) apps ever expose VendContainer;
        // probing hundreds of App Store apps over USB would waste seconds for guaranteed rejections.
        var candidates = (installedApps ?? Array.Empty<InstalledApp>())
            .Where(a => !a.IsFromStore && !string.IsNullOrWhiteSpace(a.BundleId))
            .ToList();

        if (candidates.Count == 0)
        {
            return new DeviceCacheGroup
            {
                Kind = DeviceCacheKind.DeviceAppCaches,
                Scope = DeviceCacheScope.Device,
                TitleKey = "L.OnDevice.Cache.Group.DeviceAppCaches",
                DisplayPath = "/Library/Caches, /tmp",
                DefaultSelected = true,
                Entries = entries,
                Bytes = 0,
            };
        }

        try
        {
            NativeDevice.EnsureLoaded();
            var lib = LibiMobileDevice.Instance;

            foreach (var app in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!TryOpenVendContainer(lib, udid, app.BundleId, out var device, out var house, out var afcClient))
                        continue;

                    using (device)
                    using (house)
                    using (afcClient)
                    {
                        WalkAfcDirectory(lib.Afc, afcClient, "/Library/Caches", app.BundleId, entries, ct);
                        WalkAfcDirectory(lib.Afc, afcClient, "/tmp", app.BundleId, entries, ct);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* single container unavailable; skip */ }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"Device app container cache scan failed: {ex.Message}");
        }

        return new DeviceCacheGroup
        {
            Kind = DeviceCacheKind.DeviceAppCaches,
            Scope = DeviceCacheScope.Device,
            TitleKey = "L.OnDevice.Cache.Group.DeviceAppCaches",
            DisplayPath = "/Library/Caches, /tmp",
            DefaultSelected = true,
            Entries = entries,
            Bytes = entries.Sum(e => e.Bytes),
        };
    }

    private static void CleanDeviceGroup(
        string udid,
        DeviceCacheGroup group,
        ref long freed,
        ref int deleted,
        ref int skipped,
        Action onStep,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(udid) || group.Entries.Count == 0) return;

        try
        {
            NativeDevice.EnsureLoaded();
            var lib = LibiMobileDevice.Instance;

            switch (group.Kind)
            {
                case DeviceCacheKind.DeviceInstallStaging:
                {
                    var opened = false;
                    if (NativeDevice.Open(udid, out var stDev) == iDeviceError.Success)
                    {
                        using (stDev)
                        {
                            if (lib.Afc.afc_client_start_service(stDev, out var afcClient, "IPAStudio") == AfcError.Success)
                            {
                                opened = true;
                                using (afcClient)
                                {
                                    DeleteAfcEntries(lib.Afc, afcClient, group.Entries, ref freed, ref deleted, ref skipped, onStep, ct);
                                }
                            }
                        }
                    }
                    if (!opened) skipped += group.Entries.Count;
                    break;
                }

                case DeviceCacheKind.DeviceCrashLogs:
                {
                    var opened = false;
                    if (NativeDevice.Open(udid, out var crDev) == iDeviceError.Success)
                    {
                        using (crDev)
                        {
                            if (lib.Lockdown.lockdownd_client_new_with_handshake(crDev, out var ldClient, "IPAStudio") == LockdownError.Success)
                            {
                                using (ldClient)
                                {
                                    if (lib.Lockdown.lockdownd_start_service(ldClient, "com.apple.crashreportcopymobile", out var desc) == LockdownError.Success)
                                    {
                                        using (desc)
                                        {
                                            if (lib.Afc.afc_client_new(crDev, desc, out var afcClient) == AfcError.Success)
                                            {
                                                opened = true;
                                                using (afcClient)
                                                {
                                                    DeleteAfcEntries(lib.Afc, afcClient, group.Entries, ref freed, ref deleted, ref skipped, onStep, ct);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (!opened) skipped += group.Entries.Count;
                    break;
                }

                case DeviceCacheKind.DeviceAppCaches:
                    foreach (var byBundle in group.Entries.GroupBy(e => e.BundleId ?? "", StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(byBundle.Key))
                        {
                            skipped += byBundle.Count();
                            continue;
                        }
                        if (!TryOpenVendContainer(lib, udid, byBundle.Key, out var appDev, out var house, out var afcClient))
                        {
                            skipped += byBundle.Count();
                            continue;
                        }

                        using (appDev)
                        using (house)
                        using (afcClient)
                        {
                            DeleteAfcEntries(lib.Afc, afcClient, byBundle, ref freed, ref deleted, ref skipped, onStep, ct);
                        }
                    }
                    break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"Device cache clean ({group.Kind}) failed: {ex.Message}");
            skipped += group.Entries.Count;
        }
    }

    private static void DeleteAfcEntries(
        IAfcApi afc,
        AfcClientHandle client,
        IEnumerable<DeviceCacheEntry> entries,
        ref long freed,
        ref int deleted,
        ref int skipped,
        Action onStep,
        CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var err = afc.afc_remove_path(client, entry.Path);
                if (err == AfcError.Success)
                {
                    freed += entry.Bytes;
                    deleted++;
                }
                else
                {
                    skipped++;
                }
            }
            catch
            {
                skipped++;
            }
            onStep();
        }
    }

    private static bool TryOpenVendContainer(
        ILibiMobileDevice lib,
        string udid,
        string bundleId,
        out iDeviceHandle device,
        out HouseArrestClientHandle house,
        out AfcClientHandle afc)
    {
        device = null!;
        house = null!;
        afc = null!;

        if (NativeDevice.Open(udid, out device) != iDeviceError.Success)
            return false;

        try
        {
            if (lib.HouseArrest.house_arrest_client_start_service(device, out house, "IPAStudio") != HouseArrestError.Success)
            {
                device.Dispose();
                return false;
            }

            if (lib.HouseArrest.house_arrest_send_command(house, "VendContainer", bundleId) != HouseArrestError.Success ||
                lib.HouseArrest.house_arrest_get_result(house, out var response) != HouseArrestError.Success)
            {
                house.Dispose();
                device.Dispose();
                return false;
            }

            var complete = false;
            using (response)
            {
                var item = lib.Plist.plist_dict_get_item(response, "Status");
                if (item is not null && !item.IsInvalid && !item.IsClosed)
                {
                    try
                    {
                        lib.Plist.plist_get_string_val(item, out var status);
                        complete = string.Equals(status, "Complete", StringComparison.OrdinalIgnoreCase);
                    }
                    finally
                    {
                        item.SetHandleAsInvalid();
                    }
                }
            }

            if (!complete || lib.HouseArrest.afc_client_new_from_house_arrest_client(house, out afc) != AfcError.Success)
            {
                house.Dispose();
                device.Dispose();
                return false;
            }

            return true;
        }
        catch
        {
            house?.Dispose();
            device?.Dispose();
            return false;
        }
    }

    private static void WalkAfcDirectory(
        IAfcApi afc,
        AfcClientHandle client,
        string remoteDir,
        string? bundleId,
        List<DeviceCacheEntry> entries,
        CancellationToken ct,
        int depth = 0)
    {
        if (depth > MaxRemoteDepth) return;
        ct.ThrowIfCancellationRequested();

        if (afc.afc_read_directory(client, remoteDir, out ReadOnlyCollection<string> items) != AfcError.Success)
            return;

        foreach (var name in items)
        {
            if (string.IsNullOrEmpty(name) || name is "." or "..") continue;
            ct.ThrowIfCancellationRequested();

            var fullPath = remoteDir == "/" ? "/" + name : $"{remoteDir}/{name}";
            if (afc.afc_get_file_info(client, fullPath, out ReadOnlyCollection<string> info) != AfcError.Success)
                continue;

            var isDir = false;
            long size = 0;
            for (var i = 0; i + 1 < info.Count; i += 2)
            {
                if (info[i] == "st_ifmt" && info[i + 1] == "S_IFDIR") isDir = true;
                else if (info[i] == "st_size" && long.TryParse(info[i + 1], out var parsed)) size = parsed;
            }

            if (isDir)
                WalkAfcDirectory(afc, client, fullPath, bundleId, entries, ct, depth + 1);
            else
                entries.Add(new DeviceCacheEntry(fullPath, Math.Max(0, size), bundleId));
        }
    }

    private static DeviceCacheGroup UnavailableDeviceGroup(DeviceCacheKind kind, string titleKey, string path) => new()
    {
        Kind = kind,
        Scope = DeviceCacheScope.Device,
        TitleKey = titleKey,
        DisplayPath = path,
        DefaultSelected = true,
        Entries = Array.Empty<DeviceCacheEntry>(),
        Bytes = 0,
        IsUnavailable = true,
    };

    // ─────────────────────────── Local PC folder helpers ───────────────────────────

    private static DeviceCacheGroup MeasureLocalFolders(
        DeviceCacheKind kind,
        string titleKey,
        bool defaultSelected,
        IEnumerable<string> folders,
        CancellationToken ct)
    {
        var list = folders.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var entries = new List<DeviceCacheEntry>();
        foreach (var folder in list)
            CollectLocalFolderEntries(folder, entries, ct);

        return new DeviceCacheGroup
        {
            Kind = kind,
            Scope = DeviceCacheScope.LocalPc,
            TitleKey = titleKey,
            DisplayPath = string.Join("; ", list),
            DefaultSelected = defaultSelected,
            Entries = entries,
            Bytes = entries.Sum(e => e.Bytes),
        };
    }

    private static void CollectLocalFolderEntries(string folder, List<DeviceCacheEntry> entries, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                entries.Add(new DeviceCacheEntry(file, SizeOf(file)));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"Device cache scan: could not read '{folder}': {ex.Message}");
        }
    }

    private static void CollectStaleInstallers(List<DeviceCacheEntry> entries, CancellationToken ct)
    {
        var folder = Path.GetTempPath();
        try
        {
            foreach (var pattern in new[] { "IPAStudio-Setup-*.exe", "IPAStudio-Update.exe" })
            {
                foreach (var file in Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    entries.Add(new DeviceCacheEntry(file, SizeOf(file)));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* ignore */ }
    }

    private static void CollectOldLogs(List<DeviceCacheEntry> entries, CancellationToken ct)
    {
        var current = AppLog.FilePath;
        var folder = Path.GetDirectoryName(current) ?? "";
        if (!Directory.Exists(folder)) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "ipastudio-*.log"))
            {
                ct.ThrowIfCancellationRequested();
                if (string.Equals(file, current, StringComparison.OrdinalIgnoreCase)) continue;
                entries.Add(new DeviceCacheEntry(file, SizeOf(file)));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* ignore */ }
    }

    private static long SizeOf(string file)
    {
        try { return new FileInfo(file).Length; }
        catch { return 0; }
    }

    private static void PruneEmptyDirectories(string root, bool keepRoot = false)
    {
        try
        {
            if (!Directory.Exists(root)) return;

            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                                         .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch { /* ignore */ }
            }

            if (!keepRoot && !Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
        }
        catch { /* ignore */ }
    }

    private static string SanitizeCacheKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "unknown";
        var sb = new StringBuilder(key.Length);
        foreach (var ch in key)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        var safe = sb.ToString();
        return safe.Length <= 120 ? safe : safe[..120];
    }
}
