using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Tools;
using Microsoft.Win32;

namespace IPAStudio.Core.Services;

public enum DependencyState
{
    Unknown,
    Checking,
    Ok,
    Missing,
    Installing,
    Failed,
}

public sealed record AppleEnvironmentSnapshot
{
    public string? ClassicServiceName { get; init; }
    public bool ClassicServiceKeyExists { get; init; }
    public bool ClassicServiceRunning { get; init; }
    public bool ClassicServiceStopped { get; init; }
    public bool ClassicAmdsRegistryExists { get; init; }
    public bool ClassicAmdsExeExists { get; init; }
    public bool ClassicITunesExeExists { get; init; }
    public bool ClassicITunesUninstallExists { get; init; }
    public string? ClassicITunesVersion { get; init; }
    public string? ClassicITunesUninstallCmd { get; init; }
    public bool IsLegacyITunes { get; init; }
    public bool StoreITunesInstalled { get; init; }
    public string? StoreITunesVersion { get; init; }
    public bool StoreAppleDevicesInstalled { get; init; }
    public string? StoreAppleDevicesVersion { get; init; }
    public bool StoreProcessRunning { get; init; }
    public bool UsbmuxPortListening { get; init; }
    public bool ClassicICloudInstalled { get; init; }
    public bool StoreICloudInstalled { get; init; }
}

public sealed record AppleEnvironmentEvaluation
{
    public DependencyState AppleDrivers { get; init; }
    public DependencyState ITunes { get; init; }
    public DependencyState ICloud { get; init; }
    public bool IsAppleServiceRunning { get; init; }
    public bool IsAppleServiceStopped { get; init; }
    public string AppleDriversDetail { get; init; } = "missing";
    public string ITunesDetail { get; init; } = "missing";
    public string? InstalledITunesVersion { get; init; }
    public string? InstalledAppleDevicesVersion { get; init; }
    public bool IsStoreITunes { get; init; }
    public bool HasAppleDevicesApp { get; init; }
    public bool HasLegacyConflict { get; init; }
}

public sealed class DependencyStatus
{
    public DependencyState AppleDrivers { get; set; } = DependencyState.Unknown;
    public DependencyState ITunes { get; set; } = DependencyState.Unknown;
    public DependencyState CliTools { get; set; } = DependencyState.Unknown;

    /// <summary>iCloud for Windows — only checked when ipatool v3 is active.</summary>
    public DependencyState ICloud { get; set; } = DependencyState.Unknown;

    /// <summary>True when Apple's usbmuxd service/process is currently active or listening on port 27015.</summary>
    public bool IsAppleServiceRunning { get; set; }

    /// <summary>True when classic Apple Mobile Device Service is installed but stopped.</summary>
    public bool IsAppleServiceStopped { get; set; }

    /// <summary>
    /// Diagnostic code describing what was found for Apple drivers:
    /// service_running, service_stopped, service_installed, store_process_running,
    /// store_installed_inactive, files_present, missing.
    /// </summary>
    public string AppleDriversDetail { get; set; } = "unknown";

    /// <summary>
    /// Diagnostic code describing what was found for iTunes / Apple Devices:
    /// desktop, store, apple_devices, drivers_only, missing.
    /// </summary>
    public string ITunesDetail { get; set; } = "unknown";

    /// <summary>Installed version of iTunes (or Apple Devices) if detected.</summary>
    public string? InstalledITunesVersion { get; set; }

    /// <summary>Installed version of Microsoft Store Apple Devices app if detected.</summary>
    public string? InstalledAppleDevicesVersion { get; set; }

    /// <summary>True when Microsoft Store iTunes is the active iTunes installation.</summary>
    public bool IsStoreITunes { get; set; }

    /// <summary>True when Microsoft Store Apple Devices app is installed.</summary>
    public bool HasAppleDevicesApp { get; set; }

    /// <summary>True when an older conflicting iTunes (e.g. 12.6.5.3) is preventing modern driver setup.</summary>
    public bool HasLegacyConflict { get; set; }

    /// <summary>Name of the detected classic Windows service (if any).</summary>
    public string? AppleServiceName { get; set; }

    /// <summary>Path to downloaded iTunes installer in Downloads/Temp.</summary>
    public string? DownloadedInstallerPath { get; set; }

    /// <summary>Comma-separated names of missing/outdated CLI tool binaries, if any.</summary>
    public string? CliToolsDetail { get; set; }

    /// <summary>Concrete reason for the last failed install/start operation (e.g. "uac_cancelled").</summary>
    public string? LastError { get; set; }

    /// <summary>True when Apple drivers are installed via Microsoft Store but not currently active on port 27015.</summary>
    public bool IsStoreInactive =>
        AppleDrivers == DependencyState.Ok
        && string.Equals(AppleDriversDetail, "store_installed_inactive", StringComparison.Ordinal);

    /// <summary>Everything required for device detection and installs is present.</summary>
    public bool AllReady =>
        AppleDrivers == DependencyState.Ok && CliTools == DependencyState.Ok;

    /// <summary>
    /// True when everything is installed AND Apple's service doesn't need manual startup/activation,
    /// so SetupView can safely auto-continue to Login.
    /// </summary>
    public bool CanAutoContinue =>
        AllReady && !IsAppleServiceStopped && !IsStoreInactive;
}

/// <summary>
/// Autonomous environment setup: verifies and installs everything the app
/// needs to talk to an iPhone.
///
///  1. Apple Mobile Device Support (USB driver + service) — classic iTunes,
///     standalone AMDS, Microsoft Store iTunes, or Apple Devices app.
///  2. iTunes / Apple Devices (provides drivers and USB/usbmuxd transport).
///  3. Bundled CLI tools (active ipatool backend + libimobiledevice) —
///     auto-downloaded when missing so portable copies also work seamlessly.
/// </summary>
public sealed class DependencyService
{
    private const string ITunesDownloadUrl = "https://www.apple.com/itunes/download/win64";
    private const int UsbmuxPort = 27015;
    private const long MinITunesInstallerBytes = 50L * 1024 * 1024;
    private const long MinICloudInstallerBytes = 5L * 1024 * 1024;
    private const int WingetAlreadyInstalledExitCode = unchecked((int)0x8A15002B); // APPINSTALLER_CLI_ERROR_UPDATE_NOT_APPLICABLE
    private const int WingetPackageAlreadyInstalledExitCode = unchecked((int)0x8A150061); // APPINSTALLER_CLI_ERROR_PACKAGE_ALREADY_INSTALLED
    private const int MsiUserCancelledExitCode = 1602; // ERROR_INSTALL_USEREXIT
    private const int MsiRebootRequiredExitCode = 3010; // ERROR_SUCCESS_REBOOT_REQUIRED

    private static readonly string[] AppleServiceNames =
    [
        "Apple Mobile Device Service",
        "Apple Mobile Device",
    ];

    private static readonly string[] ImobiledeviceExecutables =
    [
        "ideviceinstaller.exe",
        "idevice_id.exe",
        "ideviceinfo.exe",
        "idevicepair.exe",
        "idevicediagnostics.exe",
    ];

    // Classic (non-Store) iCloud for Windows installer, hosted on Apple's own CDN.
    // This is the version ipatool v3's anisette needs (the Microsoft Store build
    // sandboxes the ADI DLLs where anisette can't reach them).
    private const string ICloudDownloadUrl =
        "https://updates.cdn-apple.com/2020/windows/001-39935-20200911-1A70AA56-F448-11EA-8CC0-99D41950005E/iCloudSetup.exe";

    private const string LegacyToolsRevision =
        "e3f14e64d7070d33481919269d4c5929612b1131";
    private const string RepoRaw =
        $"https://raw.githubusercontent.com/kda2495/IPA_Downloader/{LegacyToolsRevision}/MainApp";

