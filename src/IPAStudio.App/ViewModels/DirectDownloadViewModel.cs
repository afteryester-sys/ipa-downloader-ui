using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;
using Microsoft.Win32;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// Direct download: enter a Bundle ID, App Store ID or link, pick a folder, get the IPA signed with the
/// signed-in Apple ID saved straight into that folder.
///
/// Deliberately independent of the queue and of any connected device — the point is
/// "a new app came out, I want the file now", which has nothing to do with installing
/// onto a phone. It therefore does NOT go through <see cref="QueueService"/> (that
/// pipeline requires a target device) and calls <see cref="DownloadService"/> directly.
/// </summary>
/// <summary>
/// A selectable wrapper around a connected device for multi-target installation.
/// </summary>
public sealed partial class SelectableDevice : ObservableObject
{
    public Device Device { get; }

    [ObservableProperty]
    private bool _isSelected;

    public string Name { get => Device.Name; set { } }
    public string Model { get => Device.Model; set { } }
    public string OsVersion { get => Device.OsVersion; set { } }
    public string Udid { get => Device.Udid; set { } }
    public DeviceLink Link => Device.Link;
    public string DeviceClass { get => Device.DeviceClass; set { } }

    public SelectableDevice(Device device, bool isSelected = false)
    {
        Device = device;
        _isSelected = isSelected;
    }
}

public sealed partial class DirectDownloadViewModel : ObservableObject, IPageAware
{
    private readonly CatalogService _catalog;
    private readonly DownloadService _download;
    private readonly AuthService _auth;
    private readonly SettingsService _settings;

    /// <summary>
    /// Connected devices, used only to recover a name and icon the store refused to give.
    /// This page deliberately works without a device; these are consulted when one happens
    /// to be attached, never required.
    /// </summary>
    private readonly DeviceService _devices;
    private readonly InstallService _install;

    /// <summary>
    /// Local .ipa libraries. The third place an app's name and icon can come from, and the only
    /// one that answers with no network and no phone attached.
    /// </summary>
    private readonly IpaCatalogService _ipaCatalogs;

    /// <summary>Where a download registers itself so leaving the page does not hide it.</summary>
    private readonly OperationService _operations;

    /// <summary>
    /// The fallback route through iTunes 12.6.5.3. Independent of <see cref="DownloadService"/>
    /// and of the Apple ID signed in here — that is the entire reason it is worth having.
    /// </summary>
    private readonly ItunesLegacyService _itunes;
    private readonly StatisticsService _stats;
    private readonly DownloadThrottle _throttle;

    private INavigator? _navigator;

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _installCts;

    private readonly SemaphoreSlim _queueGate = new(1, 1);
    private readonly SemaphoreSlim _queueSignal = new(0, int.MaxValue);

    public ObservableCollection<DirectDownloadQueueItem> DownloadQueue { get; } = new();

    [ObservableProperty]
    private bool _hasQueue;

    [ObservableProperty]
    private int _activeQueueCount;

    [ObservableProperty]
    private int _completedQueueCount;

    [ObservableProperty]
    private string _queueSummaryText = "";

    public DirectDownloadViewModel(
        CatalogService catalog,
        DownloadService download,
        AuthService auth,
        SettingsService settings,
        DeviceService devices,
        InstallService install,
        OperationService operations,
        IpaCatalogService ipaCatalogs,
        ItunesLegacyService itunes,
        StatisticsService stats,
        DownloadThrottle throttle)
    {
        _itunes = itunes;
        _ipaCatalogs = ipaCatalogs;
        _catalog = catalog;
        _download = download;
        _auth = auth;
        _settings = settings;
        _devices = devices;
        _install = install;
        _operations = operations;
        _stats = stats;
        _throttle = throttle;

        // Reuse the last folder so a user grabbing several apps in a row picks once.
        DestinationFolder = settings.Current.LastDirectDownloadFolder ?? "";

        _devices.DeviceConnected += (_, _) => RunOnUi(LoadDevices);
        _devices.DeviceDisconnected += (_, _) => RunOnUi(LoadDevices);
        _devices.DeviceUpdated += (_, _) => RunOnUi(LoadDevices);
        _auth.AccountChanged += (_, _) => RunOnUi(OnAuthAccountChanged);
        LoadDevices();
    }

    // ---- Input ----

    [ObservableProperty]
    private string _bundleId = "";

    partial void OnBundleIdChanged(string value)
    {
        if (FoundApp is not null && !IsFoundAppMatchingQuery())
        {
            FoundApp = null;
            FoundIconUrl = null;
            FoundIconImage = null;
            IsInCatalog = false;
            SavedPath = null;
            IsDevicePickerOpen = false;
        }
    }

    private bool IsFoundAppMatchingQuery()
    {
        if (FoundApp is null) return false;
        var query = AppQueryParser.Parse(BundleId);
        if (!query.IsValid) return false;

        if (!string.IsNullOrEmpty(FoundApp.BundleId) && string.Equals(FoundApp.BundleId, query.BundleId, StringComparison.OrdinalIgnoreCase))
            return true;

        if (FoundApp.AppStoreId > 0 && (FoundApp.AppStoreId == query.AppStoreId || string.Equals(FoundApp.AppStoreId.ToString(), BundleId?.Trim(), StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    [ObservableProperty]
    private string _destinationFolder = "";

    // ---- Resolved app ----

    /// <summary>The app found for <see cref="BundleId"/>, or null before a lookup.</summary>
    [NotifyPropertyChangedFor(nameof(FoundDetails))]
    [ObservableProperty]
    private AppEntry? _foundApp;

    /// <summary>
    /// Bundle id and version on one line, joined only where they exist. An unlisted app has
    /// neither, and the view previously drew the separator regardless, leaving a stray "·"
    /// hanging under the name.
    /// </summary>
    public string? FoundDetails
    {
        get
        {
            if (FoundApp is null) return null;

            var parts = new[] { FoundApp.BundleId, FoundApp.LatestVersion }
                .Where(p => !string.IsNullOrWhiteSpace(p));

            var text = string.Join("  ·  ", parts);
            return string.IsNullOrEmpty(text) ? null : text;
        }
    }

    [ObservableProperty]
    private string? _foundIconUrl;

    /// <summary>
    /// Home-screen artwork read off a connected device, for apps the store has no artwork URL
    /// for. Held as an image rather than a URL because it never had one: the bytes come from
    /// SpringBoard.
    /// </summary>
    [ObservableProperty]
    private ImageSource? _foundIconImage;

    /// <summary>
    /// True when the found app is already in the catalog, so the button reads
    /// "already added" instead of offering a duplicate.
    /// </summary>
    [NotifyPropertyChangedFor(nameof(CanAddToCatalog))]
    [ObservableProperty]
    private bool _isInCatalog;

    /// <summary>An app was found and is not in the catalog yet.</summary>
    /// <summary>
    /// Provisional entries are excluded: the catalog is keyed by store id and holds the
    /// metadata shown in the app list, so saving one would add a permanent row with a bundle
    /// id for a name, no icon and an id of zero — which would then collide with every other
    /// such row.
    /// </summary>
    public bool CanAddToCatalog =>
        FoundApp is { IsProvisional: false, AppStoreId: > 0 } && !IsInCatalog;

    partial void OnFoundAppChanged(AppEntry? value)
    {
        OnPropertyChanged(nameof(CanAddToCatalog));
        FileName = value is null ? "" : DownloadService.BuildDefaultFileName(value);

        // A rename left open from a previous lookup would otherwise edit the *new*
        // app's file name while still looking like it belongs to the old one.
        IsRenaming = false;
        RenameText = "";
        FileNameError = null;
    }

    /// <summary>
    /// Output file name (no extension) the app will be saved under. Defaults to
    /// <see cref="DownloadService.BuildDefaultFileName"/> and is only ever changed
    /// through the rename panel below.
    /// </summary>
    [ObservableProperty]
    private string _fileName = "";

    /// <summary>True while the inline "rename" panel under the found app is open.</summary>
    [ObservableProperty]
    private bool _isRenaming;

    /// <summary>
    /// Text being edited in the rename panel; only written back to <see cref="FileName"/>
    /// once it is confirmed.
    /// </summary>
    [ObservableProperty]
    private string _renameText = "";

    [ObservableProperty]
    private string? _fileNameError;

    /// <summary>Opens the rename panel, pre-filled with the current output name.</summary>
    [RelayCommand]
    private void StartRename()
    {
        if (FoundApp is null) return;

        RenameText = FileName;
        FileNameError = null;
        IsRenaming = true;
    }

    [RelayCommand]
    private void CancelRename()
    {
        IsRenaming = false;
        RenameText = "";
        FileNameError = null;
    }

    [RelayCommand]
    private void CommitRename()
    {
        if (!DownloadService.TryNormalizeIpaFileName(RenameText, out var normalized))
        {
            // Leave the panel open so the error sits right next to the text the
            // user is still editing, instead of silently closing on bad input.
            FileNameError = Str("L.Direct.FileNameInvalid");
            return;
        }

        FileName = normalized;
        IsRenaming = false;
        RenameText = "";
        FileNameError = null;
    }

    // ---- State ----

    [ObservableProperty]
    private bool _isLookingUp;

    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyPropertyChangedFor(nameof(IsActionInProgress))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [ObservableProperty]
    private bool _isDownloading;

    partial void OnIsDownloadingChanged(bool value) => InstallToDeviceCommand.NotifyCanExecuteChanged();

    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyPropertyChangedFor(nameof(IsActionInProgress))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [ObservableProperty]
    private bool _isInstalling;

    partial void OnIsInstallingChanged(bool value) => InstallToDeviceCommand.NotifyCanExecuteChanged();

    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyPropertyChangedFor(nameof(IsActionInProgress))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [ObservableProperty]
    private bool _isPurchasing;

    [NotifyPropertyChangedFor(nameof(ActiveProgress))]
    [ObservableProperty]
    private double _installProgress;

    public bool IsActionInProgress => IsDownloading || IsInstalling || IsPurchasing;

    public double ActiveProgress => IsInstalling ? InstallProgress : Progress;

    [NotifyPropertyChangedFor(nameof(ActiveProgress))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [ObservableProperty]
    private double _progress;

    /// <summary>True during the Apple handshake, before any byte exists.</summary>
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [ObservableProperty]
    private bool _isConnecting;

    /// <summary>True while ipatool repackages the archive after the transfer.</summary>
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [ObservableProperty]
    private bool _isFinalizing;

    /// <summary>
    /// True while a transfer or install is running with nothing measurable to show.
    /// </summary>
    public bool IsProgressIndeterminate =>
        (IsDownloading && (IsConnecting || IsFinalizing || Progress <= 0))
        || (IsInstalling && InstallProgress <= 0);

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    private string? _errorText;

    /// <summary>Path of the finished file; drives the "Open folder" and "Install to device" buttons.</summary>
    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [ObservableProperty]
    private string? _savedPath;

    partial void OnSavedPathChanged(string? value) => InstallToDeviceCommand.NotifyCanExecuteChanged();

    // ---- Device selection & picker ----

    [ObservableProperty]
    private bool _isDevicePickerOpen;

    public ObservableCollection<SelectableDevice> TargetDevices { get; } = new();

    public ObservableCollection<Device> ConnectedDevices { get; } = new();

    public Device? SelectedDevice => TargetDevices.FirstOrDefault(d => d.IsSelected)?.Device ?? ConnectedDevices.FirstOrDefault();

    public bool HasConnectedDevices => TargetDevices.Count > 0;

    public int SelectedDeviceCount => TargetDevices.Count(d => d.IsSelected);

    public bool HasSelectedDevices => SelectedDeviceCount > 0;

    public bool CanInstallToDevice =>
        !string.IsNullOrEmpty(SavedPath) && File.Exists(SavedPath) && HasSelectedDevices && !IsDownloading && !IsInstalling;

    public bool IsSignedIn => _auth.IsAuthenticated;

    public string? AccountEmail => _auth.CurrentAccount?.Email;

    private static void RunOnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.InvokeAsync(action);
    }

    private static void RunOnUiSync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }

    private static Task RunOnUiAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }

    private void LoadDevices()
    {
        var previouslySelectedUdids = TargetDevices.Where(d => d.IsSelected).Select(d => d.Device.Udid).ToHashSet();
        TargetDevices.Clear();
        ConnectedDevices.Clear();

        foreach (var d in _devices.ConnectedDevices)
        {
            ConnectedDevices.Add(d);
            var isSel = previouslySelectedUdids.Contains(d.Udid);
            var item = new SelectableDevice(d, isSel);
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SelectableDevice.IsSelected))
                {
                    OnPropertyChanged(nameof(SelectedDeviceCount));
                    OnPropertyChanged(nameof(HasSelectedDevices));
                    OnPropertyChanged(nameof(CanInstallToDevice));
                    OnPropertyChanged(nameof(SelectedDevice));
                    InstallToDeviceCommand.NotifyCanExecuteChanged();
                }
            };
            TargetDevices.Add(item);
        }

