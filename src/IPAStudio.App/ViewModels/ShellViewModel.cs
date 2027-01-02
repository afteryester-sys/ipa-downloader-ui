using System.Windows.Shell;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace IPAStudio.App.ViewModels;

public enum Page
{
    Setup,
    Login,
    Devices,
    AppPicker,
    Queue,
    Settings,
    DeviceInfo,
    Photos,

    /// <summary>
    /// Direct download page: fetch an IPA into a folder of the user's choice.
    /// Needs an Apple ID but no connected device.
    /// </summary>
    DirectDownload,

    /// <summary>
    /// iCloud page: signs in to an Apple ID and browses contacts, photos and notes from
    /// iCloud itself. Needs no connected device.
    /// </summary>
    ICloud,

    /// <summary>
    /// "On the device" page: the apps actually installed on the connected device, with the
    /// option to save one owned by the signed-in Apple ID as an IPA.
    /// </summary>
    OnDevice,

    /// <summary>
    /// IPA libraries: folders of local .ipa files the user named and keeps, listed with the
    /// app names read out of the archives and installable without an Apple ID.
    /// </summary>
    IpaCatalogs,

    /// <summary>
    /// Export photos and videos from any media: a drive, a folder, or an Android phone
    /// mounted as a plain file system. Needs no connected iOS device.
    /// </summary>
    MediaExport,

    /// <summary>IPSW catalog and resumable firmware downloads.</summary>
    Firmware,

    /// <summary>Application installation, downloads and devices analytics dashboard.</summary>
    Statistics,

    /// <summary>Batch media converter for HEIC, video, and Live Photos.</summary>
    MediaConverter,

    /// <summary>Local web server and Internet PC-to-PC data transfer hub.</summary>
    DataTransfer,

    /// <summary>Custom .m4r ringtone studio (audio/video trimmer + direct iPhone sync).</summary>
    Ringtones,

    /// <summary>3uTools FairPlay / AirFair keybag sync (3uFPSync) for permasigned IPAs.</summary>
    FairPlay,
}

/// <summary>
/// Pending cloud-app restoration request passed through the standard Apple ID sign-in flow.
/// </summary>
public sealed record CloudRestoreRequest(
    Device TargetDevice,
    string? SuggestedAppleId,
    IReadOnlyList<AppEntry> Apps);

/// <summary>Simple page-based navigation used by all viewmodels.</summary>
public interface INavigator
{
    void GoTo(Page page);
    void GoToMediaConverter();
    void GoToAppPicker(Device device);

    /// <summary>Opens the login screen for a device chosen before signing in.</summary>
    void GoToLoginForDevice(Device device);

    /// <summary>
    /// Opens the main login screen pre-filled with the device owner's Apple ID, and
    /// immediately starts restoring the queued cloud apps once sign-in completes.
    /// </summary>
    void GoToLoginForCloudRestore(CloudRestoreRequest request);

    /// <summary>Completes a pending cloud-app restore after a successful sign-in.</summary>
    void CompleteCloudRestoreLogin(CloudRestoreRequest request);

    /// <summary>Opens the detailed information screen for a device.</summary>
    void GoToDeviceInfo(Device device);

    /// <summary>Opens the photo transfer screen for a device.</summary>
    void GoToPhotos(Device device);

    /// <summary>Opens the list of apps installed on a device.</summary>
    void GoToOnDevice(Device device);

    /// <summary>Opens the install-from-file page (IPA libraries) for a device.</summary>
    void GoToIpaCatalogs(Device device);

    /// <summary>
    /// Opens the queue page for a specific operation. Needed because the queue page no
    /// longer has one queue of its own: it has to be told which operation to show.
    /// </summary>
    void GoToOperation(Operation operation);

    /// <summary>
    /// Returns to the previously shown page. Needed by pages reachable from anywhere
    /// (e.g. the direct download page via the corner menu), where a hardcoded back target would
    /// dump the user somewhere they never came from.
    /// </summary>
    void GoBack();

    /// <summary>
    /// Jumps straight to the device list, the app's home screen.
    ///
    /// Distinct from <see cref="GoBack"/>, which walks the history one step at a time: after a
    /// few hops through albums, app lists and queues, getting out meant pressing Back
    /// repeatedly and watching each intermediate screen reload on the way.
    /// </summary>
    void GoHome();
}

