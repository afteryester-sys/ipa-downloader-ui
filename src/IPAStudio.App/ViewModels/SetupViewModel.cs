using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// First-run environment check: verifies Apple drivers (classic service or
/// Microsoft Store iTunes / Apple Devices), optional iCloud (required by
/// ipatool v3), and the bundled CLI tools.
/// </summary>
public sealed partial class SetupViewModel : ObservableObject, IPageAware
{
    private const string ITunesUrl = "https://www.apple.com/itunes/download/win64";
    private const string AppleDevicesAumid = "AppleInc.AppleDevices_nzyj5cx40ttqa!App";

    private const string ICloudStoreProtocolUrl = "ms-windows-store://pdp/?productid=9PKTQ5699M62";
    private const string ICloudStoreWebUrl = "https://apps.microsoft.com/detail/9PKTQ5699M62";

    private readonly DependencyService _deps;
    private readonly SettingsService _settings;
    private INavigator? _navigator;
    private bool _checkStarted;
    private int _flowGeneration;

    [ObservableProperty] private DependencyState _driversState;
    [ObservableProperty] private DependencyState _itunesState;
    [ObservableProperty] private DependencyState _toolsState;
    [ObservableProperty] private DependencyState _iCloudState = DependencyState.Unknown;
    [ObservableProperty] private bool _hasLegacyConflict;
    [ObservableProperty] private bool _isAppleServiceStopped;
    [ObservableProperty] private bool _isStoreInactive;
    [ObservableProperty] private string? _installedITunesVersion;
    [ObservableProperty] private string? _downloadedInstallerPath;

    [ObservableProperty] private string _driversHintText = "";
    [ObservableProperty] private string _iTunesHintText = "";
    [ObservableProperty] private string _toolsHintText = "";
    [ObservableProperty] private string _busyStatusText = "";