    // Reproducible build from majd/ipatool commit 3aa4a86. It retries Apple's
    // FailureType 5002 through /r/redownload; the official 2.5.0 binary does not.
    private const string StandardIpatoolBuild = "2.5.0-ipa-studio.1";
    private const string StandardIpatoolSha256 =
        "12ffaf59186f1e203f7adffdf3f523b9d61b7da63c15cc4043c11505248ea286";

    // Matches build/Fetch-Tools.ps1 — ipatool-cpp (SAP & kbsync engine with Unicorn emulation).
    private const string IpatoolCppVersion = "1.0.10-store-amd";
    private const string IpatoolCppZipUrl =
        "https://github.com/afteryester-sys/ipa-downloader-ui/releases/download/tools-v1/windows_amd64_ipatool-cpp-1.0.10.zip";
    private const string IpatoolCppZipSha256 =
        "89a68bdd310854a2e6a6cc8296d64fee0fd529092130256aba98894bb7c73b12";
    private const string IpatoolCppExeSha256 =
        "bb097739bac263360e10d40d1010ce72d637d9b76c08121d75ee69656cee0d51";
    private const string IpatoolCppExeEntryName = "ipatool-cpp-windows-amd64.exe";

    private const string ImobiledeviceZipUrl =
        "https://github.com/libimobiledevice-win32/imobiledevice-net/releases/download/v1.3.17/libimobiledevice.1.2.1-r1122-win-x64.zip";

    private readonly ToolLocator _tools;
    private readonly HttpClient _http;

    public DependencyStatus Status { get; } = new();

    public event Action? StatusChanged;

    public DependencyService(ToolLocator tools, HttpClient http)
    {
        _tools = tools;
        _http = http;
    }

    // --------------------------------------------------------- pure evaluation

    /// <summary>
    /// Evaluates raw Windows environment signals into user-facing dependency states.
    /// Extracted as a pure function so every detection scenario can be unit-tested.
    /// </summary>
    public static AppleEnvironmentEvaluation EvaluateEnvironment(AppleEnvironmentSnapshot s)
    {
        DependencyState drivers;
        bool isRunning;
        bool isStopped = false;
        string driversDetail;

        if (s.ClassicServiceRunning || (s.ClassicServiceKeyExists && s.UsbmuxPortListening))
        {
            drivers = DependencyState.Ok;
            isRunning = true;
            driversDetail = "service_running";
        }
        else if (s.StoreProcessRunning || s.UsbmuxPortListening)
        {
            drivers = DependencyState.Ok;
            isRunning = true;
            driversDetail = "store_process_running";
        }
        else if (s.ClassicServiceKeyExists && s.ClassicServiceStopped)
        {
            drivers = DependencyState.Ok;
            isRunning = false;
            isStopped = true;
            driversDetail = "service_stopped";
        }
        else if (s.ClassicServiceKeyExists)
        {
            drivers = DependencyState.Ok;
            isRunning = false;
            driversDetail = "service_installed";
        }
        else if (s.StoreITunesInstalled || s.StoreAppleDevicesInstalled)
        {
            drivers = DependencyState.Ok;
            isRunning = false;
            driversDetail = "store_installed_inactive";
        }
        else if (s.ClassicAmdsExeExists)
        {
            // Leftover AMDS binaries without a registered service, running process,
            // Store package, or port 27015 cannot provide USB transport.
            drivers = DependencyState.Missing;
            isRunning = false;
            driversDetail = "files_present";
        }
        else
        {
            drivers = DependencyState.Missing;
            isRunning = false;
            driversDetail = "missing";
        }

        DependencyState itunes;
        string itunesDetail;
        string? installedVersion = null;
        bool isStoreITunes = false;

        if (s.ClassicITunesExeExists || s.ClassicITunesUninstallExists)
        {
            itunes = DependencyState.Ok;
            itunesDetail = "desktop";
            installedVersion = NormalizeVersion(s.ClassicITunesVersion);
        }
        else if (s.StoreITunesInstalled)
        {
            itunes = DependencyState.Ok;
            itunesDetail = "store";
            installedVersion = NormalizeVersion(s.StoreITunesVersion);
            isStoreITunes = true;
        }
        else if (s.StoreAppleDevicesInstalled)
        {
            itunes = DependencyState.Ok;
            itunesDetail = "apple_devices";
            installedVersion = NormalizeVersion(s.StoreAppleDevicesVersion);
        }
        else if (drivers == DependencyState.Ok && s.ClassicServiceKeyExists)
        {
            itunes = DependencyState.Ok;
            itunesDetail = "drivers_only";
        }
        else
        {
            itunes = DependencyState.Missing;
            itunesDetail = "missing";
        }

        var icloud = s.ClassicICloudInstalled || s.StoreICloudInstalled
            ? DependencyState.Ok
            : DependencyState.Missing;

        var legacyConflict = s.IsLegacyITunes && drivers != DependencyState.Ok;

        return new AppleEnvironmentEvaluation
        {
            AppleDrivers = drivers,
            ITunes = itunes,
            ICloud = icloud,
            IsAppleServiceRunning = isRunning,
            IsAppleServiceStopped = isStopped,
            AppleDriversDetail = driversDetail,
            ITunesDetail = itunesDetail,
            InstalledITunesVersion = installedVersion,
            InstalledAppleDevicesVersion = NormalizeVersion(s.StoreAppleDevicesVersion),
            IsStoreITunes = isStoreITunes,
            HasAppleDevicesApp = s.StoreAppleDevicesInstalled,
            HasLegacyConflict = legacyConflict,
        };
    }

    internal static (bool isRunning, bool isStopped) ParseScQueryState(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return (false, false);

        // Windows sc.exe prints an invariant numeric state regardless of OS language:
        //   STATE : 4  RUNNING
        //   STATE : 1  STOPPED
        var match = Regex.Match(output, @"\bSTATE\s*:\s*(\d+)\b", RegexOptions.IgnoreCase);
        if (!match.Success) return (false, false);

        return match.Groups[1].Value switch
        {
            "4" => (true, false),
            "1" => (false, true),
            _ => (false, false),
        };
    }