        // Default to selecting the first device if none was selected
        if (TargetDevices.Count > 0 && !TargetDevices.Any(d => d.IsSelected))
        {
            TargetDevices[0].IsSelected = true;
        }

        OnPropertyChanged(nameof(HasConnectedDevices));
        OnPropertyChanged(nameof(SelectedDeviceCount));
        OnPropertyChanged(nameof(HasSelectedDevices));
        OnPropertyChanged(nameof(CanInstallToDevice));
        OnPropertyChanged(nameof(SelectedDevice));
        InstallToDeviceCommand.NotifyCanExecuteChanged();

        foreach (var item in DownloadQueue)
        {
            item.UpdateDevices(_devices.ConnectedDevices);
        }
    }

    /// <summary>
    /// Refreshes the sign-in dependent parts of the UI. This viewmodel is a singleton,
    /// so the user may well have signed in on another screen since it was constructed
    /// and the cached values would otherwise be stale.
    /// </summary>
    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountEmail));
        LoadDevices();
        OnAuthAccountChanged();
    }

    // ---- Commands ----

    [RelayCommand]
    private void GoBack()
    {
        // Leaving the screen keeps downloads running safely in the background.
        _navigator?.GoBack();
    }

    /// <summary>
    /// Straight to the device list. Leaves running downloads in the background.
    /// </summary>
    [RelayCommand]
    private void GoHome()
    {
        _navigator?.GoHome();
    }

    [RelayCommand]
    private void SignIn() => _navigator?.GoTo(Page.Login);

    [RelayCommand]
    private void BrowseFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Get("L.Dialog.PickFolderTitle"),
            // Reopen where they last saved. Only set it when the folder still exists —
            // pointing at a deleted path makes the dialog open somewhere arbitrary.
            InitialDirectory = Directory.Exists(DestinationFolder) ? DestinationFolder : "",
        };

        if (dialog.ShowDialog() != true) return;

        DestinationFolder = dialog.FolderName;
        _settings.Current.LastDirectDownloadFolder = DestinationFolder;
        _settings.Save();
        ErrorText = null;
    }

    [RelayCommand]
    private void OpenFolder()
    {
        // Select the file inside Explorer rather than just opening the folder, so the
        // user sees exactly which file was produced.
        try
        {
            if (!string.IsNullOrEmpty(SavedPath) && File.Exists(SavedPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{SavedPath}\"") { UseShellExecute = true });
            else if (Directory.Exists(DestinationFolder))
                Process.Start(new ProcessStartInfo(DestinationFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not open the destination folder: {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves what the user typed — a bundle id, a numeric App Store id, or a store
    /// link pasted from the browser or Share sheet — to a real App Store entry. Kept
    /// separate from the download so the user can confirm they got the app they meant
    /// before spending bandwidth: a typo is otherwise indistinguishable from a missing app.
    /// </summary>
    [RelayCommand]
    private async Task LookupAsync()
    {
        var query = AppQueryParser.Parse(BundleId);
        if (!query.IsValid)
        {
            ErrorText = Loc.Get("L.Direct.NeedQuery");
            return;
        }

        IsLookingUp = true;
        ErrorText = null;
        StatusText = Str("L.Direct.Searching");
        FoundApp = null;
        FoundIconUrl = null;
        FoundIconImage = null;
        IsInCatalog = false;
        SavedPath = null;

        try
        {
            var results = await _catalog.FindAsync(query).ConfigureAwait(true);
            var app = results.FirstOrDefault();

            if (app is null)
            {
                StatusText = null;
                ErrorText = Str("L.Direct.NotFound");
                return;
            }

            // A provisional entry may still be an app sitting on a phone plugged into this
            // machine, which knows its real name and holds its artwork. That is the only
            // remaining source once the store has declined to answer, and it is the source
            // that covers the apps most worth rescuing.
            if (app.IsProvisional)
            {
                var fromDevice = await TryResolveFromDeviceAsync(app).ConfigureAwait(true);
                if (fromDevice is not null)
                {
                    app = fromDevice.Value.Entry;
                    FoundIconImage = fromDevice.Value.Icon;
                }

                // Still nameless: no store listing and no phone that has it. The .ipa libraries
                // already scanned on this machine are consulted last, and for a delisted app
                // with nothing plugged in they are the only source left - which is exactly the
                // case where the page used to show nothing but the number that was typed.
                if (app.IsProvisional && !app.HasLocalMetadata)
                {
                    var fromLibrary = TryResolveFromLibraries(app);
                    if (fromLibrary is not null)
                    {
                        app = fromLibrary.Value.Entry;
                        FoundIconImage ??= fromLibrary.Value.Icon;
                    }
                }
            }

            FoundApp = app;
            FoundIconUrl = app.IconUrl;
            IsInCatalog = _catalog.IsInCatalog(app.AppStoreId);

            // A provisional entry means the public catalog does not list this app, so there is
            // no name, size or version to show — only the identifier the user typed. Saying so
            // explains the bare panel instead of letting it look like a half-failed lookup.
            //
            // Both kinds of identifier get the same message. A previous version singled out
            // bundle ids as near-hopeless, on the theory that ipatool has to resolve them
            // through this very catalog; downloads by bundle id demonstrably keep working, so
            // that warning only talked users out of the one route that still fetches delisted
            // apps. Neither case is predicted here — the store is left to answer.
            //
            // Two wordings, because the old single one claimed the name could not be shown —
            // which now sits directly above the name whenever it was recovered locally, and
            // reads as the screen contradicting itself.
            StatusText = app switch
            {
                { IsProvisional: false } => null,
                { HasLocalMetadata: true } => Str("L.Direct.UnlistedKnown"),
                _ => Str("L.Direct.Unlisted"),
            };

            AppLog.Info(app.IsProvisional
                ? $"Direct download: '{BundleId.Trim()}' is not in the public catalog; will try the store directly"
                : $"Direct download: found '{app.Name}' ({app.BundleId}) id={app.AppStoreId}");
        }
        catch (Exception ex)
        {
            StatusText = null;
            ErrorText = Loc.Get("L.Direct.LookupFailed");
            AppLog.Warn($"Direct download lookup failed: {ex.Message}");
        }
        finally
        {
            IsLookingUp = false;
        }
    }

    /// <summary>
    /// Saves the found app into the catalog so it can be installed later from the app
    /// list without looking it up again. The bundled list is an embedded resource, so
    /// the entry goes to the user catalog file alongside it.
    /// </summary>
    [RelayCommand]
    private async Task AddToCatalogAsync()
    {
        var app = FoundApp;
        if (app is null) return;

        ErrorText = null;
        try
        {
            var added = await _catalog.AddToUserCatalogAsync(app).ConfigureAwait(true);

            // Either way the app is now in the catalog, which is what the flag means.
            IsInCatalog = true;
            StatusText = added
                ? Loc.Format("L.Direct.AddedToCatalog", app.Name)
                : Loc.Get("L.Direct.AlreadyInCatalog");

            if (added) AppLog.Info($"Added to catalog: '{app.Name}' id={app.AppStoreId}");
        }
        catch (Exception ex)
        {
            StatusText = null;
            ErrorText = Loc.Get("L.Direct.AddFailed");
            AppLog.Warn($"Add to catalog failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task PurchaseAsync()
    {
        if (FoundApp is null)
        {
            await LookupAsync().ConfigureAwait(true);
            if (FoundApp is null) return;
        }

        if (!_auth.IsAuthenticated)
        {
            ErrorText = Str("L.Direct.NeedLogin");
            return;
        }

        IsPurchasing = true;
        ErrorText = null;
        StatusText = Loc.Get("L.Direct.Purchasing");

        try
        {
            var (success, error, sessionExpired) = await _download.PurchaseAsync(
                FoundApp.AppStoreId,
                FoundApp.BundleId,
                CancellationToken.None).ConfigureAwait(true);

            if (sessionExpired)
            {
                ErrorText = Loc.Get("L.Error.SessionExpired");
                _auth.InvalidateSession();
                OnPropertyChanged(nameof(IsSignedIn));
                OnPropertyChanged(nameof(AccountEmail));
                _navigator?.GoTo(Page.Login);
                return;
            }

            if (success)
            {
                StatusText = string.Format(Loc.Get("L.Direct.PurchaseSuccess"), FoundApp.Name);
                AppLog.Info($"Purchase successful for {FoundApp.Name} ({FoundApp.BundleId})");
                _settings.MarkOwned(FoundApp.AppStoreId);
                _purchasesLoadedForEmail = null;
                _allPurchasesIncludesHistory = false;
                if (IsPurchasesOpen)
                {
                    _ = LoadPurchasesAsync(PurchasesFilter == PurchaseTimeFilter.All, forceRefresh: true);
                }
                if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
                {
                    shell.ShowToast(Loc.Get("L.Direct.Purchase"), StatusText, "✓");
                }
            }
            else
            {
                ErrorText = error ?? Loc.Get("L.Direct.PurchaseFailed");
                AppLog.Warn($"Purchase failed for {FoundApp.Name}: {error}");
            }
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsPurchasing = false;
        }
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (FoundApp is null || !IsFoundAppMatchingQuery())
        {
            // Let the button work as "find and download" when the user typed something and
            // pressed Download without pressing Find first, or changed the typed identifier.
            await LookupAsync().ConfigureAwait(true);
            if (FoundApp is null) return;
        }

        if (!_auth.IsAuthenticated)
        {
            ErrorText = Str("L.Direct.NeedLogin");
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationFolder))
        {
            ErrorText = Str("L.Direct.NeedFolder");
            return;
        }

        var fileNameOverride = string.IsNullOrWhiteSpace(FileName) ? null : $"{FileName}.ipa";
        EnqueueDownload(FoundApp, FoundIconUrl, FoundIconImage, fileNameOverride);
    }

    private void EnqueueDownload(AppEntry app, string? iconUrl, ImageSource? iconImage, string? fileNameOverride)
    {
        // Check if this exact app is already actively downloading or waiting in queue
        bool isAlreadyQueuedOrActive = false;
        RunOnUiSync(() =>
        {
            isAlreadyQueuedOrActive = DownloadQueue.Any(q =>
                (q.IsQueued || q.IsActive) &&
                ((!string.IsNullOrEmpty(app.BundleId) && string.Equals(q.BundleId, app.BundleId, StringComparison.OrdinalIgnoreCase))
                 || (app.AppStoreId > 0 && q.App.AppStoreId == app.AppStoreId)));
        });

        if (isAlreadyQueuedOrActive)
        {
            StatusText = Loc.Format("L.Direct.Queue.AlreadyInQueue", app.Name);
            return;
        }

        var folder = DestinationFolder;
        var queueItem = new DirectDownloadQueueItem(
            app,
            folder,
            fileNameOverride,
            iconUrl,
            iconImage,
            _install,
            _operations,
            onRemove: RemoveFromQueue,
            onRetry: RetryQueueItem,
            onStateChanged: _ => RunOnUi(UpdateQueueMetrics));

        RunOnUi(() =>
        {
            // Remove previous finished, failed or cancelled cards for the same app to keep the queue clean
            var existingFinishedList = DownloadQueue.Where(q =>
                (q.IsDone || q.IsFailed || q.IsCancelled) &&
                ((!string.IsNullOrEmpty(app.BundleId) && string.Equals(q.BundleId, app.BundleId, StringComparison.OrdinalIgnoreCase))
                 || (app.AppStoreId > 0 && q.App.AppStoreId == app.AppStoreId))).ToList();

            foreach (var existing in existingFinishedList)
            {
                DownloadQueue.Remove(existing);
            }

            queueItem.UpdateDevices(_devices.ConnectedDevices);
            // Insert at index 0 so new downloads are immediately visible at the top without scrolling
            DownloadQueue.Insert(0, queueItem);
            UpdateQueueMetrics();
        });

        StatusText = Loc.Format("L.Direct.Queue.Added", app.Name);
        ErrorText = null;

        _queueSignal.Release();
        _ = ProcessQueueLoopAsync();
    }

    private async Task ProcessQueueLoopAsync()
    {
        if (!await _queueGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (!_settings.Current.FastInstallFormat)
            {
                while (true)
                {
                    DirectDownloadQueueItem? nextItem = null;
                    await RunOnUiAsync(() =>
                    {
                        // Pick oldest queued item to preserve FIFO download execution order
                        nextItem = DownloadQueue.LastOrDefault(x => x.State == DirectQueueState.Queued);
                    }).ConfigureAwait(false);

                    if (nextItem is null)
                    {
                        break;
                    }

                    await RunDownloadQueueItemAsync(nextItem).ConfigureAwait(false);
                    await RunOnUiAsync(UpdateQueueMetrics).ConfigureAwait(false);
                }
            }
            else
            {
                // Fast mode: dispatch queued items concurrently up to global DownloadThrottle.Limit.
                var inFlight = new List<Task>();
                while (true)
                {
                    while (_queueSignal.Wait(0)) { }
                    inFlight.RemoveAll(t => t.IsCompleted);

                    DirectDownloadQueueItem? nextItem = null;
                    if (inFlight.Count < Math.Max(1, _throttle.Limit))
                    {
                        await RunOnUiAsync(() =>
                        {
                            nextItem = DownloadQueue.LastOrDefault(x => x.State == DirectQueueState.Queued);
                            if (nextItem is not null)
                                nextItem.State = DirectQueueState.Connecting;
                        }).ConfigureAwait(false);
                    }

                    if (nextItem is not null)
                    {
                        var itemToRun = nextItem;
                        var task = Task.Run(async () =>
                        {
                            using var slot = await _throttle.AcquireAsync(CancellationToken.None).ConfigureAwait(false);
                            await RunDownloadQueueItemAsync(itemToRun).ConfigureAwait(false);
                            await RunOnUiAsync(UpdateQueueMetrics).ConfigureAwait(false);
                        });
                        inFlight.Add(task);
                        continue;
                    }

                    if (inFlight.Count == 0)
                        break;

                    using var wakeCts = new CancellationTokenSource();
                    var waitSignal = _queueSignal.WaitAsync(wakeCts.Token);
                    var anyFinished = Task.WhenAny(inFlight);
                    await Task.WhenAny(anyFinished, waitSignal).ConfigureAwait(false);
                    wakeCts.Cancel();
                    try { await waitSignal.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }
        }
        finally
        {
            _queueGate.Release();
            RunOnUi(UpdateQueueMetrics);
        }
    }

    private async Task RunDownloadQueueItemAsync(DirectDownloadQueueItem item)
    {
        if (item.State == DirectQueueState.Cancelled)
        {
            return;
        }

        Operation operation = null!;
        await RunOnUiAsync(() =>
        {
            item.Cts = new CancellationTokenSource();
            item.State = DirectQueueState.Connecting;
            item.IsIndeterminate = true;
            item.Progress = 0;
            item.StatusText = Loc.Get("L.Direct.Connecting");
            item.ErrorText = null;

            operation = _operations.Start(new Operation(
                OperationKind.Download,
                Page.DirectDownload,
                Loc.Get("L.Ops.Kind.Download"),
                item.Name,
                cancel: () => item.CancelCommand.Execute(null)));
            item.BackgroundOperation = operation;
        }).ConfigureAwait(false);

        var progress = new System.Progress<DownloadProgress>(p => RunOnUi(() =>
        {
            item.Progress = p.Percent;
            item.IsIndeterminate = p.Connecting || p.Finalizing || (p.Percent <= 0 && p.TotalBytes <= 0);

            if (p.Connecting)
            {
                item.State = DirectQueueState.Connecting;
                var seconds = (int)p.Elapsed.TotalSeconds;
                item.StatusText = seconds >= 2
                    ? Loc.Format("L.Queue.Status.ConnectingElapsed", seconds)
                    : Loc.Get("L.Queue.Status.Connecting");
                item.SpeedText = "";
                item.SizeInfoText = "";
                item.RemainingText = "";
            }
            else if (p.Finalizing)
            {
                item.State = DirectQueueState.Finalizing;
                item.StatusText = Loc.Format("L.Queue.Status.Finalizing", FormatBytes(p.DownloadedBytes));
                item.SizeInfoText = FormatBytes(p.DownloadedBytes);
                item.SpeedText = "";
                item.RemainingText = "";
            }
            else
            {
                item.State = DirectQueueState.Transferring;
                var speed = p.SpeedBps > 0 ? $"{FormatBytes((long)p.SpeedBps)}{Loc.Get("L.Unit.PerSecond")}" : "";
                item.SpeedText = speed;

                if (p.TotalBytes > 0)
                {
                    item.SizeInfoText = $"{FormatBytes(p.DownloadedBytes)} / {FormatBytes(p.TotalBytes)}";
                    item.StatusText = $"{p.Percent:0.0}% · {item.SizeInfoText}";
                    if (p.SpeedBps > 1024)
                    {
                        var remainingBytes = Math.Max(0, p.TotalBytes - p.DownloadedBytes);
                        var remSeconds = remainingBytes / p.SpeedBps;
                        if (remSeconds > 0 && remSeconds < 86400)
                        {
                            var ts = TimeSpan.FromSeconds(remSeconds);
                            var remStr = ts.TotalHours >= 1
                                ? $"{(int)ts.TotalHours}h {ts.Minutes}m"
                                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
                            item.RemainingText = Loc.Format("L.Direct.Queue.Remaining", remStr);
                        }
                        else
                        {
                            item.RemainingText = "";
                        }
                    }
                }
                else
                {
                    item.SizeInfoText = FormatBytes(p.DownloadedBytes);
                    item.StatusText = Loc.Format("L.Queue.Status.Downloaded", item.SizeInfoText);
                    item.RemainingText = "";
                }
            }

            operation.Progress = item.Progress;
            operation.Detail = item.StatusText;
        }));

        try
        {
            var result = await _download.DownloadAsync(
                item.App,
                autoPurchase: true,
                progress,
                destinationFolder: item.DestinationFolder,
                ct: item.Cts!.Token,
                fileNameOverride: item.FileNameOverride).ConfigureAwait(false);

            if (result.Success && result.IpaPath is not null)
            {
                var effectiveAppStoreId = item.App.AppStoreId > 0
                    ? item.App.AppStoreId
                    : (result.ResolvedAppStoreId ?? 0);

                // Auto-enrich catalog and icons directly from the downloaded IPA archive
                AppEntry? enriched = null;
                try
                {
                    enriched = await _catalog.EnrichFromIpaAsync(result.IpaPath, effectiveAppStoreId, item.Cts!.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Failed to enrich catalog from IPA '{result.IpaPath}': {ex.Message}");
                }

                RunOnUi(() =>
                {
                    if (enriched is not null)
                    {
                        item.RefreshFromEnrichedApp(enriched);
                        if (FoundApp is not null && (FoundApp.AppStoreId == enriched.AppStoreId ||
                            (!string.IsNullOrEmpty(FoundApp.BundleId) && FoundApp.BundleId == enriched.BundleId)))
                        {
                            FoundApp = enriched;
                            IsInCatalog = true;
                        }
                    }

                    item.IpaPath = result.IpaPath;
                    item.Progress = 100;
                    item.IsIndeterminate = false;
                    item.State = DirectQueueState.Done;
                    item.StatusText = $"{Str("L.Direct.Done")} {Path.GetFileName(result.IpaPath)}";
                    item.SpeedText = "";
                    item.RemainingText = "";

                    if (FoundApp is not null && ((FoundApp.AppStoreId > 0 && FoundApp.AppStoreId == item.App.AppStoreId)
                        || (!string.IsNullOrEmpty(item.BundleId) && string.Equals(FoundApp.BundleId, item.BundleId, StringComparison.OrdinalIgnoreCase))))
                    {
                        SavedPath = result.IpaPath;
                    }
                });

                item.App.License = LicenseState.Owned;
                _settings.MarkOwned(effectiveAppStoreId);
                AppLog.Info($"Direct download queue item OK: '{item.Name}' -> {result.IpaPath}");
                operation.Finish(OperationState.Done, Path.GetFileName(result.IpaPath));

                long fileSize = 0;
                try
                {
                    if (File.Exists(result.IpaPath))
                        fileSize = new FileInfo(result.IpaPath).Length;
                }
                catch { }
                _stats.RecordIpaDownload(item.Name, item.BundleId ?? "", fileSize);
            }
            else
            {
                RunOnUi(() =>
                {
                    item.State = DirectQueueState.Failed;
                    item.IsIndeterminate = false;
                    item.ErrorText = result.SessionExpired
                        ? Str("L.Direct.NeedLogin")
                        : result.Error ?? Loc.Get("L.Error.DownloadFailed");
                    item.StatusText = item.ErrorText;
                });
                operation.Finish(OperationState.Failed, item.ErrorText);

                if (!string.IsNullOrWhiteSpace(result.Detail))
                    AppLog.Warn($"Direct download queue item '{item.Name}' failed: {result.Detail}");

                if (result.SessionExpired)
                {
                    _auth.InvalidateSession();
                    RunOnUi(() =>
                    {
                        OnPropertyChanged(nameof(IsSignedIn));
                        _navigator?.GoTo(Page.Login);
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                item.State = DirectQueueState.Cancelled;
                item.IsIndeterminate = false;
                item.StatusText = Loc.Get("L.Direct.Queue.Cancelled");
                item.SpeedText = "";
                item.RemainingText = "";
            });
            operation.Finish(OperationState.Cancelled);
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                item.State = DirectQueueState.Failed;
                item.IsIndeterminate = false;
                item.ErrorText = Loc.Get("L.Error.Unknown");
                item.StatusText = item.ErrorText;
            });
            AppLog.Error($"Direct download queue item '{item.Name}' threw.", ex);
            operation.Finish(OperationState.Failed, ex.Message);
        }
        finally
        {
            item.BackgroundOperation = null;
            item.Cts?.Dispose();
            item.Cts = null;
        }
    }

    private void RemoveFromQueue(DirectDownloadQueueItem item)
    {
        RunOnUi(() =>
        {
            DownloadQueue.Remove(item);
            UpdateQueueMetrics();
        });
    }

    private void RetryQueueItem(DirectDownloadQueueItem item)
    {
        RunOnUi(() =>
        {
            item.State = DirectQueueState.Queued;
            item.Progress = 0;
            item.ErrorText = null;
            item.StatusText = Loc.Get("L.Direct.Queue.Waiting");
            item.SpeedText = "";
            item.RemainingText = "";
            DownloadQueue.Remove(item);
            DownloadQueue.Insert(0, item);
            UpdateQueueMetrics();
            _queueSignal.Release();
            _ = ProcessQueueLoopAsync();
        });
    }

    [RelayCommand]
    private void ClearFinishedQueue()
    {
        RunOnUi(() =>
        {
            var finished = DownloadQueue.Where(x => x.IsDone || x.IsCancelled || x.IsFailed).ToList();
            foreach (var f in finished)
            {
                DownloadQueue.Remove(f);
            }
            UpdateQueueMetrics();
        });
    }

    private void UpdateQueueMetrics()
    {
        HasQueue = DownloadQueue.Count > 0;
        ActiveQueueCount = DownloadQueue.Count(q => q.IsActive || q.IsQueued);
        CompletedQueueCount = DownloadQueue.Count(q => q.IsDone);

        if (DownloadQueue.Count == 0)
        {
            QueueSummaryText = "";
        }
        else if (ActiveQueueCount > 0)
        {
            QueueSummaryText = Loc.Format("L.Direct.Queue.ActiveSummary", ActiveQueueCount, DownloadQueue.Count);
        }
        else
        {
            QueueSummaryText = Loc.Format("L.Direct.Queue.CompletedSummary", CompletedQueueCount, DownloadQueue.Count);
        }

        SyncPurchaseQueueFlags();
    }

    [RelayCommand]
    private void CancelDownload()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private void CancelInstall()
    {
        try { _installCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private void ToggleDevicePicker()
    {
        IsDevicePickerOpen = !IsDevicePickerOpen;
    }

    [RelayCommand]
    private void CloseDevicePicker()
    {
        IsDevicePickerOpen = false;
    }

    [RelayCommand]
    private void ToggleDevice(SelectableDevice? item)
    {
        if (item is null) return;
        item.IsSelected = !item.IsSelected;
    }

    [RelayCommand(CanExecute = nameof(CanInstallToDevice))]
    private async Task InstallToDeviceAsync()
    {
        var targets = TargetDevices.Where(d => d.IsSelected).Select(d => d.Device).ToList();
        if (targets.Count == 0 || string.IsNullOrEmpty(SavedPath) || !File.Exists(SavedPath))
            return;

        var appName = FoundApp?.Name ?? Path.GetFileNameWithoutExtension(SavedPath);

        var installCts = new CancellationTokenSource();
        _installCts = installCts;
        IsInstalling = true;
        InstallProgress = 0;
        ErrorText = null;
        StatusText = Loc.Get("L.Direct.Installing");

        var targetNames = string.Join(", ", targets.Select(t => t.Name));
        var operation = _operations.Start(new Operation(
            OperationKind.Install,
            Page.DirectDownload,
            Loc.Get("L.Ops.Kind.Install"),
            $"{appName} → {targetNames}",
            cancel: () => { try { installCts.Cancel(); } catch (ObjectDisposedException) { } }));

        try
        {
            int total = targets.Count;
            int successful = 0;
            int completed = 0;
            string? lastError = null;
            var perDevicePercent = new double[total];

            var installTasks = targets.Select(async (targetDevice, index) =>
            {
                installCts.Token.ThrowIfCancellationRequested();

                var prefix = total > 1 ? $"{targetDevice.Name}: " : "";

                var progress = new System.Progress<InstallProgress>(p =>
                {
                    perDevicePercent[index] = Math.Clamp(p.Percent, 0, 100);
                    double sum = 0;
                    for (int i = 0; i < perDevicePercent.Length; i++) sum += perDevicePercent[i];
                    InstallProgress = sum / total;

                    StatusText = total > 1
                        ? $"[{Volatile.Read(ref completed)}/{total}] {prefix}{(p.Percent > 0 ? $"{p.Status}: {p.Percent:0}%" : p.Status)}"
                        : (p.Percent > 0 ? $"{p.Status}: {p.Percent:0}%" : p.Status);

                    operation.Progress = InstallProgress;
                    operation.Detail = StatusText ?? "";
                });

                InstallResult result;
                try
                {
                    result = await _install.InstallAsync(
                        udid: targetDevice.Udid,
                        ipaPath: SavedPath,
                        progress: progress,
                        ct: installCts.Token,
                        deviceAppleId: targetDevice.AppleId,
                        bundleId: FoundApp?.BundleId,
                        allowAccountMismatch: true).ConfigureAwait(false);
                }
                finally
                {
                    _install.ReleaseAfcSession(targetDevice.Udid);
                }

                Interlocked.Increment(ref completed);
                if (result.Success)
                {
                    Interlocked.Increment(ref successful);
                }
                else
                {
                    Volatile.Write(ref lastError, result.Error);
                    AppLog.Warn($"Direct install to device '{targetDevice.Name}' failed: {result.Error}");
                }
            }).ToArray();

            await Task.WhenAll(installTasks).ConfigureAwait(true);

            if (successful == total)
            {
                InstallProgress = 100;
                StatusText = total == 1
                    ? Loc.Format("L.Direct.InstallSuccess", targets[0].Name)
                    : Loc.Format("L.Direct.InstallSuccessMulti", total);
                operation.Finish(OperationState.Done, StatusText);
                IsDevicePickerOpen = false;
            }
            else if (successful > 0)
            {
                StatusText = Loc.Format("L.Direct.InstallPartial", successful, total);
                operation.Finish(OperationState.Done, StatusText);
            }
            else
            {
                ErrorText = lastError ?? Loc.Get("L.Direct.InstallFailed");
                StatusText = null;
                operation.Finish(OperationState.Failed, ErrorText);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = null;
            InstallProgress = 0;
            operation.Finish(OperationState.Cancelled);
        }
        catch (Exception ex)
        {
            StatusText = null;
            ErrorText = Loc.Get("L.Direct.InstallFailed");
            AppLog.Error("Direct install to device threw.", ex);
            operation.Finish(OperationState.Failed, ex.Message);
        }
        finally
        {
            IsInstalling = false;
            if (ReferenceEquals(_installCts, installCts))
                _installCts = null;
            installCts.Dispose();
        }
    }

    // ---- Alternative route: iTunes 12.6.5.3 ----

    /// <summary>
    /// Explains the state of the iTunes route on this machine: not installed, installed but too
    /// new to have an App Store, or ready. Shown next to the button so its refusal to work is
    /// never a mystery.
    /// </summary>
    [ObservableProperty]
    private string? _itunesHint;

    /// <summary>True while the library is being watched for a file iTunes is writing.</summary>
    [ObservableProperty]
    private bool _isItunesRunning;

    /// <summary>
    /// Downloads through iTunes instead of ipatool.
    ///
    /// Apple changed the authentication endpoint ipatool signs into, which is why the normal
    /// route started failing. iTunes 12.6.5.3 has its own store session that still works and
    /// still contains the App Store tab, so it can fetch an app the normal route cannot.
    ///
    /// The sequence is the one described on 4PDA, automated as far as it safely can be: snapshot
    /// the iTunes library, open the app's store page inside iTunes with an itmss:// link, let the
    /// user press Download there, then wait for the new .ipa and copy it into the chosen folder.
    /// The click stays with the user on purpose — iTunes performs its own account and licence
    /// checks, and driving its UI from outside would break the moment Apple moves a button.
    /// </summary>
    [RelayCommand]
    private async Task DownloadViaItunesAsync()
    {
        ItunesHint = null;

        if (FoundApp is null)
        {
            // Same courtesy as the main button: find first if they typed and went straight here.
            await LookupAsync().ConfigureAwait(true);
            if (FoundApp is null) return;
        }

        // iTunes is driven by store id: an itmss:// link needs the numeric id, and a bundle id
        // cannot be turned into one without the very catalog that failed to list the app.
        if (FoundApp.AppStoreId <= 0)
        {
            ItunesHint = Str("L.Itunes.NeedStoreId");
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationFolder))
        {
            ErrorText = Str("L.Direct.NeedFolder");
            return;
        }

        var installation = _itunes.Detect();
        if (installation is null)
        {
            ItunesHint = Str("L.Itunes.NotFound");
            return;
        }

        if (!installation.SupportsAppStore)
        {
            ItunesHint = Loc.Format("L.Itunes.TooNew", installation.Version.ToString());
            return;
        }

        _cts = new CancellationTokenSource();
        IsItunesRunning = true;
        ErrorText = null;
        SavedPath = null;
        Progress = 0;
        IsDownloading = true;
        StatusText = Str("L.Itunes.Opening");

        var operation = _operations.Start(new Operation(
            OperationKind.Download,
            Page.DirectDownload,
            Loc.Get("L.Itunes.OpKind"),
            FoundApp.Name,
            cancel: _cts.Cancel));

        try
        {
            // Snapshot first. The watcher works by difference, so anything already in the
            // library must be recorded before iTunes is allowed to add to it.
            var before = _itunes.ListLibrary(_settings.Current.ItunesLibraryFolder);

            if (!_itunes.OpenStorePage(FoundApp.AppStoreId))
            {
                ItunesHint = Str("L.Itunes.OpenFailed");
                operation.Finish(OperationState.Failed, ItunesHint);
                return;
            }

            StatusText = Str("L.Itunes.Waiting");
            operation.Detail = StatusText;

            var status = new System.Progress<string>(name =>
            {
                // No percentage is available: iTunes reports nothing to us, so the file name
                // being written is the only honest signal that something is happening.
                StatusText = Loc.Format("L.Itunes.Receiving", name);
                operation.Detail = StatusText ?? "";
            });

            var produced = await _itunes
                .WaitForNewIpaAsync(before, _settings.Current.ItunesLibraryFolder, status, _cts.Token)
                .ConfigureAwait(true);

            if (produced is null)
            {
                StatusText = null;
                ErrorText = Str("L.Itunes.Timeout");
                operation.Finish(OperationState.Failed, ErrorText);
                return;
            }

            StatusText = Str("L.Itunes.Copying");
            var saved = await _itunes
                .CopyOutAsync(produced, DestinationFolder, _cts.Token)
                .ConfigureAwait(true);

            SavedPath = saved;
            Progress = 100;
            StatusText = $"{Str("L.Direct.Done")} {Path.GetFileName(saved)}";
            operation.Finish(OperationState.Done, Path.GetFileName(saved));
            AppLog.Info($"iTunes route finished: {saved}");
        }
        catch (OperationCanceledException)
        {
            StatusText = null;
            Progress = 0;
            operation.Finish(OperationState.Cancelled);
        }
        catch (Exception ex)
        {
            StatusText = null;
            ErrorText = Loc.Get("L.Error.Unknown");
            AppLog.Error("iTunes route threw.", ex);
            operation.Finish(OperationState.Failed, ex.Message);
        }
        finally
        {
            IsItunesRunning = false;
            IsDownloading = false;

            // The iTunes route never reports phases, so these are only ever cleared
            // here — but leaving them untouched would let a phase from a previous
            // ipatool run bleed into this screen's bar.
            IsConnecting = false;
            IsFinalizing = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    // ---- Helpers ----

    /// <summary>
    /// Recovers an unlisted app's real name, bundle id, version and icon from a connected
    /// device that has it installed. Returns null when no device is attached, none of them has
    /// the app, or the device cannot be read.
    ///
    /// Worth the round trip only for a provisional entry: for anything the store described
    /// there is nothing here to add, and listing a device's apps takes seconds.
    /// </summary>
    private async Task<(AppEntry Entry, ImageSource? Icon)?> TryResolveFromDeviceAsync(AppEntry app)
    {
        var devices = _devices.ConnectedDevices.ToList();
        if (devices.Count == 0) return null;

        // Bounded so an unresponsive or sleeping device cannot hold the lookup open with no
        // way out — the button would sit spinning on a page that needs no device at all.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        foreach (var device in devices)
        {
            try
            {
                var installed = await _install
                    .GetInstalledAppsAsync(device.Udid, cts.Token)
                    .ConfigureAwait(true);

                var match = installed.FirstOrDefault(a =>
                    (app.AppStoreId > 0 && a.StoreItemId == app.AppStoreId)
                    || (!string.IsNullOrWhiteSpace(app.BundleId)
                        && string.Equals(a.BundleId, app.BundleId, StringComparison.OrdinalIgnoreCase)));

                if (match is null) continue;

                // Rebuilt rather than patched: Name and AppStoreId are init-only, which is
                // what keeps an entry from being quietly rewritten after it has been handed
                // to the downloader.
                var entry = new AppEntry
                {
                    Name = match.Name,
                    // The device's store id is used only to fill a gap. Overriding an id the
                    // user typed would download a different app from the one they asked for.
                    AppStoreId = app.AppStoreId > 0 ? app.AppStoreId : match.StoreItemId ?? 0,
                    BundleId = app.BundleId ?? match.BundleId,
                    IconUrl = app.IconUrl,
                    IconUrlLarge = app.IconUrlLarge,
                    CachedIconPath = app.CachedIconPath,
                    Developer = app.Developer,
                    LatestVersion = app.LatestVersion ?? match.Version,
                    IsProvisional = true,
                    HasLocalMetadata = true,
                };

                AppLog.Info($"Direct download: '{entry.Name}' identified from {device.Name}");

                var icons = await _install
                    .GetAppIconsAsync(device.Udid, new[] { match.BundleId }, cts.Token)
                    .ConfigureAwait(true);

                return (entry, icons.TryGetValue(match.BundleId, out var png) ? DecodeIcon(png) : null);
            }
            catch (OperationCanceledException)
            {
                // Out of time, or the page was left. Either way the identifier still stands
                // on its own and the download can proceed without a name.
                return null;
            }
            catch (Exception ex)
            {
                // Try the next device; artwork must never break a lookup.
                AppLog.Warn($"Could not read app metadata from {device.Name}: {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// Recovers an app's name, version and icon from the .ipa libraries scanned on this machine.
    /// Returns null when no library holds this bundle id.
    ///
    /// Matched by bundle id only. The libraries hold no store ids, and matching on a name would
    /// be matching on the very thing that is missing at this point.
    /// </summary>
    private (AppEntry Entry, ImageSource? Icon)? TryResolveFromLibraries(AppEntry app)
    {
        // No bundle id required: an app entered as a bare store number has none, and matching on
        // that number is exactly what is needed here.
        if (string.IsNullOrWhiteSpace(app.BundleId) && app.AppStoreId <= 0) return null;

        IpaCatalogItem? match;
        try
        {
            match = _ipaCatalogs.FindLocal(app.BundleId, app.AppStoreId);
        }
        catch (Exception ex)
        {
            // The libraries are a courtesy here, exactly as the bundled catalog is: a lookup
            // must not fail because a library file is unreadable.
            AppLog.Warn($"Could not search local libraries: {ex.Message}");
            return null;
        }

        if (match is null || string.IsNullOrWhiteSpace(match.Name)) return null;

        AppLog.Info($"Direct download: '{match.Name}' identified from a local library");

        // Rebuilt rather than patched, for the same reason as the device path: Name and
        // AppStoreId are init-only so a downloader can never be handed a rewritten entry.
        var entry = new AppEntry
        {
            Name = match.Name,
            AppStoreId = app.AppStoreId,
            // Filled in from the archive when the query was a bare number: the bundle id is
            // shown under the name, and the archive is the only thing that knows it here.
            BundleId = string.IsNullOrWhiteSpace(app.BundleId)
                ? (string.IsNullOrWhiteSpace(match.BundleId) ? app.BundleId : match.BundleId)
                : app.BundleId,
            IconUrl = app.IconUrl,
            IconUrlLarge = app.IconUrlLarge,
            CachedIconPath = app.CachedIconPath,
            Developer = app.Developer,
            LatestVersion = app.LatestVersion ?? match.Version,
            IsProvisional = true,
            HasLocalMetadata = true,
        };

        return (entry, LoadIconFile(match.IconPath));
    }

    /// <summary>Loads an icon a library scan extracted to disk, or null if unreadable.</summary>
    // ---- Purchases side panel ----

    private readonly List<PurchasedApp> _allPurchasedApps = new();
    private readonly Dictionary<long, PurchasedAppViewModel> _purchaseVmById = new();
    private System.Windows.Threading.DispatcherTimer? _purchaseSearchDebounceTimer;
    private string? _purchasesLoadedForEmail;
    private bool _allPurchasesIncludesHistory;
    private PurchaseTimeFilter _previousFilterBeforeAllLoad = PurchaseTimeFilter.NinetyDays;
    private CancellationTokenSource? _purchasesCts;

    [ObservableProperty]
    private ObservableCollection<PurchasedAppViewModel> _visiblePurchases = new();

    [ObservableProperty]
    private bool _isPurchasesOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterDay))]
    [NotifyPropertyChangedFor(nameof(IsFilter90Days))]
    [NotifyPropertyChangedFor(nameof(IsFilterAll))]
    private PurchaseTimeFilter _purchasesFilter = PurchaseTimeFilter.NinetyDays;

    public bool IsFilterDay => PurchasesFilter == PurchaseTimeFilter.Day;
    public bool IsFilter90Days => PurchasesFilter == PurchaseTimeFilter.NinetyDays;
    public bool IsFilterAll => PurchasesFilter == PurchaseTimeFilter.All;

    [ObservableProperty]
    private string _purchaseSearchText = "";

    partial void OnPurchaseSearchTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            _purchaseSearchDebounceTimer?.Stop();
            ApplyPurchasesFilter();
            return;
        }

        if (_purchaseSearchDebounceTimer is null)
        {
            _purchaseSearchDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _purchaseSearchDebounceTimer.Tick += (_, _) =>
            {
                _purchaseSearchDebounceTimer?.Stop();
                ApplyPurchasesFilter();
            };
        }

        _purchaseSearchDebounceTimer.Stop();
        _purchaseSearchDebounceTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _purchasesElapsedTimer;
    private Stopwatch? _purchasesLoadStopwatch;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PurchasesLoadingText))]
    [NotifyPropertyChangedFor(nameof(PurchasesLoadingTitle))]
    [NotifyPropertyChangedFor(nameof(PurchasesLoadingHintText))]
    private bool _isLoadingPurchases;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PurchasesLoadingText))]
    [NotifyPropertyChangedFor(nameof(PurchasesLoadingTitle))]
    [NotifyPropertyChangedFor(nameof(PurchasesLoadingHintText))]
    private bool _isLoadingAllHistory;

    [ObservableProperty]
    private double _purchasesLoadProgress;

    [ObservableProperty]
    private bool _isPurchasesLoadIndeterminate = true;

    [ObservableProperty]
    private string _purchasesLoadDetail = "";

    [ObservableProperty]
    private string _purchasesLoadElapsedText = "";

    [ObservableProperty]
    private string _purchasesLoadFoundText = "";

    [ObservableProperty]
    private string _purchasesLoadPercentText = "";

    public string PurchasesLoadingTitle => IsLoadingAllHistory
        ? Loc.Get("L.Direct.Purchases.LoadingAllTitle")
        : Loc.Get("L.Direct.Purchases.LoadingTitle");

    public string PurchasesLoadingHintText => IsLoadingAllHistory
        ? Loc.Get("L.Direct.Purchases.LoadingHint")
        : Loc.Get("L.Direct.Purchases.LoadingWindowHint");

    public string PurchasesLoadingText => !string.IsNullOrWhiteSpace(PurchasesLoadDetail)
        ? PurchasesLoadDetail
        : IsLoadingAllHistory
            ? Loc.Get("L.Direct.Purchases.LoadingAll")
            : Loc.Get("L.Direct.Purchases.Loading");

    private void StartPurchasesElapsedTimer()
    {
        _purchasesLoadStopwatch = Stopwatch.StartNew();
        PurchasesLoadElapsedText = Loc.Format("L.Direct.Purchases.LoadingElapsed", "0:00");
        RunOnUi(() =>
        {
            _purchasesElapsedTimer ??= new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _purchasesElapsedTimer.Tick -= OnPurchasesElapsedTick;
            _purchasesElapsedTimer.Tick += OnPurchasesElapsedTick;
            _purchasesElapsedTimer.Start();
        });
    }

    private void StopPurchasesElapsedTimer()
    {
        _purchasesLoadStopwatch?.Stop();
        RunOnUi(() => _purchasesElapsedTimer?.Stop());
    }

    private void OnPurchasesElapsedTick(object? sender, EventArgs e)
    {
        if (!IsLoadingPurchases || _purchasesLoadStopwatch is null)
        {
            _purchasesElapsedTimer?.Stop();
            return;
        }
        var elapsed = _purchasesLoadStopwatch.Elapsed;
        var formatted = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
            : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
        PurchasesLoadElapsedText = Loc.Format("L.Direct.Purchases.LoadingElapsed", formatted);
    }

    [ObservableProperty]
    private string? _purchasesError;

    [ObservableProperty]
    private bool _hasNoPurchases;

    [ObservableProperty]
    private string _purchasesSummaryText = "";

    [ObservableProperty]
    private string _purchasesEmptyTitle = Loc.Get("L.Direct.Purchases.EmptyTitle");

    [ObservableProperty]
    private string _purchasesEmptyHint = Loc.Get("L.Direct.Purchases.EmptyHint");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMultiSelectActive))]
    [NotifyPropertyChangedFor(nameof(DownloadSelectedPurchasesLabel))]
    private int _selectedPurchasesCount;

    public bool IsMultiSelectActive => SelectedPurchasesCount > 0;

    public string DownloadSelectedPurchasesLabel =>
        Loc.Format("L.Direct.Purchases.DownloadSelected", SelectedPurchasesCount);

    private void OnAuthAccountChanged()
    {
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountEmail));

        var currentEmail = _auth.CurrentAccount?.Email;
        if (!_auth.IsAuthenticated || !string.Equals(_purchasesLoadedForEmail, currentEmail, StringComparison.OrdinalIgnoreCase))
        {
            _purchasesCts?.Cancel();
            StopPurchasesElapsedTimer();
            _purchasesLoadedForEmail = null;
            _allPurchasesIncludesHistory = false;
            _allPurchasedApps.Clear();
            _purchaseVmById.Clear();
            VisiblePurchases = new ObservableCollection<PurchasedAppViewModel>();
            IsLoadingPurchases = false;
            IsLoadingAllHistory = false;
            PurchasesError = null;
            PurchasesSummaryText = "";
            HasNoPurchases = false;

            if (IsPurchasesOpen && _auth.IsAuthenticated)
            {
                _ = LoadPurchasesAsync(PurchasesFilter == PurchaseTimeFilter.All, forceRefresh: false);
            }
        }
    }

    [RelayCommand]
    private void TogglePurchases()
    {
        IsPurchasesOpen = !IsPurchasesOpen;
        if (!IsPurchasesOpen) return;

        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountEmail));
        if (_auth.IsAuthenticated)
        {
            _ = LoadPurchasesAsync(PurchasesFilter == PurchaseTimeFilter.All, forceRefresh: false);
        }
    }

    [RelayCommand]
    private void ClosePurchases()
    {
        IsPurchasesOpen = false;
    }

    [RelayCommand]
    private Task RefreshPurchasesAsync()
    {
        if (!_auth.IsAuthenticated)
        {
            PurchasesError = null;
            return Task.CompletedTask;
        }
        return LoadPurchasesAsync(PurchasesFilter == PurchaseTimeFilter.All, forceRefresh: true);
    }

    [RelayCommand]
    private Task SetPurchasesFilterAsync(string? filterKey)
    {
        var next = filterKey switch
        {
            "day" => PurchaseTimeFilter.Day,
            "all" => PurchaseTimeFilter.All,
            _ => PurchaseTimeFilter.NinetyDays
        };

        if (next == PurchaseTimeFilter.All && _auth.IsAuthenticated && !_allPurchasesIncludesHistory)
        {
            var confirmed = ModernDialog.Confirm(
                Loc.Get("L.Direct.Purchases.LoadAllConfirmBody"),
                Loc.Get("L.Direct.Purchases.LoadAllConfirmTitle"),
                ModernDialogType.Question,
                confirmText: Loc.Get("L.Direct.Purchases.LoadAllConfirmBtn"),
                cancelText: Loc.Get("L.Cancel"));

            if (!confirmed)
            {
                OnPropertyChanged(nameof(IsFilterDay));
                OnPropertyChanged(nameof(IsFilter90Days));
                OnPropertyChanged(nameof(IsFilterAll));
                return Task.CompletedTask;
            }

            _previousFilterBeforeAllLoad = PurchasesFilter == PurchaseTimeFilter.All
                ? PurchaseTimeFilter.NinetyDays
                : PurchasesFilter;
            PurchasesFilter = next;
            ApplyPurchasesFilter();
            return LoadPurchasesAsync(includeAllHistory: true, forceRefresh: false);
        }

        PurchasesFilter = next;
        ApplyPurchasesFilter();

        if (_auth.IsAuthenticated && _allPurchasedApps.Count == 0 && !IsLoadingPurchases)
        {
            return LoadPurchasesAsync(includeAllHistory: next == PurchaseTimeFilter.All, forceRefresh: false);
        }

        return Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelPurchasesLoad()
    {
        _purchasesCts?.Cancel();
        _purchasesCts = null;
        StopPurchasesElapsedTimer();
        IsLoadingPurchases = false;
        IsLoadingAllHistory = false;
        PurchasesLoadProgress = 0;
        PurchasesLoadFoundText = "";
        PurchasesLoadPercentText = "";
        PurchasesLoadDetail = "";

        if (PurchasesFilter == PurchaseTimeFilter.All && !_allPurchasesIncludesHistory)
        {
            PurchasesFilter = _previousFilterBeforeAllLoad;
        }
        ApplyPurchasesFilter();
    }

    public void TogglePurchaseSelection(PurchasedAppViewModel? item)
    {
        if (item is null) return;
        item.IsSelected = !item.IsSelected;
        UpdatePurchaseSelectionMetrics();
    }

    [RelayCommand]
    private void ClearPurchaseSelection()
    {
        foreach (var vm in VisiblePurchases)
        {
            vm.IsSelected = false;
        }
        UpdatePurchaseSelectionMetrics();
    }

    [RelayCommand]
    private void DownloadSelectedPurchases()
    {
        var selected = VisiblePurchases.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0) return;

        if (!_auth.IsAuthenticated)
        {
            ErrorText = Str("L.Direct.NeedLogin");
            PurchasesError = Str("L.Direct.Purchases.NeedLogin");
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationFolder))
        {
            BrowseFolder();
            if (string.IsNullOrWhiteSpace(DestinationFolder))
            {
                ErrorText = Str("L.Direct.NeedFolder");
                return;
            }
        }

        foreach (var item in selected)
        {
            if (item.IsInQueue) continue;
            var app = item.Model.ToAppEntry();
            EnqueueDownload(app, item.IconUrl, item.IconImage, fileNameOverride: null);
        }

        ClearPurchaseSelection();
    }

    private void UpdatePurchaseSelectionMetrics()
    {
        SelectedPurchasesCount = VisiblePurchases.Count(p => p.IsSelected);
    }

    [RelayCommand]
    private void SelectPurchase(PurchasedAppViewModel? item)
    {
        if (item is null) return;

        var entry = item.Model.ToAppEntry();
        BundleId = !string.IsNullOrWhiteSpace(entry.BundleId)
            ? entry.BundleId
            : (entry.AppStoreId > 0 ? entry.AppStoreId.ToString() : item.Name);

        FoundApp = entry;
        FoundIconUrl = item.IconUrl;
        FoundIconImage = item.IconImage;
        IsInCatalog = entry.AppStoreId > 0 && _catalog.IsInCatalog(entry.AppStoreId);
        SavedPath = null;
        IsDevicePickerOpen = false;
        ErrorText = null;
        StatusText = Loc.Format("L.Direct.Purchases.SelectedStatus", item.Name);
    }

    [RelayCommand]
    private void DownloadPurchase(PurchasedAppViewModel? item)
    {
        if (item is null) return;

        if (!_auth.IsAuthenticated)
        {
            ErrorText = Str("L.Direct.NeedLogin");
            PurchasesError = Str("L.Direct.Purchases.NeedLogin");
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationFolder))
        {
            BrowseFolder();
            if (string.IsNullOrWhiteSpace(DestinationFolder))
            {
                ErrorText = Str("L.Direct.NeedFolder");
                return;
            }
        }

        var app = item.Model.ToAppEntry();
        EnqueueDownload(app, item.IconUrl, item.IconImage, fileNameOverride: null);
    }

    private async Task LoadPurchasesAsync(bool includeAllHistory, bool forceRefresh)
    {
        if (!_auth.IsAuthenticated) return;

        var accountEmail = _auth.CurrentAccount?.Email ?? "";
        if (!forceRefresh
            && string.Equals(_purchasesLoadedForEmail, accountEmail, StringComparison.OrdinalIgnoreCase)
            && _allPurchasedApps.Count > 0
            && (!includeAllHistory || _allPurchasesIncludesHistory))
        {
            ApplyPurchasesFilter();
            return;
        }

        _purchasesCts?.Cancel();
        _purchasesCts?.Dispose();
        var cts = new CancellationTokenSource();
        _purchasesCts = cts;
        var ct = cts.Token;

        IsLoadingPurchases = true;
        IsLoadingAllHistory = includeAllHistory;
        PurchasesLoadProgress = 0;
        IsPurchasesLoadIndeterminate = !includeAllHistory;
        PurchasesLoadDetail = includeAllHistory
            ? Loc.Get("L.Direct.Purchases.LoadingAll")
            : Loc.Get("L.Direct.Purchases.Loading");
        PurchasesLoadFoundText = "";
        PurchasesLoadPercentText = "";
        PurchasesError = null;
        HasNoPurchases = false;
        StartPurchasesElapsedTimer();

        try
        {
            var progress = new Progress<PurchaseLoadProgress>(p => RunOnUi(() =>
            {
                if (!ReferenceEquals(_purchasesCts, cts)) return;
                if (p.IsAllHistory && p.TotalYears > 1)
                {
                    var pct = Math.Clamp((double)p.CompletedYears / p.TotalYears * 100.0, 0, 100);
                    IsPurchasesLoadIndeterminate = false;
                    PurchasesLoadProgress = pct;
                    PurchasesLoadPercentText = $"{Math.Round(pct):0}%";
                    if (p.CurrentYear is { } yr)
                    {
                        var shownIdx = Math.Min(p.CompletedYears + 1, p.TotalYears);
                        PurchasesLoadDetail = Loc.Format("L.Direct.Purchases.LoadingYear", yr, shownIdx, p.TotalYears);
                    }
                }
                else
                {
                    IsPurchasesLoadIndeterminate = true;
                    PurchasesLoadPercentText = "";
                }

                PurchasesLoadFoundText = p.LoadedCount > 0
                    ? Loc.Format("L.Direct.Purchases.LoadingFound", p.LoadedCount)
                    : "";
            }));

            PurchasesResult result;
            if (includeAllHistory && !forceRefresh
                && _download.TryGetCachedFullPurchases(out var cachedApps, out _))
            {
                result = PurchasesResult.Ok(cachedApps);
            }
            else
            {
                result = await _download.ListPurchasesAsync(includeAllHistory, ct, progress).ConfigureAwait(false);
            }
            if (ct.IsCancellationRequested) return;

            if (!result.Success)
            {
                RunOnUi(() =>
                {
                    if (!ReferenceEquals(_purchasesCts, cts)) return;
                    IsLoadingPurchases = false;
                    IsLoadingAllHistory = false;

                    if (result.SessionExpired)
                    {
                        _auth.InvalidateSession();
                        OnPropertyChanged(nameof(IsSignedIn));
                        OnPropertyChanged(nameof(AccountEmail));
                        PurchasesError = null;
                    }
                    else
                    {
                        PurchasesError = result.Error ?? Loc.Get("L.Direct.Purchases.LoadFailed");
                    }

                    if (!string.IsNullOrWhiteSpace(result.Detail))
                    {
                        AppLog.Warn($"ListPurchasesAsync error: {result.Detail}");
                    }
                });
                return;
            }

            var loaded = result.Apps
                .OrderByDescending(a => a.PurchaseDate ?? DateTimeOffset.MinValue)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            RunOnUi(() =>
            {
                if (!ReferenceEquals(_purchasesCts, cts)) return;
                _allPurchasedApps.Clear();
                _allPurchasedApps.AddRange(loaded);
                _purchaseVmById.Clear();
                foreach (var app in loaded)
                {
                    if (!_purchaseVmById.ContainsKey(app.AppStoreId))
                        _purchaseVmById[app.AppStoreId] = new PurchasedAppViewModel(app);
                }
                _purchasesLoadedForEmail = accountEmail;
                _allPurchasesIncludesHistory = includeAllHistory;
                IsLoadingPurchases = false;
                IsLoadingAllHistory = false;
                ApplyPurchasesFilter();
            });

            // Enrich bundle IDs, icons, developers and versions in background batches
            // so the list renders immediately and artwork streams in smoothly.
            await _catalog.EnrichPurchasedAppsAsync(loaded, updatedBatch =>
            {
                if (ct.IsCancellationRequested) return;
                RunOnUi(() =>
                {
                    if (!ReferenceEquals(_purchasesCts, cts)) return;
                    foreach (var model in updatedBatch)
                    {
                        if (_purchaseVmById.TryGetValue(model.AppStoreId, out var vm))
                            vm.SyncFromModel();
                    }

                    if (!string.IsNullOrWhiteSpace(PurchaseSearchText))
                    {
                        ApplyPurchasesFilter();
                    }
                });
            }, ct).ConfigureAwait(false);

            if (!ct.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    if (!ReferenceEquals(_purchasesCts, cts)) return;
                    foreach (var vm in _purchaseVmById.Values)
                    {
                        vm.SyncFromModel();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Replaced by a newer refresh or account switch.
        }
        catch (Exception ex)
        {
            AppLog.Warn($"LoadPurchasesAsync threw: {ex.Message}");
            if (!ct.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    if (!ReferenceEquals(_purchasesCts, cts)) return;
                    PurchasesError = Loc.Get("L.Direct.Purchases.LoadFailed");
                });
            }
        }
        finally
        {
            if (ReferenceEquals(_purchasesCts, cts))
            {
                StopPurchasesElapsedTimer();
                RunOnUi(() =>
                {
                    if (!ReferenceEquals(_purchasesCts, cts)) return;
                    IsLoadingPurchases = false;
                    IsLoadingAllHistory = false;
                });
            }
        }
    }

    private void ApplyPurchasesFilter()
    {
        var filtered = PurchasedApp.FilterList(_allPurchasedApps, PurchasesFilter, PurchaseSearchText);

        var nextList = new List<PurchasedAppViewModel>(filtered.Count);
        foreach (var app in filtered)
        {
            if (!_purchaseVmById.TryGetValue(app.AppStoreId, out var vm))
            {
                vm = new PurchasedAppViewModel(app);
                _purchaseVmById[app.AppStoreId] = vm;
            }
            nextList.Add(vm);
        }

        // Single collection swap triggers 1 virtualized layout pass instead of N per-item Add() events.
        VisiblePurchases = new ObservableCollection<PurchasedAppViewModel>(nextList);

        SyncPurchaseQueueFlags();
        UpdatePurchaseSelectionMetrics();
        PurchasesSummaryText = VisiblePurchases.Count > 0
            ? Loc.Format("L.Direct.Purchases.Count", VisiblePurchases.Count)
            : "";

        HasNoPurchases = !IsLoadingPurchases
                         && string.IsNullOrWhiteSpace(PurchasesError)
                         && _auth.IsAuthenticated
                         && VisiblePurchases.Count == 0;
        PurchasesEmptyTitle = Loc.Get("L.Direct.Purchases.EmptyTitle");
        PurchasesEmptyHint = Loc.Get("L.Direct.Purchases.EmptyHint");
    }

    private void SyncPurchaseQueueFlags()
    {
        if (VisiblePurchases.Count == 0) return;

        var activeIds = new HashSet<long>();
        var activeBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in DownloadQueue)
        {
            if (!q.IsQueued && !q.IsActive) continue;
            if (q.App.AppStoreId > 0) activeIds.Add(q.App.AppStoreId);
            if (!string.IsNullOrWhiteSpace(q.BundleId)) activeBundles.Add(q.BundleId!);
        }

        foreach (var vm in VisiblePurchases)
        {
            vm.IsInQueue = (vm.AppStoreId > 0 && activeIds.Contains(vm.AppStoreId))
                           || (!string.IsNullOrWhiteSpace(vm.BundleId) && activeBundles.Contains(vm.BundleId!));
        }
    }

    internal static ImageSource? LoadIconFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // Loaded through a stream, not a UriSource: the latter keeps the file locked for the
            // life of the image, and a rescan of the same library then cannot replace it.
            using (var stream = File.OpenRead(path))
            {
                image.DecodePixelWidth = 128;
                image.StreamSource = stream;
                image.EndInit();
            }
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Decodes SpringBoard's PNG for display, or null if it cannot be read.</summary>
    private static ImageSource? DecodeIcon(byte[] png)
    {
        try
        {
            var image = new BitmapImage();
            using (var stream = new MemoryStream(png))
            {
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                // The card draws it at 64 px; the source is up to 180 px square.
                image.DecodePixelWidth = 128;
                image.StreamSource = stream;
                image.EndInit();
            }
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static string Str(string key) =>
        System.Windows.Application.Current?.TryFindResource(key) as string ?? key;

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return $"0 {Loc.Get("L.Unit.B")}";
        string[] units = { Loc.Get("L.Unit.B"), Loc.Get("L.Unit.KB"), Loc.Get("L.Unit.MB"), Loc.Get("L.Unit.GB") };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }
}