    /// <summary>True when using ipatool v3 — iCloud for Windows is then required.</summary>
    [ObservableProperty] private bool _needsICloud;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallITunesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallToolsCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallICloudCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartAppleServiceCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenInstalledAppleAppCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallLegacyITunesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RecheckCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallITunesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallToolsCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallICloudCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartAppleServiceCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenInstalledAppleAppCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallLegacyITunesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RecheckCommand))]
    private bool _isChecking;

    /// <summary>True briefly when all checks passed, before auto-continuing.</summary>
    [ObservableProperty] private bool _isReadySuccess;

    /// <summary>True when all required components are installed, but a non-blocking action is offered (stopped service / inactive Store app).</summary>
    [ObservableProperty] private bool _isReadyToContinue;

    /// <summary>0..1 install progress; negative means indeterminate.</summary>
    [ObservableProperty] private double _installProgress = -1;

    [ObservableProperty] private bool _isProgressIndeterminate = true;

    [ObservableProperty] private string? _busyStage;

    [ObservableProperty] private bool _allReady;

    [ObservableProperty] private string? _errorMessage;

    /// <summary>
    /// Whether the Skip/Continue button should be shown.
    /// Hidden while the initial check hasn't run yet.
    /// </summary>
    [ObservableProperty] private bool _canSkip;

    public SetupViewModel(DependencyService deps, SettingsService settings)
    {
        _deps = deps;
        _settings = settings;
        _deps.StatusChanged += OnStatusChanged;
        RefreshHintTexts();
    }

    public async void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        NeedsICloud = _settings.Current.IpatoolVersion == 3 && !_settings.Current.UseBetaAppleAuthentication;
        if (_checkStarted) return;
        _checkStarted = true;
        await RunChecksAsync();
    }

    private void OnStatusChanged()
    {
        var app = Application.Current;
        if (app is null) return;

        if (app.Dispatcher.CheckAccess())
            ApplyStatus();
        else
            app.Dispatcher.Invoke(ApplyStatus);
    }

    private void ApplyStatus()
    {
        var s = _deps.Status;
        DriversState = s.AppleDrivers;
        ItunesState = s.ITunes;
        ToolsState = s.CliTools;
        ICloudState = s.ICloud;
        AllReady = s.AllReady;
        HasLegacyConflict = s.HasLegacyConflict;
        IsAppleServiceStopped = s.IsAppleServiceStopped;
        IsStoreInactive = s.IsStoreInactive;
        InstalledITunesVersion = s.InstalledITunesVersion;
        DownloadedInstallerPath = s.DownloadedInstallerPath;
        RefreshHintTexts();
    }

    private void RefreshHintTexts()
    {
        var s = _deps.Status;

        DriversHintText = s.AppleDriversDetail switch
        {
            "service_running" => Loc.Get("L.Setup.DriversRunning"),
            "service_stopped" => Loc.Get("L.Setup.DriversStopped"),
            "store_process_running" => Loc.Get("L.Setup.DriversStoreRunning"),
            "store_installed_inactive" => Loc.Get("L.Setup.DriversStoreInactive"),
            "files_present" => Loc.Get("L.Setup.DriversFilesPresent"),
            _ => Loc.Get("L.Setup.DriversHint"),
        };

        ITunesHintText = s.ITunesDetail switch
        {
            "desktop" when !string.IsNullOrEmpty(s.InstalledITunesVersion) =>
                Loc.Format("L.Setup.ITunesDesktopFoundVer", s.InstalledITunesVersion),
            "desktop" => Loc.Get("L.Setup.ITunesDesktopFound"),
            "store" when !string.IsNullOrEmpty(s.InstalledITunesVersion) =>
                Loc.Format("L.Setup.ITunesStoreFoundVer", s.InstalledITunesVersion),
            "store" => Loc.Get("L.Setup.ITunesStoreFound"),
            "apple_devices" when !string.IsNullOrEmpty(s.InstalledAppleDevicesVersion) =>
                Loc.Format("L.Setup.AppleDevicesFoundVer", s.InstalledAppleDevicesVersion),
            "apple_devices" => Loc.Get("L.Setup.AppleDevicesFound"),
            "drivers_only" => Loc.Get("L.Setup.ITunesDriversOnly"),
            _ => Loc.Get("L.Setup.ITunesHint"),
        };

        ToolsHintText = s.CliTools is DependencyState.Missing or DependencyState.Failed
            && !string.IsNullOrEmpty(s.CliToolsDetail)
            ? Loc.Format("L.Setup.ToolsMissingDetail", s.CliToolsDetail)
            : Loc.Get("L.Setup.ToolsHint");
    }

    private void UpdateBusyProgress(double fraction, string stage)
    {
        IsProgressIndeterminate = fraction < 0;
        InstallProgress = Math.Max(0, fraction);
        BusyStage = stage;
        var pct = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);

        BusyStatusText = stage switch
        {
            "winget" => Loc.Get("L.Setup.StageWinget"),
            "download" when fraction >= 0 => Loc.Format("L.Setup.StageDownload", pct),
            "download" => Loc.Get("L.Setup.StageDownloadIndeterminate"),
            "install" => Loc.Get("L.Setup.StageInstall"),
            "interactive" => Loc.Get("L.Setup.StageInteractive"),
            "uninstall_old" => Loc.Get("L.Setup.StageUninstallOld"),
            "start_service" => Loc.Get("L.Setup.StageStartService"),
            "tools" when fraction >= 0 => Loc.Format("L.Setup.StageTools", pct),
            "tools" => Loc.Get("L.Setup.StageToolsIndeterminate"),
            _ => Loc.Get("L.Setup.Installing"),
        };
    }

    private async Task RunChecksAsync()
    {
        if (IsChecking || IsBusy) return;

        var gen = ++_flowGeneration;
        IsChecking = true;
        IsReadySuccess = false;
        IsReadyToContinue = false;
        CanSkip = false;
        ErrorMessage = null;
        try
        {
            // Keep checking state briefly visible so the user sees environment verification happening.
            var minVisible = Task.Delay(600);
            await _deps.CheckAllAsync();

            // Always auto-download/repair missing CLI tools on first launch — even if
            // iTunes/Apple drivers aren't installed yet!
            if (_deps.Status.CliTools == DependencyState.Missing)
            {
                await RunToolsInstallCoreAsync(autoContinueOnSuccess: false);
            }

            await minVisible;
        }
        finally
        {
            IsChecking = false;
            CanSkip = true;
        }

        if (gen == _flowGeneration)
            await EvaluateCompletionAsync(gen, autoDelayMs: 1100);
    }

    private async Task EvaluateCompletionAsync(int gen, int autoDelayMs)
    {
        var icloudOk = !NeedsICloud || _deps.Status.ICloud == DependencyState.Ok;
        var ready = _deps.Status.AllReady && icloudOk;
        if (!ready)
        {
            IsReadySuccess = false;
            IsReadyToContinue = false;
            return;
        }

        if (_deps.Status.CanAutoContinue)
        {
            IsReadyToContinue = false;
            IsReadySuccess = true;
            await Task.Delay(autoDelayMs);
            if (gen == _flowGeneration)
                _navigator?.GoTo(Page.Login);
        }
        else
        {
            // Everything IS installed, just stopped classic service or inactive Store package.
            // Keep the screen open so the user sees the accurate note and can act or Continue.
            IsReadySuccess = false;
            IsReadyToContinue = true;
        }
    }

    private bool CanRunInstall() => !IsBusy && !IsChecking;

    private string BuildFailureMessage(string defaultResourceKey)
    {
        var err = _deps.Status.LastError;
        if (string.Equals(err, "uac_cancelled", StringComparison.Ordinal))
            return Loc.Get("L.Setup.UacCancelled");
        if (string.Equals(err, "user_cancelled", StringComparison.Ordinal))
            return Loc.Get("L.Setup.UserCancelled");
        if (string.Equals(err, "reboot_required", StringComparison.Ordinal))
            return Loc.Get("L.Setup.RebootRequired");

        var baseMsg = Loc.Get(defaultResourceKey);
        if (!string.IsNullOrWhiteSpace(err) && !err.StartsWith("exit_code:", StringComparison.Ordinal))
            return $"{baseMsg}\n({err})";

        return baseMsg;
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task InstallITunesAsync()
    {
        var gen = ++_flowGeneration;
        IsBusy = true;
        IsReadyToContinue = false;
        ErrorMessage = null;
        UpdateBusyProgress(-1, "winget");
        try
        {
            var progress = new Progress<(double fraction, string stage)>(p =>
                UpdateBusyProgress(p.fraction, p.stage));

            var ok = await _deps.InstallITunesAsync(progress);
            if (!ok)
            {
                ErrorMessage = BuildFailureMessage("L.Setup.ITunesFailed");
                return;
            }

            // Ensure CLI tools are also pulled in right after iTunes installation succeeds.
            if (_deps.Status.CliTools != DependencyState.Ok)
            {
                var toolsOk = await _deps.InstallCliToolsAsync(progress);
                if (!toolsOk)
                {
                    ErrorMessage = BuildFailureMessage("L.Setup.ToolsFailed");
                    return;
                }
            }

            if (gen == _flowGeneration)
                await EvaluateCompletionAsync(gen, autoDelayMs: 900);
        }
        finally
        {
            IsBusy = false;
            BusyStage = null;
            BusyStatusText = "";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task StartAppleServiceAsync()
    {
        var gen = ++_flowGeneration;
        IsBusy = true;
        ErrorMessage = null;
        UpdateBusyProgress(-1, "start_service");
        try
        {
            var progress = new Progress<(double fraction, string stage)>(p =>
                UpdateBusyProgress(p.fraction, p.stage));

            var ok = await _deps.StartAppleMobileDeviceServiceAsync(progress);
            if (!ok)
            {
                ErrorMessage = BuildFailureMessage("L.Setup.StartServiceFailed");
                return;
            }

            if (gen == _flowGeneration)
                await EvaluateCompletionAsync(gen, autoDelayMs: 800);
        }
        finally
        {
            IsBusy = false;
            BusyStage = null;
            BusyStatusText = "";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task InstallToolsAsync()
    {
        await RunToolsInstallCoreAsync(autoContinueOnSuccess: true);
    }

    private async Task RunToolsInstallCoreAsync(bool autoContinueOnSuccess)
    {
        var gen = autoContinueOnSuccess ? ++_flowGeneration : _flowGeneration;
        IsBusy = true;
        ErrorMessage = null;
        UpdateBusyProgress(-1, "tools");
        try
        {
            var progress = new Progress<(double fraction, string stage)>(p =>
                UpdateBusyProgress(p.fraction, p.stage));

            var ok = await _deps.InstallCliToolsAsync(progress);
            if (!ok)
            {
                ErrorMessage = BuildFailureMessage("L.Setup.ToolsFailed");
            }
            else if (autoContinueOnSuccess && gen == _flowGeneration)
            {
                await EvaluateCompletionAsync(gen, autoDelayMs: 900);
            }
        }
        finally
        {
            IsBusy = false;
            BusyStage = null;
            BusyStatusText = "";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task RecheckAsync()
    {
        NeedsICloud = _settings.Current.IpatoolVersion == 3 && !_settings.Current.UseBetaAppleAuthentication;
        await RunChecksAsync();
    }

    /// <summary>Opens the official iTunes download page in the default browser.</summary>
    [RelayCommand]
    private void OpenITunesPage()
    {
        try { Process.Start(new ProcessStartInfo(ITunesUrl) { UseShellExecute = true }); }
        catch { /* ignore */ }
    }

    /// <summary>Opens the installed Microsoft Store Apple Devices or iTunes app and rechecks.</summary>
    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task OpenInstalledAppleAppAsync()
    {
        var launched = false;
        if (_deps.Status.HasAppleDevicesApp)
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{AppleDevicesAumid}")
                {
                    UseShellExecute = true,
                });
                launched = true;
            }
            catch { /* fall back to Store iTunes alias below */ }
        }

        if (!launched)
        {
            try
            {
                var storeAlias = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WindowsApps", "iTunes.exe");
                if (File.Exists(storeAlias))
                {
                    Process.Start(new ProcessStartInfo(storeAlias) { UseShellExecute = true });
                    launched = true;
                }
            }
            catch { /* fall back to web page below */ }
        }

        if (!launched)
        {
            OpenITunesPage();
            return;
        }

        await Task.Delay(2500);
        await RunChecksAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task InstallICloudAsync()
    {
        var gen = ++_flowGeneration;
        IsBusy = true;
        ErrorMessage = null;
        UpdateBusyProgress(-1, "download");
        try
        {
            var progress = new Progress<(double fraction, string stage)>(p =>
                UpdateBusyProgress(p.fraction, p.stage));

            var ok = await _deps.InstallICloudAsync(progress);
            ICloudState = _deps.Status.ICloud;

            if (!ok)
            {
                if (string.Equals(_deps.Status.LastError, "uac_cancelled", StringComparison.Ordinal))
                {
                    ErrorMessage = Loc.Get("L.Setup.UacCancelled");
                }
                else
                {
                    ErrorMessage = Loc.Get("L.Setup.ICloudFailed");
                    OpenICloudStore();
                }
            }
            else if (gen == _flowGeneration)
            {
                await EvaluateCompletionAsync(gen, autoDelayMs: 900);
            }
        }
        finally
        {
            IsBusy = false;
            BusyStage = null;
            BusyStatusText = "";
        }
    }

    private static void OpenICloudStore()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ICloudStoreProtocolUrl) { UseShellExecute = true });
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo(ICloudStoreWebUrl) { UseShellExecute = true }); }
            catch { /* ignore */ }
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunInstall))]
    private async Task UninstallLegacyITunesAsync()
    {
        ++_flowGeneration;
        IsBusy = true;
        ErrorMessage = null;
        UpdateBusyProgress(-1, "uninstall_old");
        try
        {
            var ok = await _deps.UninstallLegacyITunesAsync();
            if (!ok)
            {
                ErrorMessage = BuildFailureMessage("L.Setup.UninstallLegacyFailed");
            }
            else
            {
                await RunChecksAsync();
            }
        }
        finally
        {
            IsBusy = false;
            BusyStage = null;
            BusyStatusText = "";
        }
    }

    [RelayCommand]
    private void OpenDownloadedInstaller()
    {
        try
        {
            var path = DownloadedInstallerPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                var downloadsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                path = Path.Combine(downloadsDir, "iTunes64Setup.exe");
            }

            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" });
            }
            else
            {
                OpenITunesPage();
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            ErrorMessage = Loc.Get("L.Setup.UacCancelled");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{Loc.Get("L.Setup.ITunesFailed")}\n({ex.Message})";
        }
    }

    [RelayCommand]
    private void Skip()
    {
        ++_flowGeneration;
        _navigator?.GoTo(Page.Login);
    }
}