    internal static Dictionary<string, string?> ParseAppxPackages(string output)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(output)) return map;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var sep = line.IndexOf('|');
            if (sep < 0)
            {
                map[line] = null;
                continue;
            }

            var name = line[..sep].Trim();
            var version = line[(sep + 1)..].Trim();
            if (name.Length > 0)
                map[name] = version.Length > 0 ? version : null;
        }

        return map;
    }

    internal static bool IsMatchingITunesDisplayName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return false;
        var name = displayName.Trim();
        return Regex.IsMatch(
            name,
            @"^(?:Apple\s+)?iTunes(?:\s+(?:\d+(?:\.\d+)*|\((?:32|64)-bit\)|(?:32|64)-bit))?$",
            RegexOptions.IgnoreCase);
    }

    internal static bool IsLegacyITunesVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        if (Version.TryParse(version.Trim(), out var parsedVer))
            return parsedVer <= new Version(12, 6, 5, 3);
        return version.Contains("12.6", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsValidExecutableFile(string path, long minBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < minBytes) return false;
            using var fs = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[2];
            if (fs.Read(magic) != 2) return false;
            return magic[0] == (byte)'M' && magic[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    private static string? NormalizeVersion(string? version)
        => string.IsNullOrWhiteSpace(version) ? null : version.Trim();

    // ------------------------------------------------------------------ checks

    /// <summary>Runs all checks fresh (no stale negative caches) and updates <see cref="Status"/>.</summary>
    public async Task CheckAllAsync(CancellationToken ct = default)
    {
        Status.AppleDrivers = DependencyState.Checking;
        Status.ITunes = DependencyState.Checking;
        Status.CliTools = DependencyState.Checking;
        Status.ICloud = DependencyState.Checking;
        StatusChanged?.Invoke();

        var snapshot = await Task.Run(
            () => CollectAppleEnvironmentSnapshot(tryAutoStartService: true, skipStoreQueryIfClassicReady: false),
            ct);
        ApplyAppleEvaluation(snapshot);

        // If installed into a read-only folder (e.g. Program Files) with missing CLI tools,
        // pick up the toolset previously downloaded into %LOCALAPPDATA%\IPAStudio\tools.
        _tools.TryUseFallbackToolsRoot();

        // CLI tools check — only verify standard v2 SHA when v2 is actually active.
        var missingTools = _tools.ValidateToolsNonEmpty();
        var standardIpatoolOutdated = false;
        if (missingTools.Count == 0
            && !_tools.UseBetaAppleAuthentication
            && _tools.IpatoolVersion == 2)
        {
            standardIpatoolOutdated = !await IsStandardIpatoolCurrentAsync(ct);
        }

        if (missingTools.Count > 0)
        {
            Status.CliTools = DependencyState.Missing;
            Status.CliToolsDetail = string.Join(", ",
                missingTools.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        else if (standardIpatoolOutdated)
        {
            Status.CliTools = DependencyState.Missing;
            Status.CliToolsDetail = "ipatool.exe (v2 outdated)";
        }
        else
        {
            Status.CliTools = DependencyState.Ok;
            Status.CliToolsDetail = null;
        }

        AppLog.Info(
            $"EnvCheck: drivers={Status.AppleDrivers} ({Status.AppleDriversDetail}), " +
            $"itunes={Status.ITunes} ({Status.ITunesDetail}, v={Status.InstalledITunesVersion ?? "-"}), " +
            $"tools={Status.CliTools} ({Status.CliToolsDetail ?? "ok"}), " +
            $"toolsRoot={_tools.ToolsRoot}, " +
            $"icloud={Status.ICloud}, port27015={snapshot.UsbmuxPortListening}, legacyConflict={Status.HasLegacyConflict}");

        StatusChanged?.Invoke();
    }

    private async Task<AppleEnvironmentSnapshot> RefreshAppleEnvironmentAsync(
        bool tryAutoStartService,
        bool skipStoreQueryIfClassicReady,
        CancellationToken ct)
    {
        var snapshot = await Task.Run(
            () => CollectAppleEnvironmentSnapshot(tryAutoStartService, skipStoreQueryIfClassicReady),
            ct);
        ApplyAppleEvaluation(snapshot);
        StatusChanged?.Invoke();
        return snapshot;
    }

    private void ApplyAppleEvaluation(AppleEnvironmentSnapshot snapshot)
    {
        var eval = EvaluateEnvironment(snapshot);

        Status.AppleDrivers = eval.AppleDrivers;
        Status.ITunes = eval.ITunes;
        Status.ICloud = eval.ICloud;
        Status.IsAppleServiceRunning = eval.IsAppleServiceRunning;
        Status.IsAppleServiceStopped = eval.IsAppleServiceStopped;
        Status.AppleDriversDetail = eval.AppleDriversDetail;
        Status.ITunesDetail = eval.ITunesDetail;
        Status.InstalledITunesVersion = eval.InstalledITunesVersion;
        Status.InstalledAppleDevicesVersion = eval.InstalledAppleDevicesVersion;
        Status.IsStoreITunes = eval.IsStoreITunes;
        Status.HasAppleDevicesApp = eval.HasAppleDevicesApp;
        Status.HasLegacyConflict = eval.HasLegacyConflict;
        Status.AppleServiceName = snapshot.ClassicServiceName;

        // Expose an already-downloaded valid installer so the UI can launch it directly if needed.
        var defaultSetup = GetDefaultITunesSetupPath();
        if (string.IsNullOrEmpty(Status.DownloadedInstallerPath)
            && IsValidExecutableFile(defaultSetup, MinITunesInstallerBytes))
        {
            Status.DownloadedInstallerPath = defaultSetup;
        }
    }

    private async Task<bool> IsStandardIpatoolCurrentAsync(CancellationToken ct)
    {
        try
        {
            return await HasSha256Async(_tools.StandardIpatoolPath, StandardIpatoolSha256, ct);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> HasSha256Async(
        string path, string expectedHash, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var stream = File.OpenRead(path);
        var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static AppleEnvironmentSnapshot CollectAppleEnvironmentSnapshot(
        bool tryAutoStartService,
        bool skipStoreQueryIfClassicReady = false)
    {
        if (!OperatingSystem.IsWindows())
            return new AppleEnvironmentSnapshot();

        // 1. Classic Windows Service registration (registry first, then SCM fallback for restricted ACLs).
        string? serviceName = null;
        bool scQueriedRunning = false;
        bool scQueriedStopped = false;
        bool scQueriedState = false;

        foreach (var candidate in AppleServiceNames)
        {
            if (LocalMachineKeyExists($@"SYSTEM\CurrentControlSet\Services\{candidate}"))
            {
                serviceName = candidate;
                break;
            }
        }

        if (serviceName is null)
        {
            foreach (var candidate in AppleServiceNames)
            {
                var (exists, running, stopped) = QueryServiceState(candidate);
                if (exists)
                {
                    serviceName = candidate;
                    scQueriedState = true;
                    scQueriedRunning = running;
                    scQueriedStopped = stopped;
                    break;
                }
            }
        }

        var classicServiceKeyExists = serviceName is not null;
        var classicAmdsRegistryExists =
            LocalMachineKeyExists(@"SOFTWARE\Apple Inc.\Apple Mobile Device Support");

        // 2. On-disk Apple Mobile Device Support executables (respects custom OS drive letters)
        var classicAmdsExeExists = GetCandidateAmdsExePaths().Any(File.Exists);

        // 3. Running processes & live usbmuxd TCP listener (127.0.0.1:27015)
        var classicProcRunning = IsProcessRunning("AppleMobileDeviceService");
        var storeProcRunning = IsProcessRunning("AppleMobileDeviceProcess");
        var usbmuxListening = IsUsbmuxPortListening();

        var classicServiceRunning = classicProcRunning || scQueriedRunning;
        var classicServiceStopped = scQueriedStopped && !classicServiceRunning && !usbmuxListening;

        if (classicServiceKeyExists && !classicServiceRunning && !usbmuxListening && serviceName is not null)
        {
            if (!scQueriedState)
            {
                var (_, running, stopped) = QueryServiceState(serviceName);
                classicServiceRunning = running;
                classicServiceStopped = stopped;
            }

            // Best-effort non-elevated start (succeeds immediately if running elevated or user has permission).
            if (classicServiceStopped && tryAutoStartService)
            {
                if (TryRunScStart(serviceName, elevated: false, out _)
                    && WaitForServiceOrPort(serviceName, TimeSpan.FromSeconds(4)))
                {
                    classicServiceRunning = true;
                    classicServiceStopped = false;
                    usbmuxListening = IsUsbmuxPortListening();
                }
            }
        }

        // 4. Classic desktop iTunes (files + uninstall entry)
        var (itunesVersion, itunesUninstallCmd, isLegacy, hasUninstallEntry) = GetInstalledITunesInfoInternal();
        var classicITunesExeExists = GetCandidateITunesExePaths().Any(File.Exists);

        // 5. Classic iCloud for Windows
        var classicICloudInstalled =
            LocalMachineKeyExists(@"SOFTWARE\Apple Inc.\iCloud")
            || UninstallHiveContains("iCloud");

        // 6. Microsoft Store (AppX/MSIX) detection:
        //    Fast disk checks first (<1ms), then registry, and finally ONE batched Get-AppxPackage call
        //    if any of the three packages wasn't confirmed yet. No stale negative caching!
        var storeITunes = HasStorePackageFolder("AppleInc.iTunes_") || HasWindowsAppsITunesAlias();
        var storeAppleDevices = HasStorePackageFolder("AppleInc.AppleDevices_");
        var storeICloud = HasStorePackageFolder("AppleInc.iCloud_");

        string? storeITunesVersion = null;
        string? storeAppleDevicesVersion = null;

        if (!storeITunes || !storeAppleDevices || !storeICloud)
        {
            if (!storeITunes) storeITunes = HasAppModelKey("AppleInc.iTunes");
            if (!storeAppleDevices) storeAppleDevices = HasAppModelKey("AppleInc.AppleDevices");
            if (!storeICloud) storeICloud = HasAppModelKey("AppleInc.iCloud");
        }

        var classicReady = classicServiceKeyExists && (classicITunesExeExists || hasUninstallEntry);
        var needAppxQuery = (!storeITunes || !storeAppleDevices || !storeICloud)
            && !(skipStoreQueryIfClassicReady && classicReady);

        // Run a single batched PowerShell query to get accurate Store presence & versions.
        // Skip when all three are already confirmed or during polling when classic iTunes/service is ready.
        if (needAppxQuery)
        {
            var packages = QueryAppleAppxPackages();
            foreach (var (name, version) in packages)
            {
                if (string.Equals(name, "AppleInc.iTunes", StringComparison.OrdinalIgnoreCase))
                {
                    storeITunes = true;
                    storeITunesVersion = version;
                }
                else if (string.Equals(name, "AppleInc.AppleDevices", StringComparison.OrdinalIgnoreCase))
                {
                    storeAppleDevices = true;
                    storeAppleDevicesVersion = version;
                }
                else if (string.Equals(name, "AppleInc.iCloud", StringComparison.OrdinalIgnoreCase))
                {
                    storeICloud = true;
                }
            }
        }

        return new AppleEnvironmentSnapshot
        {
            ClassicServiceName = serviceName,
            ClassicServiceKeyExists = classicServiceKeyExists,
            ClassicServiceRunning = classicServiceRunning,
            ClassicServiceStopped = classicServiceStopped,
            ClassicAmdsRegistryExists = classicAmdsRegistryExists,
            ClassicAmdsExeExists = classicAmdsExeExists,
            ClassicITunesExeExists = classicITunesExeExists,
            ClassicITunesUninstallExists = hasUninstallEntry,
            ClassicITunesVersion = itunesVersion,
            ClassicITunesUninstallCmd = itunesUninstallCmd,
            IsLegacyITunes = isLegacy,
            StoreITunesInstalled = storeITunes,
            StoreITunesVersion = storeITunesVersion,
            StoreAppleDevicesInstalled = storeAppleDevices,
            StoreAppleDevicesVersion = storeAppleDevicesVersion,
            StoreProcessRunning = storeProcRunning,
            UsbmuxPortListening = usbmuxListening,
            ClassicICloudInstalled = classicICloudInstalled,
            StoreICloudInstalled = storeICloud,
        };
    }

    private static bool LocalMachineKeyExists(string subKeyPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(subKeyPath);
                if (key is not null) return true;
            }
            catch { /* ignore unreadable keys */ }
        }
        return false;
    }

    private static bool UninstallHiveContains(string nameFragment)
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var root = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (root is null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    using var subKey = root.OpenSubKey(sub);
                    var name = subKey?.GetValue("DisplayName") as string ?? "";
                    if (name.Contains(nameFragment, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { /* ignore */ }
        }
        return false;
    }

    private static IEnumerable<string> GetCandidateAmdsExePaths()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
        }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            yield return Path.Combine(root, "Apple", "Mobile Device Support", "AppleMobileDeviceService.exe");
            yield return Path.Combine(root, "Apple", "Mobile Device Support", "AppleMobileDeviceProcess.exe");
        }
    }

    private static IEnumerable<string> GetCandidateITunesExePaths()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
            yield return Path.Combine(root, "iTunes", "iTunes.exe");
    }

    private static bool HasWindowsAppsITunesAlias()
    {
        try
        {
            var alias = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "iTunes.exe");
            return File.Exists(alias);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasStorePackageFolder(string prefix)
    {
        try
        {
            var packages = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (!Directory.Exists(packages)) return false;
            return Directory.EnumerateDirectories(packages, prefix + "*").Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool MatchesPackageKey(string keyName, string packageNamePrefix)
        => string.Equals(keyName, packageNamePrefix, StringComparison.OrdinalIgnoreCase)
           || keyName.StartsWith(packageNamePrefix + "_", StringComparison.OrdinalIgnoreCase)
           || keyName.StartsWith(packageNamePrefix + ".", StringComparison.OrdinalIgnoreCase);

    private static bool HasAppModelKey(string packageNamePrefix)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (root is not null)
            {
                foreach (var sub in root.GetSubKeyNames())
                {
                    if (MatchesPackageKey(sub, packageNamePrefix))
                        return true;
                }
            }
        }
        catch { /* ignore unreadable hives */ }

        try
        {
            using var pkgRoot = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModel\StateRepository\Cache\Package\Index\PackageFullName");
            if (pkgRoot is not null)
            {
                foreach (var sub in pkgRoot.GetSubKeyNames())
                {
                    if (MatchesPackageKey(sub, packageNamePrefix))
                        return true;
                }
            }
        }
        catch { /* ignore */ }

        return false;
    }

    private static Dictionary<string, string?> QueryAppleAppxPackages()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("powershell.exe")
            {
                Arguments =
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                    "\"Get-AppxPackage -Name 'AppleInc.*' -ErrorAction SilentlyContinue | ForEach-Object { $_.Name + '|' + $_.Version }\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null) return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            var output = proc.StandardOutput.ReadToEnd();
            if (proc.WaitForExit(6000))
                return ParseAppxPackages(output);

            try { proc.Kill(true); } catch { /* ignore */ }
        }
        catch { /* PowerShell unavailable */ }

        return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            var procs = Process.GetProcessesByName(processName);
            var running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUsbmuxPortListening()
    {
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync("127.0.0.1", UsbmuxPort);
            return task.Wait(250) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static (bool exists, bool isRunning, bool isStopped) QueryServiceState(string serviceName)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("sc.exe", $"query \"{serviceName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null) return (false, false, false);

            var output = proc.StandardOutput.ReadToEnd();
            if (proc.WaitForExit(3000))
            {
                // Exit code 1060 = ERROR_SERVICE_DOES_NOT_EXIST.
                if (proc.ExitCode == 1060) return (false, false, false);
                var (running, stopped) = ParseScQueryState(output);
                return (proc.ExitCode == 0 || running || stopped, running, stopped);
            }

            try { proc.Kill(true); } catch { /* ignore */ }
        }
        catch { /* ignore */ }

        return (false, false, false);
    }

    private static bool IsServiceDisabled(string serviceName)
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
                if (key?.GetValue("Start") is int startType)
                    return startType == 4; // SERVICE_DISABLED
            }
            catch { /* ignore */ }
        }
        return false;
    }

    private static bool TryRunScStart(string serviceName, bool elevated, out bool uacCancelled)
    {
        uacCancelled = false;
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"start \"{serviceName}\"")
            {
                UseShellExecute = elevated,
                CreateNoWindow = !elevated,
                Verb = elevated ? "runas" : "",
                WindowStyle = elevated ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(true); } catch { /* ignore */ }
                return false;
            }
            // Exit code 0 = started, 1056 = already running.
            return proc.ExitCode is 0 or 1056;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            uacCancelled = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitForServiceOrPort(string serviceName, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (IsUsbmuxPortListening() || IsProcessRunning("AppleMobileDeviceService"))
                return true;
            var (_, running, _) = QueryServiceState(serviceName);
            if (running) return true;
            Thread.Sleep(400);
        }
        return false;
    }

    /// <summary>
    /// Checks for installed iTunes entries in the registry, reads the version string,
    /// and checks if it is a legacy version (e.g. 12.6.5.3) that conflicts with modern drivers.
    /// </summary>
    public static (string? version, string? uninstallCmd, bool isLegacy) GetInstalledITunesInfo()
    {
        var (version, uninstallCmd, isLegacy, _) = GetInstalledITunesInfoInternal();
        return (version, uninstallCmd, isLegacy);
    }

    private static (string? version, string? uninstallCmd, bool isLegacy, bool found) GetInstalledITunesInfoInternal()
    {
        if (!OperatingSystem.IsWindows()) return (null, null, false, false);

        static (string?, string?, bool, bool) ScanHive(RegistryHive hive, RegistryView view)
        {
            if (!OperatingSystem.IsWindows()) return (null, null, false, false);
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var rootKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (rootKey is null) return (null, null, false, false);
                foreach (var sub in rootKey.GetSubKeyNames())
                {
                    using var subKey = rootKey.OpenSubKey(sub);
                    var name = subKey?.GetValue("DisplayName") as string;
                    if (!IsMatchingITunesDisplayName(name)) continue;

                    var version = subKey?.GetValue("DisplayVersion") as string ?? "";
                    var uninstall = subKey?.GetValue("UninstallString") as string ?? "";
                    var isLegacy = IsLegacyITunesVersion(version);
                    return (version, uninstall, isLegacy, true);
                }
            }
            catch { /* ignore unreadable hives */ }

            return (null, null, false, false);
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            var res = ScanHive(RegistryHive.LocalMachine, view);
            if (res.Item4) return res;
        }

        return ScanHive(RegistryHive.CurrentUser, RegistryView.Default);
    }

    private static string GetDefaultITunesSetupPath()
    {
        var downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Path.Combine(downloadsDir, "iTunes64Setup.exe");
    }

    // --------------------------------------------------------- service control

    /// <summary>
    /// Starts an installed but stopped Apple Mobile Device Service (enables it first if disabled).
    /// Tries without elevation first, then prompts UAC if needed.
    /// </summary>
    public async Task<bool> StartAppleMobileDeviceServiceAsync(
        IProgress<(double fraction, string stage)>? progress = null,
        CancellationToken ct = default)
    {
        Status.LastError = null;
        var serviceName = Status.AppleServiceName;
        if (string.IsNullOrEmpty(serviceName))
        {
            foreach (var candidate in AppleServiceNames)
            {
                if (LocalMachineKeyExists($@"SYSTEM\CurrentControlSet\Services\{candidate}"))
                {
                    serviceName = candidate;
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(serviceName))
            return false;

        progress?.Report((-1, "start_service"));
        try
        {
            var disabled = await Task.Run(() => IsServiceDisabled(serviceName), ct);
            if (disabled)
            {
                var configResult = await RunElevatedDetailedAsync(
                    "sc.exe", $"config \"{serviceName}\" start= auto", ct);
                if (configResult.UacCancelled)
                {
                    Status.LastError = "uac_cancelled";
                    StatusChanged?.Invoke();
                    return false;
                }
            }

            // Try non-elevated first; fall back to elevated if access denied.
            var started = await Task.Run(() => TryRunScStart(serviceName, elevated: false, out _), ct);
            if (!started)
            {
                var elevatedResult = await RunElevatedDetailedAsync(
                    "sc.exe", $"start \"{serviceName}\"", ct);
                if (elevatedResult.UacCancelled)
                {
                    Status.LastError = "uac_cancelled";
                    StatusChanged?.Invoke();
                    return false;
                }
                started = elevatedResult.ExitCode is 0 or 1056;
            }

            if (started)
                await Task.Run(() => WaitForServiceOrPort(serviceName, TimeSpan.FromSeconds(8)), ct);

            await CheckAllAsync(ct);
            return Status.IsAppleServiceRunning;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Status.LastError = ex.Message;
            AppLog.Warn($"StartAppleMobileDeviceServiceAsync failed: {ex.Message}");
            StatusChanged?.Invoke();
            return false;
        }
    }

    /// <summary>
    /// Uninstalls an older conflicting iTunes version using its registered MsiExec command.
    /// </summary>
    public async Task<bool> UninstallLegacyITunesAsync(CancellationToken ct = default)
        => await UninstallLegacyITunesCoreAsync(refreshStatus: true, ct);

    private async Task<bool> UninstallLegacyITunesCoreAsync(bool refreshStatus, CancellationToken ct)
    {
        Status.LastError = null;
        var (_, uninstallCmd, _) = GetInstalledITunesInfo();
        if (string.IsNullOrEmpty(uninstallCmd)) return false;

        try
        {
            // Close any running iTunes processes first.
            foreach (var procName in new[] { "iTunes", "iTunesHelper", "AppleMobileDeviceService", "AppleMobileDeviceProcess" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        using (p) { p.Kill(true); }
                    }
                }
                catch { /* best effort */ }
            }

            var (exe, args) = ParseUninstallCommand(uninstallCmd);
            var res = await RunElevatedDetailedAsync(exe, args, ct);
            if (res.UacCancelled)
            {
                Status.LastError = "uac_cancelled";
                StatusChanged?.Invoke();
                return false;
            }

            await Task.Delay(1500, ct);
            if (refreshStatus)
                await CheckAllAsync(ct);
            return res.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Status.LastError = ex.Message;
            AppLog.Warn($"UninstallLegacyITunesAsync failed: {ex.Message}");
            return false;
        }
    }

    internal static (string exe, string args) ParseUninstallCommand(string uninstallCmd)
    {
        var trimmed = uninstallCmd.Trim();
        var guidMatch = Regex.Match(trimmed, @"\{[A-Fa-f0-9\-]+\}");
        if (trimmed.StartsWith("msiexec", StringComparison.OrdinalIgnoreCase))
        {
            if (guidMatch.Success)
                return ("msiexec.exe", $"/x {guidMatch.Value} /passive /norestart");

            var spaceIdx = trimmed.IndexOf(' ');
            var rest = spaceIdx > 0 ? trimmed[spaceIdx..].Trim() : "";
            return ("msiexec.exe", (rest + " /passive /norestart").Trim());
        }

        if (trimmed.StartsWith('"'))
        {
            var closeQuote = trimmed.IndexOf('"', 1);
            if (closeQuote > 1)
            {
                var exePath = trimmed[1..closeQuote];
                var rest = trimmed[(closeQuote + 1)..].Trim();
                return (exePath, rest);
            }
        }

        var exeEnd = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeEnd >= 0)
        {
            var splitAt = exeEnd + 4;
            if (splitAt == trimmed.Length || char.IsWhiteSpace(trimmed[splitAt]))
                return (trimmed[..splitAt], trimmed[splitAt..].Trim());
        }

        if (guidMatch.Success)
            return ("msiexec.exe", $"/x {guidMatch.Value} /passive /norestart");

        return (trimmed, "");
    }

    // ---------------------------------------------------------------- installs

    /// <summary>
    /// Installs classic desktop iTunes (including Apple Mobile Device Support):
    /// tries winget (--source winget) first, then falls back to downloading the official
    /// installer from apple.com (reusing an existing valid download if present).
    /// Launches the interactive wizard only if silent install actually failed (never after UAC cancel).
    /// </summary>
    public async Task<bool> InstallITunesAsync(
        IProgress<(double fraction, string stage)>? progress = null,
        CancellationToken ct = default)
    {
        Status.LastError = null;

        // If classic drivers are already installed and only stopped, just start the service!
        if (Status.AppleDrivers == DependencyState.Ok && Status.IsAppleServiceStopped)
        {
            return await StartAppleMobileDeviceServiceAsync(progress, ct);
        }

        Status.ITunes = DependencyState.Installing;
        Status.AppleDrivers = DependencyState.Installing;
        StatusChanged?.Invoke();

        try
        {
            // If a legacy version exists and conflicts, remove it cleanly first.
            var (_, uninstallCmd, isLegacy) = GetInstalledITunesInfo();
            if (isLegacy && !string.IsNullOrEmpty(uninstallCmd))
            {
                progress?.Report((-1, "uninstall_old"));
                var uninstalled = await UninstallLegacyITunesCoreAsync(refreshStatus: false, ct);
                if (!uninstalled && Status.LastError == "uac_cancelled")
                {
                    Status.ITunes = DependencyState.Failed;
                    Status.AppleDrivers = DependencyState.Failed;
                    StatusChanged?.Invoke();
                    return false;
                }
            }

            // --- 1) winget (present on modern Windows 10/11) ----------------
            progress?.Report((-1, "winget"));
            var wingetResult = await TryWingetInstallAsync(ct);
            if (wingetResult is WingetOutcome.Succeeded or WingetOutcome.AlreadyInstalled)
            {
                if (await PollUntilDriversReadyAsync(TimeSpan.FromSeconds(16), skipStoreQueryIfClassicReady: true, ct))
                    return true;
            }

            // --- 2) Direct download from apple.com --------------------------
            var setupPath = GetDefaultITunesSetupPath();
            var downloadsDir = Path.GetDirectoryName(setupPath)!;
            if (!Directory.Exists(downloadsDir)) Directory.CreateDirectory(downloadsDir);

            if (!IsValidExecutableFile(setupPath, MinITunesInstallerBytes))
            {
                await DownloadWithProgressAsync(ITunesDownloadUrl, setupPath,
                    f => progress?.Report((f, "download")), ct);

                if (!IsValidExecutableFile(setupPath, MinITunesInstallerBytes))
                {
                    try { File.Delete(setupPath); } catch { /* ignore */ }
                    throw new InvalidDataException("Downloaded iTunes installer is incomplete or invalid.");
                }
            }

            Status.DownloadedInstallerPath = setupPath;
            StatusChanged?.Invoke();

            // Strip Mark-of-the-Web (Zone.Identifier) so SmartScreen doesn't silently block execution.
            try { File.Delete(setupPath + ":Zone.Identifier"); } catch { /* best effort */ }

            // --- 3) Extract MSI packages & install AppleMobileDeviceSupport64.msi directly ---
            // Apple's iTunes64Setup.exe is a self-extracting bootstrapper that often ignores or fails
            // /quiet /norestart on Windows 10/11. Extracting and running msiexec directly is far more reliable.
            progress?.Report((-1, "install"));
            var extractDir = Path.Combine(Path.GetTempPath(), "IPAStudio_iTunesExtract_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Directory.CreateDirectory(extractDir);
                var extractRes = await RunElevatedDetailedAsync(setupPath, $"/extract \"{extractDir}\"", ct);
                if (extractRes.UacCancelled)
                {
                    Status.LastError = "uac_cancelled";
                    Status.ITunes = DependencyState.Failed;
                    Status.AppleDrivers = DependencyState.Failed;
                    StatusChanged?.Invoke();
                    return false;
                }

                var amdsMsi = Directory.Exists(extractDir)
                    ? Directory.EnumerateFiles(extractDir, "AppleMobileDeviceSupport*.msi", SearchOption.TopDirectoryOnly).FirstOrDefault()
                    : null;
                var itunesMsi = Directory.Exists(extractDir)
                    ? Directory.EnumerateFiles(extractDir, "iTunes*.msi", SearchOption.TopDirectoryOnly).FirstOrDefault()
                    : null;

                if (amdsMsi is not null)
                {
                    AppLog.Info($"Installing extracted Apple Mobile Device Support MSI: {Path.GetFileName(amdsMsi)}");
                    var amdsRes = await RunElevatedDetailedAsync("msiexec.exe", $"/i \"{amdsMsi}\" /qn /norestart", ct);
                    if (amdsRes.ExitCode is not (0 or MsiRebootRequiredExitCode or MsiUserCancelledExitCode))
                    {
                        AppLog.Warn($"AMDS silent MSI exited {amdsRes.ExitCode}; retrying /passive.");
                        amdsRes = await RunElevatedDetailedAsync("msiexec.exe", $"/i \"{amdsMsi}\" /passive /norestart", ct);
                    }
                    if (amdsRes.UacCancelled)
                    {
                        Status.LastError = "uac_cancelled";
                        Status.ITunes = DependencyState.Failed;
                        Status.AppleDrivers = DependencyState.Failed;
                        StatusChanged?.Invoke();
                        return false;
                    }
                    if (amdsRes.ExitCode == MsiUserCancelledExitCode)
                    {
                        Status.LastError = "user_cancelled";
                        Status.ITunes = DependencyState.Failed;
                        Status.AppleDrivers = DependencyState.Failed;
                        StatusChanged?.Invoke();
                        return false;
                    }

                    // Also install iTunes MSI when extracted, without blocking if AMDS already succeeded.
                    if (itunesMsi is not null)
                    {
                        AppLog.Info($"Installing extracted iTunes MSI: {Path.GetFileName(itunesMsi)}");
                        await RunElevatedDetailedAsync("msiexec.exe", $"/i \"{itunesMsi}\" /qn /norestart", ct);
                    }

                    if (await PollUntilDriversReadyAsync(TimeSpan.FromSeconds(18), skipStoreQueryIfClassicReady: true, ct))
                        return true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn($"iTunes MSI extract/install path failed ({ex.Message}); falling back to direct setup.");
            }
            finally
            {
                try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { /* best effort */ }
            }

            // --- 4) Direct /quiet setup fallback -----------------------------
            var silent = await RunElevatedDetailedAsync(setupPath, "/quiet /norestart", ct);
            if (silent.UacCancelled)
            {
                Status.LastError = "uac_cancelled";
                Status.ITunes = DependencyState.Failed;
                Status.AppleDrivers = DependencyState.Failed;
                StatusChanged?.Invoke();
                return false;
            }

            if (silent.ExitCode == MsiUserCancelledExitCode)
            {
                Status.LastError = "user_cancelled";
                Status.ITunes = DependencyState.Failed;
                Status.AppleDrivers = DependencyState.Failed;
                StatusChanged?.Invoke();
                return false;
            }

            if (await PollUntilDriversReadyAsync(
                TimeSpan.FromSeconds(silent.ExitCode is 0 or MsiRebootRequiredExitCode ? 18 : 10),
                skipStoreQueryIfClassicReady: true,
                ct))
            {
                return true;
            }

            if (silent.ExitCode == MsiRebootRequiredExitCode)
            {
                Status.LastError = "reboot_required";
                Status.ITunes = DependencyState.Failed;
                Status.AppleDrivers = DependencyState.Failed;
                StatusChanged?.Invoke();
                return false;
            }

            // --- 5) Interactive wizard fallback (only if silent did not finish setup) ---
            progress?.Report((-1, "interactive"));
            var interactive = await RunElevatedDetailedAsync(setupPath, "", ct);
            if (interactive.UacCancelled)
            {
                Status.LastError = "uac_cancelled";
                Status.ITunes = DependencyState.Failed;
                Status.AppleDrivers = DependencyState.Failed;
                StatusChanged?.Invoke();
                return false;
            }

            if (interactive.ExitCode == MsiUserCancelledExitCode)
            {
                Status.LastError = "user_cancelled";
                Status.ITunes = DependencyState.Failed;
                Status.AppleDrivers = DependencyState.Failed;
                StatusChanged?.Invoke();
                return false;
            }

            await PollUntilDriversReadyAsync(TimeSpan.FromSeconds(10), skipStoreQueryIfClassicReady: true, ct);
            if (Status.AppleDrivers != DependencyState.Ok && interactive.ExitCode == MsiRebootRequiredExitCode)
                Status.LastError = "reboot_required";
            else if (Status.AppleDrivers != DependencyState.Ok && interactive.ExitCode is int code && code != 0)
                Status.LastError = $"exit_code:{code}";

            return Status.AppleDrivers == DependencyState.Ok;
        }
        catch (OperationCanceledException)
        {
            Status.ITunes = DependencyState.Missing;
            Status.AppleDrivers = DependencyState.Missing;
            StatusChanged?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            Status.LastError = ex.Message;
            AppLog.Error("InstallITunesAsync failed.", ex);
            Status.ITunes = DependencyState.Failed;
            Status.AppleDrivers = DependencyState.Failed;
            StatusChanged?.Invoke();
            return false;
        }
    }

    private async Task<bool> PollUntilDriversReadyAsync(
        TimeSpan timeout,
        bool skipStoreQueryIfClassicReady,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            await RefreshAppleEnvironmentAsync(
                tryAutoStartService: true,
                skipStoreQueryIfClassicReady: skipStoreQueryIfClassicReady,
                ct);

            if (Status.AppleDrivers == DependencyState.Ok && Status.ITunes == DependencyState.Ok)
            {
                if (Status.IsAppleServiceStopped && !string.IsNullOrEmpty(Status.AppleServiceName))
                {
                    await Task.Run(() => TryRunScStart(Status.AppleServiceName, elevated: false, out _), ct);
                    await RefreshAppleEnvironmentAsync(
                        tryAutoStartService: false,
                        skipStoreQueryIfClassicReady: true,
                        ct);
                }
                return true;
            }

            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(2000, ct);
        }
    }

    /// <summary>
    /// Downloads the classic iCloud for Windows installer from Apple's CDN and runs
    /// it interactively. Reports download progress via <paramref name="progress"/>.
    /// </summary>
    public async Task<bool> InstallICloudAsync(
        IProgress<(double fraction, string stage)>? progress = null,
        CancellationToken ct = default)
    {
        Status.LastError = null;
        Status.ICloud = DependencyState.Installing;
        StatusChanged?.Invoke();

        try
        {
            var setupPath = Path.Combine(Path.GetTempPath(), "iCloudSetup.exe");
            if (!IsValidExecutableFile(setupPath, MinICloudInstallerBytes))
            {
                await DownloadWithProgressAsync(ICloudDownloadUrl, setupPath,
                    f => progress?.Report((f, "download")), ct);

                if (!IsValidExecutableFile(setupPath, MinICloudInstallerBytes))
                {
                    try { File.Delete(setupPath); } catch { /* ignore */ }
                    throw new InvalidDataException("Downloaded iCloud installer is incomplete or invalid.");
                }
            }

            progress?.Report((-1, "install"));
            var res = await RunElevatedDetailedAsync(setupPath, "", ct);
            if (res.UacCancelled)
            {
                Status.LastError = "uac_cancelled";
                Status.ICloud = DependencyState.Failed;
                StatusChanged?.Invoke();
                return false;
            }

            await CheckAllAsync(ct);
            return Status.ICloud == DependencyState.Ok;
        }
        catch (OperationCanceledException)
        {
            Status.ICloud = DependencyState.Missing;
            StatusChanged?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            Status.LastError = ex.Message;
            AppLog.Error("InstallICloudAsync failed.", ex);
            Status.ICloud = DependencyState.Failed;
            StatusChanged?.Invoke();
            return false;
        }
    }

    private enum WingetOutcome
    {
        Unavailable,
        Failed,
        AlreadyInstalled,
        Succeeded,
    }

    private static async Task<WingetOutcome> TryWingetInstallAsync(CancellationToken ct)
    {
        try
        {
            using (var probe = Process.Start(new ProcessStartInfo("winget", "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }))
            {
                if (probe is null) return WingetOutcome.Unavailable;
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await probe.WaitForExitAsync(probeCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    try { probe.Kill(true); } catch { /* ignore */ }
                    return WingetOutcome.Unavailable;
                }
                if (probe.ExitCode != 0) return WingetOutcome.Unavailable;
            }

            using var install = Process.Start(new ProcessStartInfo(
                "winget",
                "install --id Apple.iTunes --exact --source winget --silent " +
                "--disable-interactivity --accept-package-agreements --accept-source-agreements")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (install is null) return WingetOutcome.Failed;

            using var installCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            installCts.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                await install.WaitForExitAsync(installCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { install.Kill(true); } catch { /* ignore */ }
                return WingetOutcome.Failed;
            }

            AppLog.Info($"winget install Apple.iTunes exited with code {install.ExitCode} (0x{install.ExitCode:X8}).");

            if (install.ExitCode == 0) return WingetOutcome.Succeeded;
            if (install.ExitCode is WingetAlreadyInstalledExitCode or WingetPackageAlreadyInstalledExitCode)
                return WingetOutcome.AlreadyInstalled;
            return WingetOutcome.Failed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return WingetOutcome.Unavailable;
        }
    }

    private readonly record struct ElevatedResult(bool Started, int? ExitCode, bool UacCancelled);

    private static async Task<ElevatedResult> RunElevatedDetailedAsync(
        string path, string arguments, CancellationToken ct)
    {
        try
        {
            // UAC prompt: elevation requires ShellExecute, so no output redirection.
            using var proc = Process.Start(new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            if (proc is null) return new ElevatedResult(false, null, false);
            await proc.WaitForExitAsync(ct);
            return new ElevatedResult(true, proc.ExitCode, false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ElevatedResult(false, null, true);
        }
    }

    /// <summary>
    /// Downloads/copies any missing CLI tools required for the active backend
    /// (ipatool-cpp / ipatool v2 / ipatool v3 + anisette, and libimobiledevice)
    /// into the writable tools folder.
    /// </summary>
    public async Task<bool> InstallCliToolsAsync(
        IProgress<(double fraction, string stage)>? progress = null,
        CancellationToken ct = default)
    {
        Status.LastError = null;
        Status.CliTools = DependencyState.Installing;
        StatusChanged?.Invoke();

        try
        {
            var root = GetWritableToolsRoot();
            var bundledRoot = Path.Combine(AppContext.BaseDirectory, "tools");

            // 1. Standard ipatool v2 — only required when v2 is active (do not break SAP beta/v3 setups!).
            var needV2 = !_tools.UseBetaAppleAuthentication && _tools.IpatoolVersion == 2;
            var standardPath = Path.Combine(root, @"windows_amd64_v2\ipatool.exe");
            if (needV2 && !await HasSha256Async(standardPath, StandardIpatoolSha256, ct))
            {
                var bundledPath = Path.Combine(bundledRoot, @"windows_amd64_v2\ipatool.exe");
                if (!await HasSha256Async(bundledPath, StandardIpatoolSha256, ct))
                    throw new InvalidDataException(
                        $"Bundled ipatool {StandardIpatoolBuild} is missing or failed integrity verification.");

                if (!string.Equals(standardPath, bundledPath, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(standardPath)!);
                    File.Copy(bundledPath, standardPath, overwrite: true);
                }
            }

            // 2. Legacy v3 + anisette — only fetch when explicitly selected.
            if (!_tools.UseBetaAppleAuthentication && _tools.IpatoolVersion == 3)
            {
                var direct = new (string url, string relative)[]
                {
                    ($"{RepoRaw}/windows_amd64_v3/ipatool.exe", @"windows_amd64_v3\ipatool.exe"),
                    ($"{RepoRaw}/windows_amd64_v3/anisette.exe", @"windows_amd64_v3\anisette.exe"),
                };

                for (var i = 0; i < direct.Length; i++)
                {
                    var (url, relative) = direct[i];
                    var dest = Path.Combine(root, relative);
                    if (File.Exists(dest)) continue;

                    var bundled = Path.Combine(bundledRoot, relative);
                    if (File.Exists(bundled) && !string.Equals(dest, bundled, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        File.Copy(bundled, dest, overwrite: true);
                        continue;
                    }

                    var step = i;
                    await DownloadWithProgressAsync(url, dest,
                        f => progress?.Report(((step + f) / 4.0, "tools")), ct);
                }
            }

            // 3. ipatool-cpp (default SAP & kbsync engine) — matches build/Fetch-Tools.ps1.
            var betaPath = Path.Combine(root, @"windows_amd64_sap_beta\ipatool.exe");
            if (_tools.UseBetaAppleAuthentication && !IsNonEmptyFile(betaPath))
            {
                var bundledBeta = Path.Combine(bundledRoot, @"windows_amd64_sap_beta\ipatool.exe");
                if (IsNonEmptyFile(bundledBeta) && !string.Equals(betaPath, bundledBeta, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(betaPath)!);
                    File.Copy(bundledBeta, betaPath, overwrite: true);
                }
                else
                {
                    var betaZip = Path.Combine(Path.GetTempPath(), $"ipatool-cpp-{IpatoolCppVersion}.zip");
                    var tmpExe = betaPath + ".tmp";
                    try
                    {
                        await DownloadWithProgressAsync(IpatoolCppZipUrl, betaZip,
                            f => progress?.Report((f * 0.5, "tools")), ct);

                        await using (var stream = File.OpenRead(betaZip))
                        {
                            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
                                .ToLowerInvariant();
                            if (!string.Equals(actualHash, IpatoolCppZipSha256, StringComparison.Ordinal))
                                throw new InvalidDataException(
                                    $"ipatool-cpp archive checksum mismatch: expected {IpatoolCppZipSha256}, got {actualHash}");
                        }

                        var betaDir = Path.GetDirectoryName(betaPath)!;
                        Directory.CreateDirectory(betaDir);
                        using (var archive = ZipFile.OpenRead(betaZip))
                        {
                            var executable = archive.Entries.FirstOrDefault(entry =>
                                string.Equals(entry.Name, IpatoolCppExeEntryName, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(entry.Name, "ipatool.exe", StringComparison.OrdinalIgnoreCase));
                            if (executable is null)
                                throw new InvalidDataException($"{IpatoolCppExeEntryName} is missing from the ipatool-cpp archive.");
                            executable.ExtractToFile(tmpExe, overwrite: true);
                        }

                        await using (var exeStream = File.OpenRead(tmpExe))
                        {
                            var exeHash = Convert.ToHexString(await SHA256.HashDataAsync(exeStream, ct))
                                .ToLowerInvariant();
                            if (!string.Equals(exeHash, IpatoolCppExeSha256, StringComparison.Ordinal))
                                throw new InvalidDataException(
                                    $"ipatool-cpp binary checksum mismatch: expected {IpatoolCppExeSha256}, got {exeHash}");
                        }

                        File.Move(tmpExe, betaPath, overwrite: true);
                    }
                    finally
                    {
                        try { if (File.Exists(tmpExe)) File.Delete(tmpExe); } catch { /* best effort */ }
                        try { if (File.Exists(betaZip)) File.Delete(betaZip); } catch { /* best effort */ }
                    }
                }
            }

            // 4. libimobiledevice suite — check ALL required executables.
            var imobileDir = Path.Combine(root, "imobiledevice");
            var bundledImobileDir = Path.Combine(bundledRoot, "imobiledevice");
            if (ImobiledeviceExecutables.Any(exe => !IsNonEmptyFile(Path.Combine(imobileDir, exe))))
            {
                if (Directory.Exists(bundledImobileDir)
                    && !string.Equals(imobileDir, bundledImobileDir, StringComparison.OrdinalIgnoreCase)
                    && ImobiledeviceExecutables.All(exe => IsNonEmptyFile(Path.Combine(bundledImobileDir, exe))))
                {
                    Directory.CreateDirectory(imobileDir);
                    foreach (var file in Directory.EnumerateFiles(bundledImobileDir))
                    {
                        var name = Path.GetFileName(file);
                        if (ImobiledeviceExecutables.Contains(name, StringComparer.OrdinalIgnoreCase)
                            || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(file, Path.Combine(imobileDir, name), overwrite: true);
                        }
                    }
                }
                else
                {
                    var zipPath = Path.Combine(Path.GetTempPath(), "imobiledevice-net.zip");
                    try
                    {
                        await DownloadWithProgressAsync(ImobiledeviceZipUrl, zipPath,
                            f => progress?.Report((0.5 + f * 0.5, "tools")), ct);

                        Directory.CreateDirectory(imobileDir);
                        using var archive = ZipFile.OpenRead(zipPath);
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.Name.Length == 0) continue;
                            var isWanted = ImobiledeviceExecutables.Contains(entry.Name,
                                StringComparer.OrdinalIgnoreCase);
                            var isDll = entry.Name.EndsWith(".dll",
                                StringComparison.OrdinalIgnoreCase);
                            if (!isWanted && !isDll) continue;

                            var destFile = Path.Combine(imobileDir, entry.Name);
                            var tmpFile = destFile + ".tmp";
                            try
                            {
                                entry.ExtractToFile(tmpFile, overwrite: true);
                                File.Move(tmpFile, destFile, overwrite: true);
                            }
                            finally
                            {
                                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { /* ignore */ }
                            }
                        }
                    }
                    finally
                    {
                        try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { /* best effort */ }
                    }
                }
            }

            await CheckAllAsync(ct);
            return Status.CliTools == DependencyState.Ok;
        }
        catch (OperationCanceledException)
        {
            Status.CliTools = DependencyState.Missing;
            StatusChanged?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            Status.LastError = ex.Message;
            AppLog.Error("InstallCliToolsAsync failed.", ex);
            Status.CliTools = DependencyState.Failed;
            StatusChanged?.Invoke();
            return false;
        }
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Preferred tools root; falls back to LocalAppData when the install
    /// folder (e.g. Program Files) is not writable without elevation.
    /// </summary>
    private string GetWritableToolsRoot()
    {
        var root = _tools.ToolsRoot;
        var fallback = Path.Combine(_tools.DataFolder, "tools");
        try
        {
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return root;
        }
        catch (Exception ex) when (
            (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            && !string.Equals(Path.GetFullPath(root), Path.GetFullPath(fallback), StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(fallback);
            var probe = Path.Combine(fallback, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            _tools.ToolsRootOverride = fallback;
            return fallback;
        }
    }

    private async Task DownloadWithProgressAsync(
        string url, string destination, Action<double> onFraction, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destination);
        if (dir is not null) Directory.CreateDirectory(dir);

        var partPath = destination + ".part";
        try
        {
            using var response = await _http.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = File.Create(partPath))
            {
                var buffer = new byte[81920];
                long read = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, count), ct);
                    read += count;
                    if (total > 0) onFraction(Math.Min(1.0, (double)read / total));
                }
            }

            File.Move(partPath, destination, overwrite: true);
            onFraction(1.0);
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { /* ignore */ }
            throw;
        }
    }
}