/// <summary>
/// Root viewmodel: owns the current page and wires child viewmodels together.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, INavigator
{
    [ObservableProperty]
    private ObservableObject _currentViewModel = null!;

    [ObservableProperty]
    private Page _currentPage = Page.Setup;

    /// <summary>
    /// Pages visited, most recent last, each with the device it was showing.
    ///
    /// Replaces a single "previous page" field, which could not survive its own use: going back
    /// ran through <see cref="GoTo"/>, and that first recorded the page being left as the new
    /// previous one. So after one Back the previous page was the page just abandoned, and the
    /// next Back returned to it — the two screens trading places for as long as the user kept
    /// pressing, which is exactly the loop reported.
    ///
    /// The device is stored alongside the page because the device-bound screens are handed
    /// their target on the way in. Recording the page alone sent the user back to an "Apps on
    /// the device" screen with no device attached to it.
    ///
    /// A list rather than a Stack so the oldest entry can be dropped once the history grows
    /// long; a Stack can only be trimmed from the end that matters.
    /// </summary>
    private readonly List<(Page Page, Device? Device)> _history = new();

    /// <summary>How many steps back are kept. Deep enough for any real path through the app.</summary>
    private const int MaxHistory = 32;

    /// <summary>Device passed to a page that needs a target (login/info/photos).</summary>
    private Device? _pendingDevice;

    /// <summary>Pending cloud-app restore passed to the standard login screen.</summary>
    private CloudRestoreRequest? _pendingCloudRestore;

    /// <summary>
    /// The device the current page was opened with, so it can be restored when the user comes
    /// back to it. Distinct from <see cref="_pendingDevice"/>, which is cleared as soon as it
    /// has been handed over.
    /// </summary>
    private Device? _currentDevice;

    /// <summary>
    /// False until the first page has been shown, so the startup navigation does not record a
    /// step back to a page that was never displayed.
    /// </summary>
    private bool _hasNavigated;

    /// <summary>Whether there is anywhere to go back to.</summary>
    public bool CanGoBack => _history.Count > 0;

    /// <summary>Whether the quick radial tool switcher icon is visible (all screens except initial Setup).</summary>
    public bool ShowToolsWheelButton => CurrentPage != Page.Setup;

    /// <summary>Global updater backing the corner update flyout (available everywhere).</summary>
    public UpdaterViewModel Updater { get; }

    /// <summary>Controls the What's New modal dialog and release notes.</summary>
    public WhatsNewViewModel WhatsNew { get; }

    private readonly SettingsService _settings;

    /// <summary>Backs the corner circle and the operations list, bound to from the window.</summary>
    public OperationService Operations { get; }

    /// <summary>
    /// Raised when an operation is minimised, for the window to animate the collapse into
    /// the corner circle. An event rather than a viewmodel flag because it is a one-shot
    /// visual cue with no state to hold.
    /// </summary>
    public event EventHandler? OperationMinimized;

    public TaskbarItemProgressState TaskbarProgressState
    {
        get
        {
            if (!Operations.HasRunning) return TaskbarItemProgressState.None;
            return string.Equals(_settings.Current.TaskbarProgressColorMode, "amber", StringComparison.OrdinalIgnoreCase)
                ? TaskbarItemProgressState.Paused
                : TaskbarItemProgressState.Normal;
        }
    }

    /// <summary>Whether the interactive snowfall overlay is enabled across the app.</summary>
    public bool SnowfallEnabled => _settings.Current.SnowfallEnabled;

    public double TaskbarProgressValue =>
        Operations.HasRunning ? Math.Clamp(Operations.OverallProgress / 100.0, 0.0, 1.0) : 0.0;

    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastTitle = "";
    [ObservableProperty] private string _toastMessage = "";
    [ObservableProperty] private string _toastIcon = "✓";
    [ObservableProperty] private string _toastGlyph = "\uE73E";
    [ObservableProperty] private System.Windows.Media.Brush _toastForegroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
    [ObservableProperty] private System.Windows.Media.Brush _toastBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0x10, 0xB9, 0x81));
    private Action? _lastToastAction;

    private DispatcherTimer? _toastDismissTimer;

    public ShellViewModel(UpdaterViewModel updater, OperationService operations, WhatsNewViewModel whatsNew, SettingsService settings)
    {
        Updater = updater;
        Operations = operations;
        WhatsNew = whatsNew;
        _settings = settings;
        _settings.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(TaskbarProgressState));
            OnPropertyChanged(nameof(SnowfallEnabled));
        };

        Operations.ReturnRequested += (_, op) => GoToOperation(op);
        Operations.MinimizeRequested += (_, op) => MinimizeOperation(op);

        Operations.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OperationService.HasRunning) or nameof(OperationService.OverallProgress))
            {
                OnPropertyChanged(nameof(TaskbarProgressState));
                OnPropertyChanged(nameof(TaskbarProgressValue));
            }
        };

        Operations.OperationCompleted += (_, op) =>
        {
            if (!_settings.Current.TaskCompletionNotificationsEnabled) return;

            string title = op.Kind switch
            {
                OperationKind.Install => Loc.Get("L.Notification.InstallCompleted"),
                OperationKind.Download => Loc.Get("L.Notification.DownloadCompleted"),
                OperationKind.Firmware => Loc.Get("L.Notification.FirmwareCompleted"),
                OperationKind.Transfer => Loc.Get("L.Notification.TransferCompleted"),
                OperationKind.Photos => Loc.Get("L.Notification.PhotosCompleted"),
                OperationKind.MediaExport => Loc.Get("L.Notification.MediaExportCompleted"),
                OperationKind.MediaConverter => Loc.Get("L.Notification.MediaConverterCompleted"),
                _ => Loc.Get("L.Notification.TaskCompleted")
            };

            string msg;
            if (op.Kind is OperationKind.Install or OperationKind.Transfer)
            {
                if (!string.IsNullOrWhiteSpace(op.Detail))
                {
                    title = op.Detail;
                }
                msg = !string.IsNullOrWhiteSpace(op.Subtitle) ? op.Subtitle : op.Title;
            }
            else if (op.Kind is OperationKind.MediaExport or OperationKind.Photos)
            {
                msg = !string.IsNullOrWhiteSpace(op.Detail)
                    ? op.Detail
                    : (!string.IsNullOrWhiteSpace(op.Subtitle) ? op.Subtitle : op.Title);
            }
            else if (op.Kind is OperationKind.Download)
            {
                msg = !string.IsNullOrWhiteSpace(op.Detail)
                    ? op.Detail
                    : (!string.IsNullOrWhiteSpace(op.Subtitle) ? op.Subtitle : op.Title);
            }
            else if (op.Kind is OperationKind.Firmware)
            {
                msg = !string.IsNullOrWhiteSpace(op.Detail) && op.Detail != Loc.Get("L.Firmware.Done")
                    ? op.Detail
                    : (!string.IsNullOrWhiteSpace(op.Subtitle) ? op.Subtitle : op.Title);
            }
            else
            {
                msg = !string.IsNullOrWhiteSpace(op.Detail)
                    ? op.Detail
                    : (!string.IsNullOrWhiteSpace(op.Title) ? op.Title : op.Subtitle);
            }

            string icon = op.Kind switch
            {
                OperationKind.Photos => "📷",
                OperationKind.MediaExport => "📷",
                OperationKind.MediaConverter => "🔄",
                OperationKind.Download => "📥",
                OperationKind.Firmware => "⚙",
                _ => "✓"
            };

            ShowToast(title, msg, icon, () => GoToOperation(op));
        };

        Updater.UpdateFound += ver =>
        {
            var verStr = $"{ver.Major}.{ver.Minor}.{ver.Build}";
            ShowToast(Loc.Get("L.Update.Title"), Loc.Format("L.Update.Available", verStr), "🔄", () =>
            {
                Updater.IsOpen = true;
            });
        };

        Updater.UpdateDownloaded += () =>
        {
            ShowToast(Loc.Get("L.Update.Title"), Loc.Get("L.Update.Ready"), "✓", () =>
            {
                Updater.IsOpen = true;
            });
        };

        Updater.AutoInstallNotice += msg =>
        {
            ShowToast(Loc.Get("L.Update.Title"), msg, "🔄", () =>
            {
                Updater.IsOpen = true;
            });
        };

        Updater.AutoInstallCountdownTick += msg =>
        {
            UpdateActiveToastMessage(msg);
        };

        GoTo(Page.Setup);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private static bool IsWindowForegroundAndActive(System.Windows.Window? window)
    {
        if (window is null) return false;
        if (window.WindowState == System.Windows.WindowState.Minimized) return false;
        if (!window.IsActive) return false;

        var helper = new System.Windows.Interop.WindowInteropHelper(window);
        var fg = GetForegroundWindow();
        return fg != IntPtr.Zero && fg == helper.Handle;
    }

    private void UpdateToastTheme(string icon)
    {
        string glyph;
        System.Windows.Media.Color color;

        switch (icon?.ToLowerInvariant())
        {
            case "🔄":
            case "update":
                glyph = "\uE895";
                color = System.Windows.Media.Color.FromRgb(0x3B, 0x82, 0xF6); // Accent blue
                break;
            case "📱":
            case "device":
                glyph = "\uE8EA";
                color = System.Windows.Media.Color.FromRgb(0x8B, 0x5C, 0xF6); // Purple
                break;
            case "📥":
            case "download":
                glyph = "\uE896";
                color = System.Windows.Media.Color.FromRgb(0x06, 0xB6, 0xD4); // Cyan
                break;
            case "⚠":
            case "warning":
                glyph = "\uE7BA";
                color = System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B); // Amber
                break;
            case "✕":
            case "error":
                glyph = "\uEA39";
                color = System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44); // Red
                break;
            case "📷":
            case "photos":
                glyph = "\uEB9F";
                color = System.Windows.Media.Color.FromRgb(0x0E, 0xA5, 0xE9); // Sky blue
                break;
            case "⚙":
            case "firmware":
                glyph = "\uE713";
                color = System.Windows.Media.Color.FromRgb(0x63, 0x66, 0xF1); // Indigo
                break;
            default:
                glyph = "\uE73E";
                color = System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81); // Emerald
                break;
        }

        ToastGlyph = glyph;
        ToastForegroundBrush = new System.Windows.Media.SolidColorBrush(color);
        ToastBackgroundBrush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x28, color.R, color.G, color.B));
    }

    public void ShowToast(string title, string message, string icon = "✓", Action? onClick = null)
    {
        if (!_settings.Current.TaskCompletionNotificationsEnabled) return;

        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            ToastTitle = title;
            ToastMessage = message;
            ToastIcon = icon;
            _lastToastAction = onClick;
            UpdateToastTheme(icon);

            var main = System.Windows.Application.Current?.MainWindow;
            bool isForeground = IsWindowForegroundAndActive(main);

            if (!isForeground)
            {
                // Minimized or behind another window: show floating desktop toast in bottom-right corner
                Views.DesktopToastWindow.ShowToast(title, message, icon, () =>
                {
                    if (main is not null)
                    {
                        if (main.WindowState == System.Windows.WindowState.Minimized)
                            main.WindowState = System.Windows.WindowState.Normal;
                        main.Activate();
                        main.Focus();
                    }
                    if (_lastToastAction != null)
                    {
                        var act = _lastToastAction;
                        _lastToastAction = null;
                        act.Invoke();
                    }
                    else
                    {
                        ToastClick();
                    }
                });
            }
            else
            {
                // Active in foreground: show in-app animated toast card
                IsToastVisible = true;

                _toastDismissTimer?.Stop();
                _toastDismissTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(4.5)
                };
                _toastDismissTimer.Tick += (_, _) =>
                {
                    _toastDismissTimer.Stop();
                    DismissToast();
                };
                _toastDismissTimer.Start();
            }
        });
    }

    /// <summary>
    /// Updates the message of the currently visible in-app toast in place (e.g. live 5..1s
    /// auto-install countdown) and extends its dismiss timer so it stays visible until completion.
    /// </summary>
    private void UpdateActiveToastMessage(string message)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!IsToastVisible) return;
            ToastMessage = message;
            if (_toastDismissTimer is not null)
            {
                _toastDismissTimer.Stop();
                _toastDismissTimer.Interval = TimeSpan.FromSeconds(3.0);
                _toastDismissTimer.Start();
            }
        });
    }

    [RelayCommand]
    public void DismissToast()
    {
        _toastDismissTimer?.Stop();
        IsToastVisible = false;
    }

    [RelayCommand]
    public void ToastClick()
    {
        if (_lastToastAction != null)
        {
            var act = _lastToastAction;
            _lastToastAction = null;
            act.Invoke();
        }
        else if (Updater.UpdateAvailable || Updater.UpdateReady)
        {
            Updater.IsOpen = true;
        }
        DismissToast();
    }

    /// <summary>
    /// Leaves an operation running and returns to the page it came from.
    ///
    /// The queue page is detached on the way out so a background operation's events stop
    /// arriving at a page now showing something else.
    /// </summary>
    private void MinimizeOperation(Operation operation)
    {
        Resolve<QueueViewModel>().Detach();

        // Back to where the operation was started from, which is where the user would go
        // next anyway — usually to start the second operation.
        if (operation.ReturnDevice is not null && operation.ReturnPage == Page.OnDevice)
            GoToOnDevice(operation.ReturnDevice);
        else if (operation.ReturnDevice is not null && operation.ReturnPage == Page.AppPicker)
            GoToAppPicker(operation.ReturnDevice);
        // No device to hand back for this one — it works off a plain path, not a connected
        // device — so it goes straight back to itself rather than falling through to the
        // device list, which would strand the corner circle's "return" action.
        else if (operation.ReturnPage == Page.MediaExport)
            GoTo(Page.MediaExport);
        else if (operation.ReturnPage == Page.MediaConverter)
            GoTo(Page.MediaConverter);
        else
            GoTo(Page.Devices);

        OperationMinimized?.Invoke(this, EventArgs.Empty);
    }

    public void GoToOperation(Operation operation)
    {
        // Only queue-backed work lives on the queue page. Photo copying runs inside the photos
        // page itself, and sending it here opened an empty "installing apps" screen with a
        // progress bar stuck at 0% — the operation was never a queue to begin with.
        if (operation.Queue is null)
        {
            if (operation.ReturnDevice is not null)
            {
                switch (operation.ReturnPage)
                {
                    case Page.Photos:
                        GoToPhotos(operation.ReturnDevice);
                        return;
                    case Page.OnDevice:
                        GoToOnDevice(operation.ReturnDevice);
                        return;
                    case Page.AppPicker:
                        GoToAppPicker(operation.ReturnDevice);
                        return;
                }
            }

            GoTo(operation.ReturnPage);
            return;
        }

        // Attach before navigating: OnNavigatedTo starts the run, and with no queue attached
        // it would open an empty page and never start the work.
        Resolve<QueueViewModel>().Attach(operation);
        GoTo(Page.Queue);
    }

    public void GoTo(Page page) => Navigate(page, recordHistory: true);

    /// <summary>
    /// Performs the page switch. <paramref name="recordHistory"/> is false only when going
    /// back: recording that step would put the page being left onto the history the user is
    /// currently walking out of, which is what made Back bounce between two screens.
    /// </summary>
    private void Navigate(Page page, bool recordHistory)
    {
        (App.Services?.GetService(typeof(AppActivityTracker)) as AppActivityTracker)?.RecordActivity();
        // A repeat of the current page is not a step; recording it would mean one Back press
        // that visibly does nothing. The very first navigation has no page to record either.
        if (recordHistory && _hasNavigated && page != CurrentPage)
        {
            _history.Add((CurrentPage, _currentDevice));

            if (_history.Count > MaxHistory)
                _history.RemoveAt(0);
        }

        // Captured before _pendingDevice is cleared below, so returning here later reopens the
        // page against the same device.
        _currentDevice = _pendingDevice ?? (page == CurrentPage ? _currentDevice : null);

        CurrentPage = page;
        CurrentViewModel = page switch
        {
            Page.Setup => Resolve<SetupViewModel>(),
            Page.Login => Resolve<LoginViewModel>(),
            Page.Devices => Resolve<DevicesViewModel>(),
            Page.AppPicker => Resolve<AppPickerViewModel>(),
            Page.Queue => Resolve<QueueViewModel>(),
            Page.Settings => Resolve<SettingsViewModel>(),
            Page.DeviceInfo => Resolve<DeviceInfoViewModel>(),
            Page.Photos => Resolve<PhotosViewModel>(),
            Page.DirectDownload => Resolve<DirectDownloadViewModel>(),
            Page.ICloud => Resolve<ICloudViewModel>(),
            Page.OnDevice => Resolve<OnDeviceViewModel>(),
            Page.IpaCatalogs => Resolve<IpaCatalogsViewModel>(),
            Page.MediaExport => Resolve<MediaExportViewModel>(),
            Page.Firmware => Resolve<FirmwareViewModel>(),
            Page.Statistics => Resolve<StatisticsViewModel>(),
            Page.MediaConverter => Resolve<MediaConverterViewModel>(),
            Page.DataTransfer => Resolve<DataTransferViewModel>(),
            Page.Ringtones => Resolve<RingtonesViewModel>(),
            Page.FairPlay => Resolve<FairPlayViewModel>(),
            _ => CurrentViewModel,
        };

        // Hand the pending device to pages that need one, before OnNavigatedTo runs.
        switch (CurrentViewModel)
        {
            case LoginViewModel login:
                login.SetPendingDevice(_pendingDevice);
                login.SetPendingCloudRestore(_pendingCloudRestore);
                break;
            case DeviceInfoViewModel info when _pendingDevice is not null: info.SetDevice(_pendingDevice); break;
            case PhotosViewModel photos when _pendingDevice is not null: photos.SetDevice(_pendingDevice); break;
            case OnDeviceViewModel onDevice when _pendingDevice is not null: onDevice.SetDevice(_pendingDevice); break;
            case IpaCatalogsViewModel catalogs when _pendingDevice is not null: catalogs.SetDevice(_pendingDevice); break;
        }

        if (CurrentViewModel is IPageAware aware)
            aware.OnNavigatedTo(this);

        _pendingDevice = null;
        _pendingCloudRestore = null;
        _hasNavigated = true;

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(ShowToolsWheelButton));
    }

    public void GoToAppPicker(Device device)
    {
        var picker = Resolve<AppPickerViewModel>();
        picker.TargetDevice = device;

        // This page takes its device by assignment rather than through _pendingDevice, but the
        // history still needs to know which device it was showing.
        _pendingDevice = device;
        GoTo(Page.AppPicker);
    }

    public void GoToLoginForDevice(Device device)
    {
        _pendingCloudRestore = null;
        _pendingDevice = device;
        GoTo(Page.Login);
    }

    public void GoToLoginForCloudRestore(CloudRestoreRequest request)
    {
        _pendingCloudRestore = request;
        _pendingDevice = request.TargetDevice;
        GoTo(Page.Login);
    }

    public void CompleteCloudRestoreLogin(CloudRestoreRequest request)
    {
        var onDevice = Resolve<OnDeviceViewModel>();
        onDevice.SetDevice(request.TargetDevice);
        onDevice.StartCloudRestoreOperation(request.TargetDevice, request.Apps);

        // Do not leave the transient Login screen on the Back stack behind Queue.
        for (var i = _history.Count - 1; i >= 0; i--)
        {
            if (_history[i].Page == Page.Login)
                _history.RemoveAt(i);
        }
    }

    public void GoToDeviceInfo(Device device)
    {
        _pendingDevice = device;
        GoTo(Page.DeviceInfo);
    }

    public void GoToPhotos(Device device)
    {
        _pendingDevice = device;
        GoTo(Page.Photos);
    }

    public void GoToOnDevice(Device device)
    {
        _pendingDevice = device;
        GoTo(Page.OnDevice);
    }

    public void GoToIpaCatalogs(Device device)
    {
        _pendingDevice = device;
        GoTo(Page.IpaCatalogs);
    }

    public void GoToMediaConverter() => GoTo(Page.MediaConverter);

    public void GoBack()
    {
        // Nothing recorded yet — the device list is the app's root, and pressing Back on a page
        // reached some other way should land somewhere sensible rather than do nothing.
        if (_history.Count == 0)
        {
            Navigate(Page.Devices, recordHistory: false);
            return;
        }

        var (page, device) = _history[^1];
        _history.RemoveAt(_history.Count - 1);

        // Restored so a device-bound page reopens against the device it was showing.
        _pendingDevice = device;

        if (page == Page.AppPicker && device is not null)
            Resolve<AppPickerViewModel>().TargetDevice = device;

        Navigate(page, recordHistory: false);
    }

    public void GoHome()
    {
        // Leaving the queue page detaches it, exactly as minimising does: the operation keeps
        // running in the background, but its events must stop arriving at a page that is now
        // showing the device list.
        if (CurrentPage == Page.Queue)
            Resolve<QueueViewModel>().Detach();

        // History is dropped rather than appended to: Home is the way out of a deep path, so
        // keeping those screens would leave Back walking back into the maze that was just left.
        _history.Clear();
        _currentDevice = null;
        _pendingDevice = null;

        Navigate(Page.Devices, recordHistory: false);
    }

    private static T Resolve<T>() where T : ObservableObject
        => App.Services.GetRequiredService<T>();
}

/// <summary>Implemented by page viewmodels that need to react to navigation.</summary>
public interface IPageAware
{
    void OnNavigatedTo(INavigator navigator);
}
