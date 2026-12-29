using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Controls;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using Microsoft.Win32;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// One catalog app offered as the store counterpart of an installed app, with the command
/// that downloads the device's app using this entry's store id.
///
/// The command is handed in already bound to its row and entry: the alternative is a
/// two-parameter command in XAML, which needs a converter or a multi-binding to express and
/// is easy to wire to the wrong row inside an item template.
/// </summary>
public sealed class CatalogCandidateViewModel
{
    public CatalogCandidateViewModel(AppEntry entry, IRelayCommand command)
    {
        Entry = entry;
        Command = command;
    }

    public AppEntry Entry { get; }
    public IRelayCommand Command { get; }

    public string Name => Entry.Name;

    /// <summary>The store id, shown so two similar names can be told apart.</summary>
    public string Details => Entry.AppStoreId.ToString();
}

/// <summary>
/// One app installed on the device, plus its own download state.
/// </summary>
public sealed partial class InstalledAppViewModel : ObservableObject, ISelectableTile
{
    public InstalledApp App { get; }

    /// <summary>
    /// Only rows that can actually be fetched, and are not already fetching, are candidates —
    /// the same rule the tick box was already shown under, so click selection cannot assemble
    /// a batch the download command would then have to filter back down.
    /// </summary>
    public bool CanSelect => CanDownload && IsIdle;

    /// <summary>
    /// Apple ID currently signed in, or null when nobody is.
    ///
    /// Not readonly: a download can discover mid-session that Apple has rejected the token,
    /// and every row's button state is derived from this.
    /// </summary>
    private string? _account;

    /// <summary>
    /// False when the device listing carried no store metadata at all (the plain-text
    /// fallback in <c>InstallService</c>). In that case "not from the App Store" cannot be
    /// concluded from a missing store id, so store origin is treated as unknown.
    /// </summary>
    private readonly bool _storeMetadataAvailable;

    public InstalledAppViewModel(InstalledApp app, string? account, bool storeMetadataAvailable)
    {
        App = app;
        _account = account;
        _storeMetadataAvailable = storeMetadataAvailable;
    }

    public string Name => App.Name;
    public string BundleId => App.BundleId;

    /// <summary>
    /// Home-screen icon, once SpringBoard has handed it over. Null until then, and for apps
    /// it has no artwork for, which is what keeps the letter tile as the fallback.
    /// </summary>
    [ObservableProperty]
    private ImageSource? _icon;
    public string? Version => App.Version;

    /// <summary>"1.2.3 · com.example.app" — one muted line under the name.</summary>
    public string Details => string.IsNullOrEmpty(Version)
        ? BundleId
        : $"{Version} · {BundleId}";

    /// <summary>Apple ID the device says the app was bought with, when it says at all.</summary>
    public string? StoreAccount => App.StoreAccount;

    /// <summary>
    /// Whether the signed-in Apple ID matches the one the app was bought with.
    /// Null means the device did not disclose an account — genuinely unknown, which is
    /// deliberately kept distinct from "different".
    /// </summary>
    public bool? AccountMatches =>
        _account is null || App.StoreAccount is null
            ? null
            : string.Equals(App.StoreAccount.Trim(), _account.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The download button is offered when the Apple ID matches, and also when the device
    /// keeps the account to itself (older iOS versions never report it) — refusing in that
    /// case would hide the button for apps the user does own. A mismatch is the only case
    /// where Apple is certain to refuse, so that is the only case that hides it.
    /// </summary>
    public bool CanDownload =>
        (App.IsFromStore || !_storeMetadataAvailable)
        && _account is not null
        && AccountMatches is not false;

    /// <summary>Reason the button is absent, shown in place of it. Null when it is shown.</summary>
    public string? BlockedReason =>
        CanDownload ? null
        : _account is null ? Loc.Get("L.OnDevice.NeedLogin")
        : !App.IsFromStore && _storeMetadataAvailable ? Loc.Get("L.OnDevice.NotFromStore")
        : Loc.Format("L.OnDevice.OtherAccount", App.StoreAccount ?? "");

    /// <summary>True when the account is unverifiable, so the UI can say so plainly.</summary>
    public bool IsAccountUnverified => CanDownload && AccountMatches is null;

    /// <summary>
    /// Re-reads the signed-in account after it changed underneath the row, so the button and
    /// the reason beside it stop describing a session that is gone.
    /// </summary>
    public void OnSignInStateChanged(string? account)
    {
        _account = account;
        OnPropertyChanged(nameof(AccountMatches));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(BlockedReason));
        OnPropertyChanged(nameof(IsAccountUnverified));

        // A row that can no longer be downloaded must not stay ticked, or the batch button
        // would keep counting it and refuse to run with nothing it is allowed to fetch.
        if (!CanDownload) IsSelected = false;
    }

    /// <summary>
    /// Ticked for a batch download.
    ///
    /// Only rows that can actually be downloaded show the tick, so a selection can never
    /// hold an app the download would refuse anyway.
    /// </summary>
    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    private string? _errorText;

    /// <summary>Path of the finished file, enabling "show in folder".</summary>
    [ObservableProperty]
    private string? _savedPath;

    /// <summary>
    /// Cancellation for this row only. Kept per app rather than per page so cancelling one
    /// download cannot abort another that happens to be running beside it.
    /// </summary>
    public CancellationTokenSource? Cancellation { get; set; }

    /// <summary>
    /// Identifies the current attempt. Progress callbacks are posted to the UI dispatcher and can
    /// arrive after cancellation; a new attempt must ignore callbacks left by the previous one.
    /// </summary>
    public int DownloadGeneration { get; set; }

    /// <summary>True during the Apple handshake, before any byte exists.</summary>
    [ObservableProperty]
    private bool _isConnecting;

    /// <summary>True while ipatool repackages the archive after the transfer.</summary>
    [ObservableProperty]
    private bool _isFinalizing;

    /// <summary>
    /// True while a transfer is running with nothing measurable to show, matching the
    /// queue screen's rule. Three distinct cases, all genuinely unmeasurable:
    ///
    ///  - Connecting: the Apple handshake, no bytes yet.
    ///  - Finalizing: repackaging, where the byte count no longer moves. This one used
    ///    to be missed here, so the bar sat frozen at a full 100% through the whole
    ///    repackaging tail and looked like a download that had hung at the finish line.
    ///  - Progress &lt;= 0: bytes are moving but no percentage exists, because a delisted
    ///    app has no catalog entry and so no known total size.
    /// </summary>
    public bool IsProgressIndeterminate =>
        IsDownloading && (IsConnecting || IsFinalizing || Progress <= 0);

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProgressIndeterminate));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanUninstall));
    }

    [ObservableProperty]
    private bool _isUninstalling;

    partial void OnIsUninstallingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanUninstall));
    }

    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(IsProgressIndeterminate));

    partial void OnIsConnectingChanged(bool value) => OnPropertyChanged(nameof(IsProgressIndeterminate));

    partial void OnIsFinalizingChanged(bool value) => OnPropertyChanged(nameof(IsProgressIndeterminate));

    /// <summary>True while nothing is happening, so the row can show the button.</summary>
    public bool IsIdle => !IsDownloading && !IsUninstalling;

    /// <summary>True while this app can be uninstalled from the device.</summary>
    public bool CanUninstall => !IsDownloading && !IsUninstalling;

    /// <summary>
    /// Catalog apps offered after the store refused this app's bundle id, for the user to
    /// pick from. Empty at every other time.
    /// </summary>
    public ObservableCollection<CatalogCandidateViewModel> Candidates { get; } = new();

    public bool HasCandidates => Candidates.Count > 0;

    public void ShowCandidates(IEnumerable<CatalogCandidateViewModel> candidates)
    {
        Candidates.Clear();
        foreach (var candidate in candidates) Candidates.Add(candidate);
        OnPropertyChanged(nameof(HasCandidates));
    }

    public void ClearCandidates()
    {
        if (Candidates.Count == 0) return;
        Candidates.Clear();
        OnPropertyChanged(nameof(HasCandidates));
    }
}

/// <summary>
/// UI row wrapper for a cache category inside the "Очистка кэша" side panel.
/// </summary>
public sealed partial class CacheGroupItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public DeviceCacheGroup Model { get; }

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged();

    public DeviceCacheKind Kind => Model.Kind;
    public string Title => Loc.Get(Model.TitleKey);
    public bool IsDeviceScope => Model.Scope == DeviceCacheScope.Device;
    public string ScopeLabel => Loc.Get(IsDeviceScope ? "L.OnDevice.Cache.ScopeDevice" : "L.OnDevice.Cache.ScopePc");
    public bool IsAvailable => !Model.IsUnavailable;
    public string FormattedSize => IsAvailable ? OnDeviceViewModel.FormatBytesPublic(Model.Bytes) : "";
    public string DetailLine => !IsAvailable
        ? Loc.Get("L.OnDevice.Cache.Unavailable")
        : Loc.Format("L.OnDevice.Cache.FilesCount", Model.FileCount);
    public string Breakdown { get; }

    public CacheGroupItemViewModel(DeviceCacheGroup model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = model.DefaultSelected && IsAvailable && model.FileCount > 0;
        Breakdown = BuildBreakdown();
    }

    private string BuildBreakdown()
    {
        if (!IsAvailable || Model.Entries.Count == 0) return "";

        if (Kind == DeviceCacheKind.DeviceAppCaches)
        {
            var byApp = Model.Entries
                .Where(e => !string.IsNullOrWhiteSpace(e.BundleId))
                .GroupBy(e => e.BundleId!, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, Bytes: g.Sum(x => x.Bytes)))
                .OrderByDescending(x => x.Bytes)
                .ToList();

            if (byApp.Count == 0) return "";
            var top = byApp.Take(3).Select(x => $"{x.Name} ({OnDeviceViewModel.FormatBytesPublic(x.Bytes)})");
            var line = string.Join(", ", top);
            return byApp.Count > 3 ? $"{line} +{byApp.Count - 3}" : line;
        }

        if (Kind == DeviceCacheKind.LocalAppCaches)
        {
            var byFolder = Model.Entries
                .GroupBy(e =>
                {
                    var dir = System.IO.Path.GetDirectoryName(e.Path);
                    var folder = string.IsNullOrEmpty(dir) ? "" : System.IO.Path.GetFileName(dir);
                    return string.IsNullOrEmpty(folder) ? System.IO.Path.GetFileName(e.Path) : folder;
                }, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, Bytes: g.Sum(x => x.Bytes)))
                .OrderByDescending(x => x.Bytes)
                .ToList();

            if (byFolder.Count == 0) return "";
            var top = byFolder.Take(3).Select(x => $"{x.Name} ({OnDeviceViewModel.FormatBytesPublic(x.Bytes)})");
            var line = string.Join(", ", top);
            return byFolder.Count > 3 ? $"{line} +{byFolder.Count - 3}" : line;
        }

        var largest = Model.Entries
            .OrderByDescending(e => e.Bytes)
            .Take(2)
            .Select(e => $"{System.IO.Path.GetFileName(e.Path)} ({OnDeviceViewModel.FormatBytesPublic(e.Bytes)})")
            .ToList();

        var summary = string.Join(", ", largest);
        return Model.Entries.Count > 2 ? $"{summary} +{Model.Entries.Count - 2}" : summary;
    }
}

/// <summary>
/// UI row wrapper for one offloaded / cloud-placeholder app found on the device.
/// </summary>
public sealed partial class CloudAppViewModel : ObservableObject
{
    public CloudAppItem Item { get; }
    public InstalledApp App => Item.DeviceApp;

    public CloudAppViewModel(CloudAppItem item)
    {
        Item = item;
        _isSelected = item.IsUnavailableInAppStore || item.Availability == CloudAppAvailability.CheckFailed;
    }

    public string Name => App.Name;
    public string BundleId => App.BundleId;
    public string? Version => App.Version;
    public string? StoreAccount => App.StoreAccount;
    public long? StoreItemId => App.StoreItemId;
    public long? EffectiveStoreItemId => Item.EffectiveStoreItemId;

    public bool IsUnavailableInAppStore => Item.IsUnavailableInAppStore;
    public bool IsAvailableInAppStore => Item.Availability == CloudAppAvailability.AvailableInAppStore;
    public bool IsCheckFailed => Item.Availability == CloudAppAvailability.CheckFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOwnershipBadge))]
    [NotifyPropertyChangedFor(nameof(ShowNotInPurchasesBadge))]
    private bool _isCheckingPurchases;

    public bool IsOwnedBySignedInAccount => Item.IsOwnedBySignedInAccount;
    public bool HasDeviceStoreAccount => !string.IsNullOrWhiteSpace(App.StoreAccount);
    public bool ShowNotInPurchasesBadge =>
        !IsCheckingPurchases && !IsOwnedBySignedInAccount && !HasDeviceStoreAccount && Item.WasCheckedAgainstPurchases;
    public bool ShowOwnershipBadge =>
        !IsCheckingPurchases && (IsOwnedBySignedInAccount || HasDeviceStoreAccount || ShowNotInPurchasesBadge);

    public string OwnershipBadgeText => IsOwnedBySignedInAccount
        ? Loc.Format("L.OnDevice.Cloud.PurchasedByAccount", Item.PurchasedByAccount!)
        : HasDeviceStoreAccount
            ? Loc.Format("L.OnDevice.Cloud.DeviceAccountTag", App.StoreAccount!)
            : ShowNotInPurchasesBadge
                ? Loc.Get("L.OnDevice.Cloud.NotInPurchases")
                : "";

    public string OwnershipBadgeTooltip => IsOwnedBySignedInAccount
        ? Loc.Format("L.OnDevice.Cloud.PurchasedByAccountHint", Item.PurchasedByAccount!, EffectiveStoreItemId ?? 0)
        : HasDeviceStoreAccount
            ? Loc.Format("L.OnDevice.Cloud.DeviceAccountHint", App.StoreAccount!)
            : ShowNotInPurchasesBadge
                ? Loc.Format("L.OnDevice.Cloud.NotInPurchasesHint", Item.PurchasesCheckedForAccount ?? "")
                : "";

    public void NotifyOwnershipChanged()
    {
        OnPropertyChanged(nameof(EffectiveStoreItemId));
        OnPropertyChanged(nameof(IsOwnedBySignedInAccount));
        OnPropertyChanged(nameof(HasDeviceStoreAccount));
        OnPropertyChanged(nameof(ShowNotInPurchasesBadge));
        OnPropertyChanged(nameof(ShowOwnershipBadge));
        OnPropertyChanged(nameof(OwnershipBadgeText));
        OnPropertyChanged(nameof(OwnershipBadgeTooltip));
        OnPropertyChanged(nameof(Details));
    }

    public string AvailabilityTagText => Item.Availability switch
    {
        CloudAppAvailability.UnavailableInAppStore => Loc.Get("L.OnDevice.Cloud.TagUnavailable"),
        CloudAppAvailability.AvailableInAppStore => Loc.Get("L.OnDevice.Cloud.TagAvailable"),
        CloudAppAvailability.CheckFailed => Loc.Get("L.OnDevice.Cloud.TagCheckFailed"),
        _ => "",
    };

    public string StateTagText => App.IsDemoted
        ? Loc.Get("L.OnDevice.Cloud.StateDemoted")
        : Loc.Get("L.OnDevice.Cloud.StatePlaceholder");

    public string Details
    {
        get
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add(Version!);
            parts.Add(BundleId);
            if (EffectiveStoreItemId is > 0) parts.Add($"ID {EffectiveStoreItemId}");
            if (!string.IsNullOrWhiteSpace(StoreAccount) && !IsOwnedBySignedInAccount) parts.Add(StoreAccount!);
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty]
    private ImageSource? _icon;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUninstall))]
    private bool _isUninstalling;

    [ObservableProperty]
    private string? _errorText;

    public bool CanUninstall => !IsUninstalling;

    public AppEntry ToRestoreEntry() => CloudAppService.BuildRestoreEntry(Item);
}

/// <summary>
/// "On the device": lists the apps actually installed on the connected device and lets an
/// app owned by the signed-in Apple ID be saved as an IPA.
///
/// Deliberately separate from the app picker: the picker shows the catalog (what could be
/// installed), this shows the device (what is installed), and merging the two would make
/// both lists ambiguous.
/// </summary>
public sealed partial class OnDeviceViewModel : ObservableObject, IPageAware
{
    private readonly InstallService _install;
    private readonly DownloadService _download;
    private readonly CatalogService _catalog;
    private readonly AuthService _auth;
    private readonly SettingsService _settings;

    /// <summary>
    /// The application-wide cap on concurrent downloads.
    ///
    /// This screen has to hold it too, not just the queue: several downloads started here now
    /// run side by side, and with the cap enforced only inside <see cref="QueueService"/> a
    /// batch from this page plus a running install queue would open twice the number of
    /// connections the slider promises, which Apple answers by shaping all of them.
    /// </summary>
    private readonly DownloadThrottle _throttle;

    /// <summary>Other attached devices, offered as transfer destinations.</summary>
    private readonly DeviceService _devices;

    /// <summary>
    /// The ordinary install queue. A transfer is built as a normal download-and-install run
    /// against the destination device, so it inherits that pipeline rather than duplicating it.
    /// </summary>
    private readonly OperationService _operations;

    private readonly DeviceCacheService _deviceCache;
    private readonly CloudAppService _cloudAppsService;

    private INavigator? _navigator;

    /// <summary>
    /// Queue of the transfer being assembled, created when the first app is queued.
    ///
    /// Held between calls because a transfer is built app by app: each queued app appends
    /// to the same operation instead of starting a new one, which is what makes the batch
    /// a single transfer the user can minimise as a unit.
    /// </summary>
    private Operation? _pendingTransfer;

    /// <summary>
    /// The device <see cref="_pendingTransfer"/> is sending to.
    ///
    /// Kept so a late-resolved app only joins that batch when it is going to the same place.
    /// The candidate chips capture their destination when they are offered, so without this
    /// check a pick left over from an earlier transfer would land in an operation titled for
    /// a different device.
    /// </summary>
    private Device? _pendingTransferTo;

    public Device? TargetDevice { get; private set; }

    /// <summary>
    /// Udid the rows currently in <see cref="Apps"/> were actually loaded for.
    ///
    /// <see cref="SetDevice"/> updates <see cref="TargetDevice"/> (and the header) before
    /// <see cref="OnNavigatedTo"/> runs, so by the time the in-flight-download guard below
    /// checks anything, TargetDevice already points wherever navigation is headed - even
    /// when that is a different device than the one Apps was last loaded for. Comparing
    /// against this instead of trusting "a batch is running" alone is what tells the two
    /// cases apart: reopening the same device mid-run keeps the list, landing on a different
    /// one must not keep showing the previous device's apps, selection and progress rows.
    /// </summary>
    private string? _loadedForUdid;

    public ObservableCollection<InstalledAppViewModel> Apps { get; } = new();

    /// <summary>
    /// The download run registered with <see cref="OperationService"/>, so saving IPAs from this
    /// page can be sent to the background and counted in the corner circle like every other kind
    /// of work.
    ///
    /// This page used to run its downloads entirely by itself, which is why it was the one place
    /// multitasking did nothing: with no operation registered there was nothing to minimise, no
    /// entry in the operations list, and leaving the page cancelled the transfer outright.
    /// </summary>
    private Operation? _operation;

    /// <summary>
    /// Cancellation for a whole batch, so "cancel" on the operation stops the run rather than
    /// only the row that happens to be transferring.
    /// </summary>
    private CancellationTokenSource? _batchCts;

    /// <summary>Rows in the current batch, for the operation's overall percentage.</summary>
    private List<InstalledAppViewModel> _batchRows = new();

    public OnDeviceViewModel(
        InstallService install,
        DownloadService download,
        CatalogService catalog,
        AuthService auth,
        SettingsService settings,
        DeviceService devices,
        OperationService operations,
        DownloadThrottle throttle,
        DeviceCacheService deviceCache,
        CloudAppService cloudAppsService)
    {
        _install = install;
        _download = download;
        _catalog = catalog;
        _auth = auth;
        _settings = settings;
        _devices = devices;
        _operations = operations;
        _throttle = throttle;
        _deviceCache = deviceCache;
        _cloudAppsService = cloudAppsService;

        DestinationFolder = settings.Current.LastOnDeviceFolder
                            ?? settings.Current.LastDirectDownloadFolder
                            ?? "";

        _isTileView = settings.Current.OnDeviceTileView;
        _tileSize = Math.Clamp(settings.Current.OnDeviceTileSize, MinTileSize, MaxTileSize);
        _selectionMode = settings.Current.OnDeviceSelectionMode;
        _isSelecting = _selectionMode == TileSelectionMode.Click && !settings.Current.OnDeviceCtrlSelects;

        settings.Changed += (_, _) =>
        {
            SelectionMode = _settings.Current.OnDeviceSelectionMode;
            ApplySelectionSetting();
        };

        _devices.DeviceDisconnected += (_, disconnected) =>
        {
            if (string.Equals(disconnected.Udid, _cloudLoadedForUdid, StringComparison.OrdinalIgnoreCase))
                _cloudLoadedForUdid = null;
        };

        _auth.AccountChanged += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(IsSignedIn));
                OnPropertyChanged(nameof(AccountEmail));
                RefreshCloudBannerState();
                if (IsCloudTab && CloudApps.Count > 0 && !IsScanningCloud && _auth.IsAuthenticated)
                    _ = RefreshCloudPurchaseOwnershipAsync();
            });
        };
    }

    [ObservableProperty]
    private string _deviceName = "";

    // ─────────────────────── mode switcher (Installed vs Cloud Apps) ───────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalledTab))]
    [NotifyPropertyChangedFor(nameof(IsCloudTab))]
    [NotifyPropertyChangedFor(nameof(IsActiveTabBusy))]
    private int _activeTabIndex;

    public bool IsInstalledTab => ActiveTabIndex == 0;
    public bool IsCloudTab => ActiveTabIndex == 1;
    public bool IsActiveTabBusy => IsCloudTab ? IsScanningCloud : IsLoading;

    [RelayCommand]
    private void SetTab(object? parameter)
    {
        var idx = 0;
        if (parameter is not null)
        {
            try { idx = Convert.ToInt32(parameter); }
            catch { idx = 0; }
        }
        ActiveTabIndex = idx == 1 ? 1 : 0;
    }

    partial void OnActiveTabIndexChanged(int value)
    {
        if (TargetDevice is null) return;

        if (value == 1)
        {
            if (!string.Equals(TargetDevice.Udid, _cloudLoadedForUdid, StringComparison.OrdinalIgnoreCase) && !IsScanningCloud)
                _ = ScanCloudAppsAsync();
        }
        else
        {
            var sameDevice = string.Equals(TargetDevice.Udid, _loadedForUdid, StringComparison.OrdinalIgnoreCase);
            if (!sameDevice && !IsLoading)
                _ = LoadAsync();
        }
    }

    [RelayCommand]
    private Task RefreshCurrentTabAsync()
        => IsCloudTab ? ScanCloudAppsAsync() : LoadAsync();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveTabBusy))]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    private string _destinationFolder = "";

    [ObservableProperty]
    private string _searchText = "";

    /// <summary>Whether the list is narrowed to the rows the user has selected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShowSelectedFilter))]
    private bool _showSelectedOnly;

    // ─────────────────────── list / tile layout ───────────────────────

    /// <summary>Narrowest tile that still fits an icon, a name and the button under it.</summary>
    public const double MinTileSize = 104;

    /// <summary>Widest tile worth offering; past this the grid is just a list with gaps.</summary>
    public const double MaxTileSize = 208;

    /// <summary>
    /// Whether the apps are shown as tiles instead of rows. Persisted, because this is a
    /// preference about how the user likes to look at their apps, not a per-visit choice.
    /// </summary>
    [ObservableProperty]
    private bool _isTileView;

    /// <summary>Tile edge in device-independent pixels, driven by the size slider.</summary>
    [ObservableProperty]
    private double _tileSize = 132;

    public bool IsListView => !IsTileView;

    /// <summary>
    /// Tile height: the icon square plus a fixed block for the name, the version line and the
    /// button. Fixed rather than measured because <see cref="Controls.VirtualizingWrapPanel"/>
    /// lays out a uniform grid, and a tile that grew with its text would misplace every row
    /// after the first long name.
    /// </summary>
    public double TileHeight => TileSize + 56;

    /// <summary>Artwork size inside a tile, leaving a margin the tile does not look cramped in.</summary>
    public double TileIconSize => Math.Max(48, TileSize - 56);

    /// <summary>Corner radius scaled with the icon, so it keeps iOS's proportions.</summary>
    public double TileIconRadius => TileIconSize * 0.225;

    /// <summary>
    /// How rows and tiles are picked for the batch download, from settings. Mirrored here
    /// rather than read from settings in the XAML so a change reaches the open page.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSelectionCheckboxes))]
    [NotifyPropertyChangedFor(nameof(ShowSelectToggle))]
    private TileSelectionMode _selectionMode;

    /// <summary>True when selecting is done with tick boxes, so the rows draw one.</summary>
    public bool ShowSelectionCheckboxes => SelectionMode == TileSelectionMode.Checkbox;

    /// <summary>
    /// Whether a click picks apps out rather than just focusing a row. The toolbar's toggle;
    /// without it, click mode needed Ctrl to add a second app and nothing said so.
    /// </summary>
    [ObservableProperty]
    private bool _isSelecting;

    /// <summary>
    /// True when the toolbar should offer the select toggle at all. Hidden when Ctrl-select is
    /// off: that setting decides whether the page has two states to switch between, and with it
    /// off clicking is the only way in, so the page selects on click always rather than putting
    /// a press between the user and every batch.
    /// </summary>
    public bool ShowSelectToggle => SelectionMode == TileSelectionMode.Click && CtrlSelects;

    /// <summary>Whether Ctrl-click selects while the select mode is off, from settings.</summary>
    public bool CtrlSelects => _settings.Current.OnDeviceCtrlSelects;

    /// <summary>
    /// Puts the select mode where the current settings say it belongs: always on when clicking
    /// is the only way to select, and otherwise off, waiting for the toggle.
    /// </summary>
    private void ApplySelectionSetting()
    {
        OnPropertyChanged(nameof(CtrlSelects));
        OnPropertyChanged(nameof(ShowSelectToggle));

        // Off outside click mode too, or the page would keep toggling rows on click while
        // showing tick boxes and no visible way to stop.
        IsSelecting = SelectionMode == TileSelectionMode.Click && !CtrlSelects;
    }

    partial void OnIsTileViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsListView));
        _settings.Current.OnDeviceTileView = value;
        SaveViewPreferences();
    }

    partial void OnTileSizeChanged(double value)
    {
        OnPropertyChanged(nameof(TileHeight));
        OnPropertyChanged(nameof(TileIconSize));
        OnPropertyChanged(nameof(TileIconRadius));

        // Kept in the settings object on every tick but written to disk only when the page is
        // left: a slider drag raises this a few dozen times, and saving each one would rewrite
        // the settings file that often for a value that is still moving.
        _settings.Current.OnDeviceTileSize = value;
    }

    [RelayCommand]
    private void SetListView() => IsTileView = false;

    [RelayCommand]
    private void SetTileView() => IsTileView = true;

    /// <summary>Writes the layout preferences out, tolerating a settings file that will not save.</summary>
    private void SaveViewPreferences()
    {
        try { _settings.Save(); }
        catch (Exception ex) { AppLog.Warn($"Could not save the on-device view preference: {ex.Message}"); }
    }

    /// <summary>Apps left after the search filter; the list binds to this.</summary>
    public ObservableCollection<InstalledAppViewModel> VisibleApps { get; } = new();

    /// <summary>How many rows are ticked, shown next to the batch button.</summary>
    public int SelectedCount => Apps.Count(a => a.IsSelected);

    public bool HasSelection => SelectedCount > 0;

    /// <summary>Keep the active filter reachable even if its final row is cleared.</summary>
    public bool CanShowSelectedFilter => HasSelection || ShowSelectedOnly;

    /// <summary>
    /// True when every downloadable row is ticked, so the button can offer to clear the
    /// selection instead of re-ticking what is already ticked.
    /// </summary>
    public bool AreAllSelected =>
        VisibleApps.Any(a => a.CanDownload) && VisibleApps.Where(a => a.CanDownload).All(a => a.IsSelected);

    /// <summary>"Download selected (3)" — the count has to be in the text, not beside it.</summary>
    public string DownloadSelectedLabel => Loc.Format("L.OnDevice.DownloadSelected", SelectedCount);

    public string UninstallSelectedLabel => Loc.Format("L.OnDevice.UninstallSelected", SelectedCount);

    /// <summary>The tick-all button flips its own wording once everything is ticked.</summary>
    public string SelectAllLabel =>
        AreAllSelected ? Loc.Get("L.OnDevice.ClearSelection") : Loc.Get("L.OnDevice.SelectAll");

    /// <summary>True while the batch is working through the ticked rows.</summary>
    [ObservableProperty]
    private bool _isBatchRunning;

    /// <summary>"3 of 7" while a batch runs; null when none is.</summary>
    [ObservableProperty]
    private string? _batchStatus;

    // ─────────────────── transfer to another device ───────────────────

    /// <summary>
    /// Other devices currently attached, as transfer destinations. The source device is
    /// excluded: the apps are already on it.
    /// </summary>
    public ObservableCollection<Device> TransferTargets { get; } = new();

    /// <summary>At least one destination was found, so the list has something to show.</summary>
    public bool HasTransferTargets => TransferTargets.Count > 0;

    /// <summary>
    /// Whether the transfer button is shown. Tied to the selection alone, deliberately.
    ///
    /// Hiding it until a second device was attached meant that with one phone connected — the
    /// ordinary case — the feature was invisible with nothing to indicate it existed or what it
    /// wanted. Hiding it also depended on the device list being current, so plugging in a second
    /// phone while this screen was already open would not have revealed it. The button is now
    /// always offered and the destination list explains an empty result.
    /// </summary>
    public bool CanTransfer => HasSelection;

    /// <summary>
    /// True when the destination list came back empty, so the menu can say why instead of
    /// opening as an empty box.
    /// </summary>
    public bool NoTransferTargets => TransferTargets.Count == 0;

    /// <summary>"Transfer to another iPhone (3)" — the count belongs in the label.</summary>
    public string TransferSelectedLabel => Loc.Format("L.OnDevice.TransferSelected", SelectedCount);

    /// <summary>Whether the destination list is open.</summary>
    [ObservableProperty]
    private bool _isTransferMenuOpen;

    /// <summary>
    /// Rebuilds the destination list from what is attached right now.
    ///
    /// Recomputed on open rather than kept in sync continuously: a device unplugged while the
    /// list sat closed would otherwise still be offered, and the queue would fail against a
    /// UDID that is no longer there.
    /// </summary>
    [RelayCommand]
    private async Task ToggleTransferMenuAsync()
    {
        if (IsTransferMenuOpen)
        {
            IsTransferMenuOpen = false;
            return;
        }

        // Shown from the cached list first so the menu opens instantly, then re-polled: a phone
        // plugged in moments ago should appear without the user having to leave the screen.
        RefreshTransferTargets();
        IsTransferMenuOpen = true;

        try
        {
            await _devices.PollOnceAsync(quiet: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // The cached list is already on screen, so a failed poll costs nothing but freshness.
            AppLog.Warn($"Device poll for transfer menu failed: {ex.Message}");
        }

        if (IsTransferMenuOpen)
            RefreshTransferTargets();
    }

    private void RefreshTransferTargets()
    {
        TransferTargets.Clear();

        foreach (var device in _devices.ConnectedDevices)
        {
            if (TargetDevice is not null
                && string.Equals(device.Udid, TargetDevice.Udid, StringComparison.OrdinalIgnoreCase))
                continue;

            TransferTargets.Add(device);
        }

        OnPropertyChanged(nameof(HasTransferTargets));
        OnPropertyChanged(nameof(NoTransferTargets));
    }

    /// <summary>
    /// Sends the ticked apps to another attached device.
    ///
    /// Deliberately routed through the ordinary install queue rather than copying anything off
    /// this phone: what is installed here is a decrypted, device-signed binary that the other
    /// device will refuse. The App Store copy is the only one that installs, so a "transfer"
    /// is a fresh download plus an install — which is also why the queue's parallelism and its
    /// existing error handling apply unchanged.
    /// </summary>
    [RelayCommand]
    private async Task TransferSelectedAsync(Device? destination)
    {
        if (destination is null) return;

        IsTransferMenuOpen = false;

        var selected = Apps.Where(a => a.IsSelected).ToList();
        if (selected.Count == 0) return;

        // The App Store is the source, so an Apple ID is required. Without this the queue
        // would start and fail every item on the licence step.
        if (!_auth.IsAuthenticated)
        {
            _navigator?.GoToLoginForDevice(destination);
            return;
        }

        // Resolved the same way a single download is, instead of handing the queue the bare
        // bundle id the device reported. That shortcut was the whole of this failure: iOS
        // discloses no store ids any more, so every transferred app arrived with id 0 and the
        // queue could only ask the store by bundle id - the one identifier a delisted app is
        // no longer findable by. The very same apps download from the catalog screen, which
        // asks by catalog id, which is why "it works there but not here".
        var entries = new List<AppEntry>(selected.Count);
        var needChoosing = new List<InstalledAppViewModel>();

        foreach (var row in selected)
        {
            var entry = await ResolveEntryAsync(row.App, CancellationToken.None).ConfigureAwait(true);

            // A store id of 0 means the app could only be addressed by bundle id, which is
            // exactly the request the store refuses for anything delisted. Queueing it anyway
            // is what produced a screenful of errors on apps that download perfectly from the
            // catalog screen — so when the catalog does offer look-alikes, ask first rather
            // than failing first and offering the choice afterwards.
            if ((entry?.AppStoreId ?? 0) <= 0
                && _catalog.FindLocalCandidatesByName(row.Name).Count > 0)
            {
                OfferCatalogCandidates(row, transferTo: destination);
                needChoosing.Add(row);
                continue;
            }

            // ResolveEntryAsync falls back to a bundle-id entry, so a null is not expected;
            // keeping the app in the queue under its own name is still better than dropping it
            // silently, and the queue reports the failure per item.
            entries.Add(entry ?? new AppEntry
            {
                Name = row.Name,
                AppStoreId = row.App.StoreItemId ?? 0,
                BundleId = row.BundleId,
                LatestVersion = row.Version,
            });
        }

        // Nothing could be resolved: stay on this screen with the choices visible, because
        // navigating to an empty queue would look like the button had done nothing.
        if (entries.Count == 0)
        {
            AppLog.Info($"Transfer: all {needChoosing.Count} app(s) need a catalog match chosen first");
            ErrorText = Loc.Get("L.OnDevice.PickCatalogMatch");
            return;
        }

        if (needChoosing.Count > 0)
        {
            AppLog.Info($"Transfer: {needChoosing.Count} app(s) left for the user to match, " +
                        $"{entries.Count} queued");

            // Said out loud, because this is the case that looked like the button had half
            // worked: the transfer starts but the page deliberately stays here, so without a
            // line at the top the only clue was a candidate list somewhere down the list.
            ErrorText = string.Format(
                Loc.Get("L.OnDevice.PartialTransfer"), entries.Count, needChoosing.Count);
        }

        AppLog.Info(
            $"Transferring {entries.Count} app(s) from {DeviceName} to {destination.Name}; " +
            $"{entries.Count(e => e.AppStoreId > 0)} resolved to a store id");

        // One operation for the whole batch, named after both ends: with several transfers
        // running at once, "iPhone → iPad" is the only thing that tells them apart.
        _pendingTransfer = _operations.StartQueueOperation(
            OperationKind.Transfer,
            Page.OnDevice,
            Loc.Get("L.Ops.Kind.Transfer"),
            $"{DeviceName} → {destination.Name}",
            TargetDevice,
            q => q.Build(entries, destination));

        _pendingTransferTo = destination;

        // Only leave for the queue once nothing is waiting on the user here.
        if (needChoosing.Count == 0) _navigator?.GoToOperation(_pendingTransfer);
    }

    public bool IsSignedIn => _auth.IsAuthenticated;
    public string? AccountEmail => _auth.CurrentAccount?.Email;

    /// <summary>True when the device is connected but reported no user apps at all.</summary>
    public bool IsEmpty => !IsLoading && Apps.Count == 0 && ErrorText is null;

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(IsEmpty));

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnShowSelectedOnlyChanged(bool value) => ApplyFilter();

    public void SetDevice(Device device)
    {
        var changed = TargetDevice is null
            || !string.Equals(TargetDevice.Udid, device.Udid, StringComparison.OrdinalIgnoreCase);

        TargetDevice = device;
        DeviceName = device.Name;

        if (changed)
        {
            _cacheCts?.Cancel();
            IsCacheToolOpen = false;
            CacheGroups.Clear();
            CacheStatusText = "";
            CacheResultText = null;
            CacheProgress = 0;
            RefreshCacheSelectionSummary();

            ResetCloudState();
        }
    }

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountEmail));
        OnPropertyChanged(nameof(CanMinimize));
        RefreshCloudBannerState();

        if (IsCloudTab)
        {
            PruneCompletedCloudRestoreApps();

            var sameCloudDevice = TargetDevice is not null
                && string.Equals(TargetDevice.Udid, _cloudLoadedForUdid, StringComparison.OrdinalIgnoreCase);

            if (!sameCloudDevice && !IsScanningCloud)
            {
                _ = ScanCloudAppsAsync();
            }
            else if (sameCloudDevice && !IsScanningCloud && CloudApps.Count > 0 && _auth.IsAuthenticated
                     && !string.Equals(_auth.CurrentAccount?.Email, _cloudPurchasesCheckedForEmail, StringComparison.OrdinalIgnoreCase))
            {
                _ = RefreshCloudPurchaseOwnershipAsync();
            }
            return;
        }

        // Coming back to a run that is still going must not re-read the device: LoadAsync
        // replaces every row, which would drop the progress bars and the cancel buttons of
        // downloads that are still writing files, and leave their rows unreachable. That only
        // holds for the device those rows actually belong to, though - SetDevice above already
        // moved TargetDevice on, so an in-flight batch left over from the previous device must
        // not freeze this device's list on the previous device's apps and ticks.
        var sameDevice = TargetDevice is not null
            && string.Equals(TargetDevice.Udid, _loadedForUdid, StringComparison.OrdinalIgnoreCase);

        if (sameDevice && (IsBatchRunning || Apps.Any(a => a.IsDownloading)))
        {
            AppLog.Info("On-device: reopened with downloads in flight; keeping the current list");
            return;
        }

        _ = LoadAsync();
    }

    // ─────────────────────────── loading ───────────────────────────

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (TargetDevice is null) return;

        IsLoading = true;
        ErrorText = null;

        // Detach first: a row left subscribed would keep reporting ticks into a list it is
        // no longer part of, and keep this page alive through the handler.
        foreach (var stale in Apps) stale.PropertyChanged -= OnRowPropertyChanged;

        ShowSelectedOnly = false;
        Apps.Clear();
        VisibleApps.Clear();
        RefreshSelectionState();

        // Recorded up front, not after the fetch below returns: OnNavigatedTo's guard has to
        // see this device as "loaded" for the whole time its own rows are on screen, including
        // while this very call is still awaiting the device.
        _loadedForUdid = TargetDevice.Udid;

        try
        {
            var apps = await _install.GetInstalledAppsAsync(TargetDevice.Udid).ConfigureAwait(true);
            var account = _auth.CurrentAccount?.Email;

            // If not a single app carries store metadata, the listing came from the
            // plain-text fallback. Judging store origin from it would mislabel every app
            // as sideloaded and hide every button, so origin is treated as unknown.
            var metadataAvailable = apps.Any(a => a.StoreItemId is not null || a.StoreAccount is not null);

            foreach (var app in apps)
            {
                var row = new InstalledAppViewModel(app, account, metadataAvailable);

                // The batch button counts ticks, so it has to hear about every one.
                row.PropertyChanged += OnRowPropertyChanged;
                Apps.Add(row);
            }

            ApplyFilter();
            AppLog.Info($"On-device list: {apps.Count} apps on {TargetDevice.Name}");

            // After the list is on screen, not before: the icons need a separate SpringBoard
            // session and a few hundred round-trips, and holding the list back for artwork
            // would make the page feel slower than it did without it.
            await LoadIconsAsync(TargetDevice.Udid).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { /* left the page */ }
        catch (Exception ex)
        {
            // Say the request failed. An empty list here would read as "no apps installed",
            // which is never true of a real device.
            ErrorText = Loc.Get("L.OnDevice.LoadFailed");
            AppLog.Warn($"Could not list installed apps: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>Recomputes what the batch controls show. Called whenever a tick changes.</summary>
    private void RefreshSelectionState()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanShowSelectedFilter));
        OnPropertyChanged(nameof(AreAllSelected));
        OnPropertyChanged(nameof(DownloadSelectedLabel));
        OnPropertyChanged(nameof(UninstallSelectedLabel));
        OnPropertyChanged(nameof(SelectAllLabel));
        OnPropertyChanged(nameof(TransferSelectedLabel));

        OnPropertyChanged(nameof(CanTransfer));
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(InstalledAppViewModel.IsSelected)) return;

        RefreshSelectionState();

        if (!ShowSelectedOnly) return;

        if (SelectedCount == 0)
            ShowSelectedOnly = false;
        else
            ApplyFilter();
    }

    /// <summary>
    /// Ticks every downloadable row on screen, or clears them when they are all ticked.
    ///
    /// Deliberately limited to the filtered rows: after a search, "select all" that also
    /// caught the hidden ones would queue downloads the user cannot see.
    /// </summary>
    [RelayCommand]
    private void ToggleSelectAll()
    {
        var select = !AreAllSelected;
        foreach (var app in VisibleApps.ToList())
            if (app.CanDownload) app.IsSelected = select;

        RefreshSelectionState();
    }

    /// <summary>
    /// Downloads the ticked apps, several at a time, as one background operation.
    ///
    /// Parallel now, where this used to await one app before starting the next. The serial
    /// version was justified by ipatool driving a single App Store session, but the queue
    /// screen has been downloading in parallel over the same session all along - only its
    /// authentication handshakes are serialized, and that happens inside
    /// <see cref="DownloadService"/>, which both screens go through. So the one thing the
    /// serial loop actually achieved was making this page the slow way to fetch a batch.
    ///
    /// How many run at once is the user's "parallel downloads" setting, enforced by the
    /// application-wide <see cref="DownloadThrottle"/> inside <see cref="DownloadCoreAsync"/>,
    /// so a batch here and an install queue beside it share one limit rather than each claiming
    /// it in full. Every row is started at once and the throttle decides which may move bytes;
    /// there is deliberately no second gate here, because a local semaphore fixes its capacity
    /// when constructed, and the point of the throttle is that the setting still takes effect
    /// while downloads are already in flight.
    ///
    /// Every await inside stays on the UI thread (<c>ConfigureAwait(true)</c>) - deliberately,
    /// because each row's progress handler writes to bound properties. Handing the bodies to
    /// <c>Parallel.ForEachAsync</c> instead would run them on the thread pool and those writes
    /// would come off the UI thread.
    /// </summary>
    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        if (IsBatchRunning) return;

        var queue = Apps.Where(a => a.IsSelected && a.CanDownload && !a.IsDownloading).ToList();
        if (queue.Count == 0) return;

        if (!_auth.IsAuthenticated)
        {
            ErrorText = Loc.Get("L.OnDevice.NeedLogin");
            return;
        }

        // Asked once for the whole batch rather than per app: prompting between downloads
        // would interrupt a run the user has already walked away from.
        if (string.IsNullOrWhiteSpace(DestinationFolder))
        {
            BrowseFolder();
            if (string.IsNullOrWhiteSpace(DestinationFolder)) return;
        }

        var cts = new CancellationTokenSource();
        _batchCts = cts;
        _batchRows = queue;

        IsBatchRunning = true;
        BatchStatus = Loc.Format("L.OnDevice.BatchRunning", 0, queue.Count);

        // Registered before the first byte moves, so the corner circle counts this run from the
        // start and "send to background" is available for the whole of it.
        var operation = StartOperation(
            Loc.Format("L.OnDevice.BatchSubtitle", queue.Count, DeviceName),
            cts);

        var done = 0;

        try
        {
            var runs = queue.Select(async app =>
            {
                // Said out loud: a row that is ticked, has no progress bar and no button is
                // otherwise indistinguishable from one the batch forgot about. Most rows sit
                // here for a while, since the throttle only lets a few move bytes at a time.
                app.StatusText = Loc.Get("L.OnDevice.Queued");

                await DownloadCoreAsync(app, chosen: null, ct: cts.Token).ConfigureAwait(true);

                // Ticks are cleared only for what succeeded, so a second click retries the
                // failures instead of downloading everything again.
                if (app.ErrorText is null && app.SavedPath is not null) app.IsSelected = false;

                done++;
                BatchStatus = Loc.Format("L.OnDevice.BatchRunning", done, queue.Count);

                // The session is dead, so every app still waiting would fail the same way.
                // Cancelling the rest keeps the run from printing "sign in" once per app and
                // from making that many pointless round trips to Apple. The rows untick
                // themselves, since none can be downloaded until a new sign-in.
                if (!_auth.IsAuthenticated) cts.Cancel();
            }).ToList();

            await Task.WhenAll(runs).ConfigureAwait(true);

            var saved = queue.Count(a => a.SavedPath is not null);
            var failed = queue.Count(a => a.ErrorText is not null);

            BatchStatus = !_auth.IsAuthenticated
                ? Loc.Get("L.OnDevice.NeedLogin")
                : failed == 0
                    ? Loc.Format("L.OnDevice.BatchDone", saved)
                    : Loc.Format("L.OnDevice.BatchDoneWithErrors", saved, failed);

            operation?.Finish(
                cts.IsCancellationRequested ? OperationState.Cancelled
                : failed == 0 ? OperationState.Done
                : OperationState.Failed,
                BatchStatus);
        }
        catch (OperationCanceledException)
        {
            operation?.Finish(OperationState.Cancelled);
        }
        finally
        {
            IsBatchRunning = false;
            _batchCts = null;
            _batchRows = new List<InstalledAppViewModel>();
            cts.Dispose();
            RefreshSelectionState();
            OnPropertyChanged(nameof(CanMinimize));
        }
    }

    // ─────────────────── background operation plumbing ───────────────────

    /// <summary>
    /// Registers this page's work with the operations list and remembers it, so the "send to
    /// background" button has something to hand over.
    ///
    /// Finished operations are left in place rather than cleared here: the list keeps a short
    /// history on purpose, and the user should still find the run they just completed.
    /// </summary>
    private Operation? StartOperation(string subtitle, CancellationTokenSource cts)
    {
        _operation = _operations.Start(new Operation(
            OperationKind.Download,
            Page.OnDevice,
            Loc.Get("L.Ops.Kind.Download"),
            subtitle,
            returnDevice: TargetDevice,
            cancel: () =>
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { /* already finished */ }
            }));

        OnPropertyChanged(nameof(CanMinimize));
        return _operation;
    }

    /// <summary>
    /// True when there is something to send to the background: work in flight, an operation
    /// registered for it, and multitasking on. With multitasking off nothing can be backgrounded,
    /// so offering the button would be offering a control that does nothing.
    /// </summary>
    public bool CanMinimize =>
        _operations.MultitaskingEnabled
        && _operation is { IsRunning: true }
        && (IsBatchRunning || Apps.Any(a => a.IsDownloading));

    /// <summary>
    /// Leaves the downloads running and returns to where this page was opened from. The shell
    /// does the navigating; the work is untouched.
    /// </summary>
    [RelayCommand]
    private void Minimize()
    {
        if (_operation is not { IsRunning: true } operation) return;
        _operations.RequestMinimize(operation);
    }

    /// <summary>Republishes the operation's percentage from the rows it covers.</summary>
    private void PublishOperationProgress()
    {
        if (_operation is not { IsRunning: true } operation) return;

        var rows = _batchRows.Count > 0
            ? _batchRows
            : Apps.Where(a => a.IsDownloading || a.SavedPath is not null).ToList();

        if (rows.Count == 0) return;

        // Averaged over the whole batch, with a finished row counting as 100: percentages are
        // all the rows report, and file sizes are not known until each download starts.
        operation.Progress = rows.Sum(r => r.SavedPath is not null ? 100 : r.Progress) / rows.Count;
        operation.Detail = BatchStatus ?? rows.FirstOrDefault(r => r.IsDownloading)?.StatusText ?? "";
    }

    private void ApplyFilter()
    {
        VisibleApps.Clear();
        var needle = SearchText.Trim();

        foreach (var app in Apps)
        {
            if (ShowSelectedOnly && !app.IsSelected) continue;

            if (needle.Length == 0 ||
                app.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase) ||
                app.BundleId.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                VisibleApps.Add(app);
            }
        }

        // "All" is defined over the visible rows, so it changes with the filter.
        OnPropertyChanged(nameof(AreAllSelected));
        OnPropertyChanged(nameof(SelectAllLabel));
    }

    // ─────────────────────────── commands ───────────────────────────

    [RelayCommand]
    private void GoBack()
    {
        LeavePage();
        _navigator?.GoBack();
    }

    /// <summary>Straight to the device list, leaving the page the same way <see cref="GoBack"/> does.</summary>
    [RelayCommand]
    private void GoHome()
    {
        LeavePage();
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
            InitialDirectory = Directory.Exists(DestinationFolder) ? DestinationFolder : "",
        };
        if (dialog.ShowDialog() != true) return;

        DestinationFolder = dialog.FolderName;
        _settings.Current.LastOnDeviceFolder = DestinationFolder;
        _settings.Save();
    }

    [RelayCommand]
    private void OpenSavedFolder(InstalledAppViewModel? item)
    {
        if (item?.SavedPath is null) return;
        try
        {
            if (File.Exists(item.SavedPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.SavedPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not reveal {item.SavedPath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Downloads one installed app as an IPA into the chosen folder, named
    /// "App name - apple.id@example.com.ipa".
    ///
    /// The transfer itself still lands on an ASCII path inside the managed folder, because
    /// ipatool's native pieces (Go + nlohmann/json + libzip) mangle non-ASCII paths; the
    /// file is renamed to the requested name only once it is complete. Naming it up front
    /// would break the download for every non-Latin app name.
    /// </summary>
    [RelayCommand]
    private Task DownloadAsync(InstalledAppViewModel? item)
        => DownloadCoreAsync(item, chosen: null);

    /// <summary>
    /// The download itself. <paramref name="chosen"/> is the catalog entry the user picked
    /// after the store refused the app's own bundle id; null means resolve it as usual.
    /// </summary>
    /// <param name="ct">
    /// The batch's token, when this row is part of one. Null for a single download, which gets
    /// its own source below - a row started on its own must not be stoppable by a batch it is
    /// not in, and vice versa.
    /// </param>
    private async Task DownloadCoreAsync(
        InstalledAppViewModel? item, AppEntry? chosen, CancellationToken? ct = null)
    {
        if (item is null || item.IsDownloading) return;

        if (!_auth.IsAuthenticated)
        {
            item.ErrorText = Loc.Get("L.OnDevice.NeedLogin");
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationFolder))
        {
            BrowseFolder();
            if (string.IsNullOrWhiteSpace(DestinationFolder)) return;
        }

        item.ErrorText = null;
        item.SavedPath = null;
        // Invalidate dispatcher callbacks still queued by an earlier cancelled attempt before
        // resetting the row. Otherwise stale byte counts can overwrite this attempt's progress.
        var generation = unchecked(++item.DownloadGeneration);
        // The offer belongs to the failure that produced it; leaving it on screen through the
        // next attempt would let a stale list be clicked after a success.
        item.ClearCandidates();
        item.IsConnecting = true;
        item.IsFinalizing = false;
        item.Progress = 0;
        item.StatusText = Loc.Get("L.Queue.Status.Connecting");
        item.IsDownloading = true;
        OnPropertyChanged(nameof(CanMinimize));

        // Linked to the batch when there is one, so cancelling the operation stops this row
        // too, while the row's own Cancel button still stops only this row.
        var cts = ct is null
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(ct.Value);
        item.Cancellation = cts;

        // A row downloading on its own is an operation in its own right, so it can be
        // backgrounded exactly like a batch. Inside a batch the batch already is the operation.
        var ownOperation = ct is null && !IsBatchRunning
            ? StartOperation(item.Name, cts)
            : null;

        try
        {
            // Every download on this screen goes out to Apple, even though the app is sitting
            // right there on the device. That looks like a missed shortcut and keeps getting
            // raised as one, so, having checked: there is no way to copy it off the device.
            //
            //  - The app bundle lives under /var/containers/Bundle/Application, which no
            //    host-side service exposes. AFC is limited to /var/mobile/Media, and
            //    house_arrest hands back a chosen app's Documents/Library container, never
            //    the .app itself.
            //  - instproxy's archive command did exactly this once, and the bundled
            //    ideviceinstaller still carries the verbs (archive / list-archives / restore
            //    are present in the binary). Apple dropped the underlying support back in
            //    iOS 7, so on anything current it answers UnknownCommand.
            //  - Even given the bundle, App Store binaries are FairPlay encrypted; getting a
            //    usable one means dumping from memory on a jailbroken device.
            //
            // So the store really is the only source, and an app Apple no longer serves
            // cannot be fetched at all - which is what the verdict below has to say.
            var entry = chosen ?? await ResolveEntryAsync(item.App, cts.Token).ConfigureAwait(true);
            if (entry is null)
            {
                item.ErrorText = Loc.Get("L.OnDevice.NotInStore");
                return;
            }

            var progress = new Progress<DownloadProgress>(p =>
            {
                if (generation != item.DownloadGeneration || !item.IsDownloading) return;

                item.Progress = p.Percent;
                item.IsConnecting = p.Connecting;
                item.IsFinalizing = p.Finalizing;

                // Phase-aware, matching the queue and Direct Download screens. Previously
                // this row only ever formatted bytes, so the whole Apple handshake read as
                // "Downloaded 0 B" — a real transfer sitting at zero — and the repackaging
                // tail at the end looked like a download stuck just short of finishing.
                if (p.Connecting)
                {
                    var seconds = (int)p.Elapsed.TotalSeconds;
                    var status = seconds >= 2
                        ? Loc.Format("L.Queue.Status.ConnectingElapsed", seconds)
                        : Loc.Get("L.Queue.Status.Connecting");
                    // Name the retry: a silent restart is indistinguishable from a hang.
                    item.StatusText = p.Attempt > 1
                        ? status + Loc.Format("L.Queue.Status.Attempt", p.Attempt)
                        : status;
                }
                else if (p.Finalizing)
                {
                    item.StatusText = Loc.Format("L.Queue.Status.Finalizing", FormatBytes(p.DownloadedBytes));
                }
                else if (p.TotalBytes > 0)
                {
                    var speed = p.SpeedBps > 0
                        ? $" · {FormatBytes((long)p.SpeedBps)}{Loc.Get("L.Unit.PerSecond")}"
                        : "";
                    item.StatusText =
                        $"{p.Percent:0.0}% · {FormatBytes(p.DownloadedBytes)} / {FormatBytes(p.TotalBytes)}{speed}";
                }
                else
                {
                    // Total unknown: say so rather than letting the byte count be read as
                    // a percentage of nothing.
                    var speed = p.SpeedBps > 0
                        ? $" · {FormatBytes((long)p.SpeedBps)}{Loc.Get("L.Unit.PerSecond")}"
                        : "";
                    item.StatusText = Loc.Format("L.Queue.Status.Downloaded", FormatBytes(p.DownloadedBytes))
                        + $"{speed} · {Loc.Get("L.Queue.Status.TotalUnknown")}";
                }

                // The corner circle is driven from here for this page's operations: they have no
                // QueueService for OperationService's timer to read progress off.
                PublishOperationProgress();
            });

            // autoPurchase, like every other download path in the app. This screen was the
            // one caller passing false, and that single flag is why the same app downloads
            // from "Download IPA" but not from here: without it ipatool runs `download`
            // with no licence step, and the store answers "not purchased" (9610) for any
            // app whose licence record this Apple ID does not already hold. With it,
            // `download --purchase` claims the free licence first and proceeds; for an app
            // already owned the purchase is a no-op the tool reports as "already purchased".
            //
            // Nothing is bought silently by this: --purchase only ever obtains a free
            // licence, and Apple refuses it outright for a paid app, which surfaces as the
            // same "not purchased" message as before.
            // Only the byte transfer is inside the throttle. The lookups above are cheap and
            // holding a slot across them would idle a download slot on an HTTP round trip.
            using var slot = await _throttle.AcquireAsync(cts.Token).ConfigureAwait(true);

            item.StatusText = Loc.Get("L.Queue.Status.Connecting");

            var result = await _download.DownloadAsync(
                entry,
                autoPurchase: true,
                progress,
                destinationFolder: null,
                ct: cts.Token).ConfigureAwait(true);

            if (!result.Success || result.IpaPath is null)
            {
                item.StatusText = null;
                item.ErrorText = result.SessionExpired
                    ? Loc.Get("L.OnDevice.NeedLogin")
                    : result.LicenseRequired
                        ? Loc.Get("L.OnDevice.NotOwned")
                        : result.Error ?? Loc.Get("L.Error.DownloadFailed");

                // Apple has rejected the stored token, so the account shown in the header is
                // no longer real. Dropping it makes the page agree with the message it just
                // printed: asking someone to sign in while their address sits at the top of
                // the same window reads as a bug, and they retry instead of signing in.
                if (result.SessionExpired) HandleSessionExpired();

                if (!string.IsNullOrWhiteSpace(result.Detail))
                    AppLog.Warn($"On-device download failed: {result.Detail}");

                // "Not found" from a bundle-id request is the one failure the catalog can still
                // answer, so the near-name matches are offered instead of stopping here.
                if (!result.SessionExpired && !result.LicenseRequired && entry.AppStoreId <= 0)
                    OfferCatalogCandidates(item);

                return;
            }

            var finalPath = MoveToRequestedName(result.IpaPath, item.Name, AccountEmail);
            item.SavedPath = finalPath;
            item.Progress = 100;
            item.StatusText = Path.GetFileName(finalPath);

            // Ownership is keyed by store id, so record whichever numeric ID succeeded
            // (including one resolved automatically during download).
            var ownedId = entry.AppStoreId > 0 ? entry.AppStoreId : (result.ResolvedAppStoreId ?? 0);
            if (ownedId > 0) _settings.MarkOwned(ownedId);
            AppLog.Info($"On-device download OK: {finalPath}");
        }
        catch (OperationCanceledException)
        {
            item.StatusText = null;
            item.Progress = 0;
        }
        catch (Exception ex)
        {
            item.StatusText = null;
            item.ErrorText = Loc.Get("L.Error.Unknown");
            AppLog.Error("On-device download threw.", ex);
        }
        finally
        {
            item.IsDownloading = false;
            item.IsConnecting = false;
            item.IsFinalizing = false;
            item.Cancellation = null;

            ownOperation?.Finish(
                item.SavedPath is not null ? OperationState.Done
                : item.ErrorText is not null ? OperationState.Failed
                : OperationState.Cancelled,
                item.ErrorText ?? item.StatusText ?? "");

            PublishOperationProgress();
            OnPropertyChanged(nameof(CanMinimize));
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void Cancel(InstalledAppViewModel? item)
    {
        try
        {
            item?.Cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The download finished between the click and the cancel: nothing left to stop.
        }
    }

    // ─────────────────────────── uninstall ───────────────────────────

    [RelayCommand]
    private async Task UninstallAsync(InstalledAppViewModel? item)
    {
        if (item is null || TargetDevice is null || !item.CanUninstall || IsBatchRunning) return;

        var confirmed = ModernDialog.Confirm(
            Loc.Format("L.OnDevice.UninstallConfirmBody", item.Name, item.App.BundleId, DeviceName),
            Loc.Get("L.OnDevice.UninstallConfirmTitle"),
            ModernDialogType.Danger,
            isDestructive: true);
        if (!confirmed) return;

        item.IsUninstalling = true;
        item.ErrorText = null;
        item.StatusText = Loc.Get("L.OnDevice.Uninstalling");
        ErrorText = null;

        try
        {
            var result = await _install.UninstallAsync(TargetDevice.Udid, item.App.BundleId).ConfigureAwait(true);
            if (result.Success)
            {
                item.PropertyChanged -= OnRowPropertyChanged;
                Apps.Remove(item);
                if (ShowSelectedOnly && SelectedCount == 0)
                    ShowSelectedOnly = false;
                ApplyFilter();
                RefreshSelectionState();
                OnPropertyChanged(nameof(IsEmpty));
                BatchStatus = Loc.Format("L.OnDevice.Uninstalled", item.Name);
                NotifyToast(Loc.Get("L.OnDevice.Title"), BatchStatus, "✓");
                if (App.Services?.GetService(typeof(StatisticsService)) is StatisticsService stats)
                {
                    stats.RecordDeviceAction(
                        TargetDevice.Udid,
                        TargetDevice.Model,
                        "Uninstall",
                        $"Удалено приложение: {item.Name}",
                        item.App.BundleId,
                        new[] { item.Name },
                        succeeded: true);
                }
                if (IsCacheToolOpen && CacheGroups.Count > 0 && !IsCacheBusy)
                {
                    _ = ScanCacheInternalAsync(preserveResultBanner: false);
                }
            }
            else
            {
                item.ErrorText = result.Error ?? Loc.Get("L.OnDevice.UninstallFailed");
                item.StatusText = null;
                NotifyToast(Loc.Get("L.OnDevice.Title"), item.ErrorText, "✕");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Uninstall '{item.App.BundleId}' failed: {ex.Message}");
            item.ErrorText = Loc.Get("L.OnDevice.UninstallFailed");
            item.StatusText = null;
            NotifyToast(Loc.Get("L.OnDevice.Title"), item.ErrorText, "✕");
        }
        finally
        {
            item.IsUninstalling = false;
        }
    }

    [RelayCommand]
    private async Task UninstallSelectedAsync()
    {
        if (TargetDevice is null || IsBatchRunning) return;

        var targets = Apps.Where(a => a.IsSelected && a.CanUninstall).ToList();
        if (targets.Count == 0) return;

        var confirmed = ModernDialog.Confirm(
            Loc.Format("L.OnDevice.UninstallBatchConfirmBody", targets.Count, DeviceName),
            Loc.Get("L.OnDevice.UninstallBatchConfirmTitle"),
            ModernDialogType.Danger,
            isDestructive: true);
        if (!confirmed) return;

        IsBatchRunning = true;
        ErrorText = null;
        var udid = TargetDevice.Udid;
        var removed = 0;
        var failed = 0;

        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var row = targets[i];
                BatchStatus = Loc.Format("L.OnDevice.UninstallBatchRunning", i + 1, targets.Count);
                row.IsUninstalling = true;
                row.ErrorText = null;
                row.StatusText = Loc.Get("L.OnDevice.Uninstalling");

                try
                {
                    var res = await _install.UninstallAsync(udid, row.App.BundleId).ConfigureAwait(true);
                    if (res.Success)
                    {
                        removed++;
                        row.PropertyChanged -= OnRowPropertyChanged;
                        Apps.Remove(row);
                    }
                    else
                    {
                        failed++;
                        row.ErrorText = res.Error ?? Loc.Get("L.OnDevice.UninstallFailed");
                        row.StatusText = null;
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    AppLog.Warn($"Batch uninstall '{row.App.BundleId}' failed: {ex.Message}");
                    row.ErrorText = Loc.Get("L.OnDevice.UninstallFailed");
                    row.StatusText = null;
                }
                finally
                {
                    row.IsUninstalling = false;
                }
            }

            if (ShowSelectedOnly && SelectedCount == 0)
                ShowSelectedOnly = false;
            ApplyFilter();
            RefreshSelectionState();
            OnPropertyChanged(nameof(IsEmpty));

            BatchStatus = failed == 0
                ? Loc.Format("L.OnDevice.UninstallBatchDone", removed)
                : Loc.Format("L.OnDevice.UninstallBatchDoneWithErrors", removed, failed);

            NotifyToast(
                Loc.Get("L.OnDevice.Title"),
                BatchStatus,
                failed == 0 ? "✓" : (removed > 0 ? "⚠" : "✕"));

            if (removed > 0 && TargetDevice is not null && App.Services?.GetService(typeof(StatisticsService)) is StatisticsService stats)
            {
                var removedNames = targets.Where(t => !Apps.Contains(t)).Select(t => t.Name).ToList();
                stats.RecordDeviceAction(
                    TargetDevice.Udid,
                    TargetDevice.Model,
                    "Uninstall",
                    $"Удалены приложения ({removed} шт.)",
                    string.Join(", ", removedNames.Take(5)),
                    removedNames,
                    succeeded: failed == 0);
            }

            if (removed > 0 && IsCacheToolOpen && CacheGroups.Count > 0 && !IsCacheBusy)
            {
                _ = ScanCacheInternalAsync(preserveResultBanner: false);
            }
        }
        finally
        {
            IsBatchRunning = false;
        }
    }

    // ─────────────────────────── cache cleanup tool ───────────────────────────

    private CancellationTokenSource? _cacheCts;

    public ObservableCollection<CacheGroupItemViewModel> CacheGroups { get; } = new();

    [ObservableProperty]
    private bool _isCacheToolOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCacheBusy))]
    [NotifyPropertyChangedFor(nameof(CanCleanSelectedCache))]
    private bool _isScanningCache;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCacheBusy))]
    [NotifyPropertyChangedFor(nameof(CanCleanSelectedCache))]
    private bool _isClearingCache;

    public bool IsCacheBusy => IsScanningCache || IsClearingCache;

    [ObservableProperty]
    private double _cacheProgress;

    [ObservableProperty]
    private string _cacheStatusText = "";

    [ObservableProperty]
    private string? _cacheResultText;

    public long SelectedCacheBytes =>
        CacheGroups.Where(g => g.IsSelected && g.IsAvailable).Sum(g => g.Model.Bytes);

    public int SelectedCacheFiles =>
        CacheGroups.Where(g => g.IsSelected && g.IsAvailable).Sum(g => g.Model.FileCount);

    public string SelectedCacheTotalText => CacheGroups.Count == 0
        ? ""
        : Loc.Format("L.OnDevice.Cache.SelectedSummary", FormatBytes(SelectedCacheBytes), SelectedCacheFiles);

    public bool CanCleanSelectedCache =>
        !IsCacheBusy && CacheGroups.Any(g => g.IsSelected && g.IsAvailable && (g.Model.Bytes > 0 || g.Model.FileCount > 0));

    private void RefreshCacheSelectionSummary()
    {
        OnPropertyChanged(nameof(SelectedCacheBytes));
        OnPropertyChanged(nameof(SelectedCacheFiles));
        OnPropertyChanged(nameof(SelectedCacheTotalText));
        OnPropertyChanged(nameof(CanCleanSelectedCache));
    }

    [RelayCommand]
    private void ToggleCacheTool()
    {
        IsCacheToolOpen = !IsCacheToolOpen;
        if (IsCacheToolOpen && CacheGroups.Count == 0 && !IsScanningCache)
        {
            _ = ScanCacheAsync();
        }
    }

    [RelayCommand]
    private void CloseCacheTool()
    {
        IsCacheToolOpen = false;
    }

    [RelayCommand]
    private async Task ScanCacheAsync()
    {
        await ScanCacheInternalAsync(preserveResultBanner: false).ConfigureAwait(true);
    }

    private async Task ScanCacheInternalAsync(bool preserveResultBanner)
    {
        _cacheCts?.Cancel();
        _cacheCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cacheCts = cts;
        var ct = cts.Token;

        IsScanningCache = true;
        if (!preserveResultBanner) CacheResultText = null;
        CacheStatusText = Loc.Get("L.OnDevice.Cache.Scanning");
        CacheProgress = 0;

        try
        {
            var stageProgress = new Progress<string>(stage =>
            {
                if (!ReferenceEquals(_cacheCts, cts)) return;
                CacheStatusText = !string.IsNullOrWhiteSpace(stage)
                    ? Loc.Get(stage)
                    : Loc.Get("L.OnDevice.Cache.Scanning");
            });

            var installed = Apps.Select(a => a.App).ToList();
            var udid = TargetDevice?.Udid ?? "";
            if (installed.Count == 0 && !string.IsNullOrWhiteSpace(udid))
            {
                try
                {
                    installed = (await _install.GetInstalledAppsAsync(udid, ct).ConfigureAwait(true)).ToList();
                }
                catch (OperationCanceledException) { throw; }
                catch { /* proceed with staging, crash logs, and local caches */ }
            }

            var report = await _deviceCache.ScanAsync(udid, installed, stageProgress, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || !ReferenceEquals(_cacheCts, cts)) return;

            CacheGroups.Clear();
            foreach (var group in report.Groups)
            {
                CacheGroups.Add(new CacheGroupItemViewModel(group, RefreshCacheSelectionSummary));
            }

            CacheStatusText = Loc.Get("L.OnDevice.Cache.ScanDone");
            RefreshCacheSelectionSummary();
        }
        catch (OperationCanceledException)
        {
            // Superseded by another scan or device change.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_cacheCts, cts))
            {
                AppLog.Warn($"Cache scan failed: {ex.Message}");
                CacheStatusText = Loc.Get("L.OnDevice.Cache.ScanFailed");
            }
        }
        finally
        {
            if (ReferenceEquals(_cacheCts, cts))
            {
                IsScanningCache = false;
                RefreshCacheSelectionSummary();
            }
        }
    }

    [RelayCommand]
    private async Task CleanCacheAsync()
    {
        if (IsCacheBusy) return;

        var selected = CacheGroups
            .Where(g => g.IsSelected && g.IsAvailable && (g.Model.Bytes > 0 || g.Model.FileCount > 0))
            .Select(g => g.Model)
            .ToList();

        if (selected.Count == 0)
        {
            CacheStatusText = Loc.Get("L.OnDevice.Cache.NothingSelected");
            return;
        }

        if (_operations.HasRunning && selected.Any(g =>
                g.Kind is DeviceCacheKind.LocalDownloadedIpas or DeviceCacheKind.LocalAppCaches))
        {
            CacheStatusText = Loc.Get("L.Cache.BusyDownloading");
            return;
        }

        var selectedBytes = selected.Sum(g => g.Bytes);
        var selectedFiles = selected.Sum(g => g.FileCount);
        var confirmed = ModernDialog.Confirm(
            Loc.Format("L.OnDevice.Cache.ConfirmBody", FormatBytes(selectedBytes), selectedFiles),
            Loc.Get("L.OnDevice.Cache.ConfirmTitle"),
            ModernDialogType.Warning,
            isDestructive: true);
        if (!confirmed) return;

        _cacheCts?.Cancel();
        _cacheCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cacheCts = cts;
        var ct = cts.Token;

        IsClearingCache = true;
        CacheProgress = 0;
        CacheResultText = null;
        CacheStatusText = Loc.Get("L.OnDevice.Cache.Cleaning");

        try
        {
            var progress = new Progress<CleanupProgress>(p =>
            {
                if (!ReferenceEquals(_cacheCts, cts)) return;
                CacheProgress = p.Fraction * 100.0;
                CacheStatusText = Loc.Format("L.OnDevice.Cache.CleaningProgress", p.FilesDone, Math.Max(1, p.FilesTotal));
            });

            var udid = TargetDevice?.Udid ?? "";
            var result = await _deviceCache.CleanAsync(udid, selected, progress, ct).ConfigureAwait(true);
            if (!ReferenceEquals(_cacheCts, cts)) return;

            CacheProgress = 100;
            CacheResultText = result.SkippedFiles == 0
                ? Loc.Format("L.OnDevice.Cache.Done", FormatBytes(result.FreedBytes), result.DeletedFiles)
                : Loc.Format("L.OnDevice.Cache.DonePartial", FormatBytes(result.FreedBytes), result.DeletedFiles, result.SkippedFiles);

            NotifyToast(
                Loc.Get("L.OnDevice.Cache.Title"),
                CacheResultText,
                result.SkippedFiles == 0 ? "✓" : "⚠");

            if (!string.IsNullOrWhiteSpace(udid) && App.Services?.GetService(typeof(StatisticsService)) is StatisticsService stats)
            {
                stats.RecordDeviceAction(
                    udid,
                    TargetDevice?.Model,
                    "CacheClean",
                    "Очистка кэша",
                    CacheResultText ?? "",
                    selected.Select(g => Loc.Get(g.TitleKey)),
                    succeeded: result.SkippedFiles == 0);
            }

            IsClearingCache = false;
            await ScanCacheInternalAsync(preserveResultBanner: true).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_cacheCts, cts))
            {
                CacheStatusText = Loc.Get("L.OnDevice.Cache.ScanFailed");
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_cacheCts, cts))
            {
                AppLog.Warn($"Cache clean failed: {ex.Message}");
                CacheResultText = Loc.Get("L.OnDevice.Cache.Failed");
                NotifyToast(Loc.Get("L.OnDevice.Cache.Title"), CacheResultText, "✕");
            }
        }
        finally
        {
            if (ReferenceEquals(_cacheCts, cts))
            {
                IsClearingCache = false;
                RefreshCacheSelectionSummary();
            }
        }
    }

    internal static string FormatBytesPublic(long bytes) => FormatBytes(bytes);

    private static void NotifyToast(string title, string message, string icon = "✓")
    {
        if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
        {
            shell.ShowToast(title, message, icon);
        }
    }

    /// <summary>
    /// Clears the session the store just rejected and brings the whole page in line with it.
    ///
    /// Without this the header kept naming a signed-in Apple ID while each row asked the user
    /// to sign in — a contradiction that reads as a bug, so the natural response is to retry
    /// rather than to sign in, and every retry fails the same way.
    /// </summary>
    private void HandleSessionExpired()
    {
        if (!_auth.IsAuthenticated) return;

        _auth.InvalidateSession();

        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(AccountEmail));

        foreach (var row in Apps)
            row.OnSignInStateChanged(null);

        RefreshSelectionState();
        RefreshCloudBannerState();
    }

    // ─────────────────────────── cloud / offloaded apps tab ───────────────────────────

    private CancellationTokenSource? _cloudScanCts;
    private string? _cloudLoadedForUdid;
    private string? _cloudPurchasesCheckedForEmail;
    private CancellationTokenSource? _cloudPurchasesCts;
    private Operation? _lastCloudRestoreOperation;
    private string? _lastCloudRestoreDeviceUdid;
    private bool _suppressCloudSelectionRefresh;
    private System.Windows.Threading.DispatcherTimer? _cloudScanElapsedTimer;
    private System.Diagnostics.Stopwatch? _cloudScanStopwatch;
    private readonly List<CloudAppViewModel> _dismissedCloudItems = new();

    public ObservableCollection<CloudAppViewModel> CloudApps { get; } = new();
    public ObservableCollection<CloudAppViewModel> VisibleCloudApps { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveTabBusy))]
    [NotifyPropertyChangedFor(nameof(IsCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudAllAvailableEmptyHint))]
    [NotifyPropertyChangedFor(nameof(ShowCloudNoAppsEmptyHint))]
    [NotifyPropertyChangedFor(nameof(ShowCloudSignInBanner))]
    [NotifyPropertyChangedFor(nameof(ShowCloudReadyBanner))]
    [NotifyPropertyChangedFor(nameof(CanSignInAndInstallCloud))]
    [NotifyPropertyChangedFor(nameof(CloudNonBusyStatusText))]
    [NotifyCanExecuteChangedFor(nameof(SignInAndInstallCloudCommand))]
    private bool _isScanningCloud;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloudNonBusyStatusText))]
    private string _cloudScanStatusText = "";

    [ObservableProperty]
    private double _cloudScanProgress;

    [ObservableProperty]
    private bool _isCloudScanIndeterminate = true;

    [ObservableProperty]
    private string _cloudScanStepText = "";

    [ObservableProperty]
    private string _cloudScanFoundText = "";

    [ObservableProperty]
    private string _cloudScanPercentText = "";

    [ObservableProperty]
    private string _cloudScanElapsedText = "";

    public string? CloudNonBusyStatusText => IsScanningCloud ? null : CloudScanStatusText;

    private void StartCloudScanElapsedTimer()
    {
        _cloudScanStopwatch = System.Diagnostics.Stopwatch.StartNew();
        CloudScanElapsedText = Loc.Format("L.OnDevice.Cloud.ScanElapsed", "0:00");
        _cloudScanElapsedTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _cloudScanElapsedTimer.Tick -= OnCloudScanElapsedTick;
        _cloudScanElapsedTimer.Tick += OnCloudScanElapsedTick;
        _cloudScanElapsedTimer.Start();
    }

    private void StopCloudScanElapsedTimer()
    {
        _cloudScanStopwatch?.Stop();
        _cloudScanElapsedTimer?.Stop();
    }

    private void OnCloudScanElapsedTick(object? sender, EventArgs e)
    {
        if (!IsScanningCloud || _cloudScanStopwatch is null)
        {
            _cloudScanElapsedTimer?.Stop();
            return;
        }
        var elapsed = _cloudScanStopwatch.Elapsed;
        var formatted = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
            : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
        CloudScanElapsedText = Loc.Format("L.OnDevice.Cloud.ScanElapsed", formatted);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudAllAvailableEmptyHint))]
    [NotifyPropertyChangedFor(nameof(ShowCloudNoAppsEmptyHint))]
    [NotifyPropertyChangedFor(nameof(ShowCloudSignInBanner))]
    [NotifyPropertyChangedFor(nameof(ShowCloudReadyBanner))]
    private string? _cloudErrorText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOwnerAppleId))]
    [NotifyPropertyChangedFor(nameof(IsCloudOwnerMismatch))]
    [NotifyPropertyChangedFor(nameof(ShowCloudSignInBanner))]
    [NotifyPropertyChangedFor(nameof(ShowCloudReadyBanner))]
    [NotifyPropertyChangedFor(nameof(CloudOwnerHeadline))]
    [NotifyPropertyChangedFor(nameof(CloudOwnerHint))]
    private string? _detectedOwnerAppleId;

    [ObservableProperty]
    private bool _showAllCloudApps = true;

    [ObservableProperty]
    private string _cloudSearchText = "";

    partial void OnShowAllCloudAppsChanged(bool value)
    {
        if (!value)
        {
            _suppressCloudSelectionRefresh = true;
            try
            {
                foreach (var row in CloudApps)
                {
                    if (row.IsAvailableInAppStore)
                        row.IsSelected = false;
                }
            }
            finally
            {
                _suppressCloudSelectionRefresh = false;
            }
        }
        ApplyCloudFilter();
    }

    partial void OnCloudSearchTextChanged(string value) => ApplyCloudFilter();

    public int TotalCloudCount => CloudApps.Count;
    public int UnavailableCloudCount => CloudApps.Count(a => a.IsUnavailableInAppStore);
    public int DismissedCloudCount => _dismissedCloudItems.Count;
    public bool HasDismissedCloudApps => DismissedCloudCount > 0;

    public int CloudSelectedCount => VisibleCloudApps.Count(a => a.IsSelected);
    public bool HasVisibleCloudApps => VisibleCloudApps.Count > 0;
    public bool CanSignInAndInstallCloud => HasVisibleCloudApps && !IsScanningCloud;
    public bool HasCloudSelection => CloudSelectedCount > 0;
    public bool AreAllCloudSelected => VisibleCloudApps.Count > 0 && VisibleCloudApps.All(a => a.IsSelected);

    public string SelectAllCloudLabel =>
        AreAllCloudSelected ? Loc.Get("L.OnDevice.ClearSelection") : Loc.Get("L.OnDevice.SelectAll");

    public string CloudSummaryText =>
        Loc.Format("L.OnDevice.Cloud.Summary", TotalCloudCount, UnavailableCloudCount);

    public string CloudDismissedText =>
        Loc.Format("L.OnDevice.Cloud.DismissedCount", DismissedCloudCount);

    public bool IsCloudEmpty => !IsScanningCloud && VisibleCloudApps.Count == 0 && CloudErrorText is null;
    public bool ShowCloudAllAvailableEmptyHint => IsCloudEmpty && TotalCloudCount > 0 && !ShowAllCloudApps && UnavailableCloudCount == 0;
    public bool ShowCloudNoAppsEmptyHint => IsCloudEmpty && TotalCloudCount == 0;

    public bool HasOwnerAppleId => !string.IsNullOrWhiteSpace(DetectedOwnerAppleId);

    public bool IsCloudOwnerMismatch =>
        IsSignedIn
        && HasOwnerAppleId
        && !string.Equals(AccountEmail?.Trim(), DetectedOwnerAppleId?.Trim(), StringComparison.OrdinalIgnoreCase);

    public bool ShowCloudSignInBanner =>
        !IsScanningCloud
        && CloudErrorText is null
        && TotalCloudCount > 0
        && !ShowCloudAllAvailableEmptyHint
        && (!IsSignedIn || IsCloudOwnerMismatch);

    public bool ShowCloudReadyBanner =>
        !IsScanningCloud
        && CloudErrorText is null
        && TotalCloudCount > 0
        && !ShowCloudAllAvailableEmptyHint
        && IsSignedIn
        && !IsCloudOwnerMismatch;

    public string CloudOwnerHeadline => HasOwnerAppleId
        ? Loc.Format("L.OnDevice.Cloud.OwnerFound", DetectedOwnerAppleId!)
        : Loc.Get("L.OnDevice.Cloud.OwnerUnknown");

    public string CloudOwnerHint =>
        !IsSignedIn && HasOwnerAppleId ? Loc.Get("L.OnDevice.Cloud.OwnerFoundHint")
        : !IsSignedIn ? Loc.Get("L.OnDevice.Cloud.OwnerUnknownHint")
        : Loc.Format("L.OnDevice.Cloud.OwnerMismatchHint", AccountEmail ?? "");

    public string CloudReadyHeadline => !string.IsNullOrWhiteSpace(AccountEmail)
        ? Loc.Format("L.OnDevice.Cloud.ReadySignedIn", AccountEmail!)
        : Loc.Get("L.OnDevice.Cloud.Ready");

    public string CloudSignInButtonLabel => CloudSelectedCount > 0
        ? Loc.Format("L.OnDevice.Cloud.SignInAndInstallCount", CloudSelectedCount)
        : Loc.Get("L.OnDevice.Cloud.SignInAndInstall");

    public string CloudInstallSelectedLabel => AreAllCloudSelected
        ? Loc.Format("L.OnDevice.Cloud.InstallAllCount", CloudSelectedCount)
        : Loc.Format("L.OnDevice.Cloud.InstallSelectedCount", CloudSelectedCount);

    private void ResetCloudState()
    {
        StopCloudScanElapsedTimer();
        _cloudScanCts?.Cancel();
        _cloudScanCts?.Dispose();
        _cloudScanCts = null;
        _cloudPurchasesCts?.Cancel();
        _cloudPurchasesCts?.Dispose();
        _cloudPurchasesCts = null;
        _cloudLoadedForUdid = null;
        _cloudPurchasesCheckedForEmail = null;
        _dismissedCloudItems.Clear();

        foreach (var stale in CloudApps) stale.PropertyChanged -= OnCloudRowPropertyChanged;
        CloudApps.Clear();
        VisibleCloudApps.Clear();

        DetectedOwnerAppleId = null;
        CloudErrorText = null;
        CloudScanStatusText = "";
        CloudScanProgress = 0;
        CloudScanStepText = "";
        CloudScanFoundText = "";
        CloudScanPercentText = "";
        CloudScanElapsedText = "";
        CloudSearchText = "";
        RefreshCloudStateProperties();
    }

    private void RefreshCloudBannerState()
    {
        OnPropertyChanged(nameof(HasOwnerAppleId));
        OnPropertyChanged(nameof(IsCloudOwnerMismatch));
        OnPropertyChanged(nameof(ShowCloudSignInBanner));
        OnPropertyChanged(nameof(ShowCloudReadyBanner));
        OnPropertyChanged(nameof(CloudOwnerHeadline));
        OnPropertyChanged(nameof(CloudOwnerHint));
        OnPropertyChanged(nameof(CloudReadyHeadline));
        OnPropertyChanged(nameof(CloudSignInButtonLabel));
        OnPropertyChanged(nameof(CloudInstallSelectedLabel));
    }

    private void RefreshCloudStateProperties()
    {
        OnPropertyChanged(nameof(TotalCloudCount));
        OnPropertyChanged(nameof(UnavailableCloudCount));
        OnPropertyChanged(nameof(DismissedCloudCount));
        OnPropertyChanged(nameof(HasDismissedCloudApps));
        OnPropertyChanged(nameof(HasVisibleCloudApps));
        OnPropertyChanged(nameof(CanSignInAndInstallCloud));
        OnPropertyChanged(nameof(CloudSelectedCount));
        OnPropertyChanged(nameof(HasCloudSelection));
        OnPropertyChanged(nameof(AreAllCloudSelected));
        OnPropertyChanged(nameof(SelectAllCloudLabel));
        OnPropertyChanged(nameof(CloudSummaryText));
        OnPropertyChanged(nameof(CloudDismissedText));
        OnPropertyChanged(nameof(IsCloudEmpty));
        OnPropertyChanged(nameof(ShowCloudAllAvailableEmptyHint));
        OnPropertyChanged(nameof(ShowCloudNoAppsEmptyHint));
        SignInAndInstallCloudCommand.NotifyCanExecuteChanged();
        InstallSelectedCloudCommand.NotifyCanExecuteChanged();
        RefreshCloudBannerState();
    }

    [RelayCommand]
    private void CancelCloudScan()
    {
        _cloudScanCts?.Cancel();
        _cloudScanCts = null;
        StopCloudScanElapsedTimer();
        IsScanningCloud = false;
        CloudScanStatusText = "";
        CloudScanProgress = 0;
        CloudScanStepText = "";
        CloudScanFoundText = "";
        CloudScanPercentText = "";
        RefreshCloudStateProperties();
    }

    [RelayCommand]
    private async Task ScanCloudAppsAsync()
    {
        if (TargetDevice is null) return;

        _cloudScanCts?.Cancel();
        _cloudScanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cloudScanCts = cts;
        var ct = cts.Token;

        IsScanningCloud = true;
        CloudErrorText = null;
        CloudScanStatusText = Loc.Get("L.OnDevice.Cloud.StageCli");
        CloudScanProgress = 0;
        IsCloudScanIndeterminate = false;
        CloudScanStepText = Loc.Format("L.OnDevice.Cloud.ScanStep", 1, 7);
        CloudScanFoundText = "";
        CloudScanPercentText = "0%";
        StartCloudScanElapsedTimer();
        _dismissedCloudItems.Clear();

        foreach (var stale in CloudApps) stale.PropertyChanged -= OnCloudRowPropertyChanged;
        CloudApps.Clear();
        VisibleCloudApps.Clear();
        RefreshCloudStateProperties();

        var udid = TargetDevice.Udid;
        var deviceAppleId = TargetDevice.AppleId;

        try
        {
            var stageProgress = new Progress<string>(key =>
            {
                if (!ReferenceEquals(_cloudScanCts, cts)) return;
                if (!string.IsNullOrWhiteSpace(key) && string.IsNullOrWhiteSpace(CloudScanStepText))
                    CloudScanStatusText = Loc.Get(key);
            });

            var detailProgress = new Progress<CloudScanProgress>(p =>
            {
                if (!ReferenceEquals(_cloudScanCts, cts)) return;
                var total = Math.Max(1, p.TotalSteps);
                double pct;
                if (p.TotalToCheck is > 0 && p.CheckedCount is { } done)
                {
                    var frac = Math.Clamp((double)done / p.TotalToCheck.Value, 0, 1);
                    pct = ((p.Step - 1) + frac) / total * 100.0;
                    CloudScanStatusText = p.StageKey == "L.OnDevice.Cloud.StageStoreCheckCount"
                        ? Loc.Format(p.StageKey, done, p.TotalToCheck.Value)
                        : Loc.Format(p.StageKey, p.TotalToCheck.Value);
                }
                else
                {
                    pct = Math.Clamp((double)(p.Step - 0.5) / total * 100.0, 0, 99);
                    CloudScanStatusText = Loc.Get(p.StageKey);
                }

                IsCloudScanIndeterminate = p.IsIndeterminate;
                CloudScanProgress = pct;
                CloudScanPercentText = $"{Math.Round(pct):0}%";
                CloudScanStepText = Loc.Format("L.OnDevice.Cloud.ScanStep", Math.Clamp(p.Step, 1, total), total);
                CloudScanFoundText = p.FoundAppsCount > 0
                    ? Loc.Format("L.OnDevice.Cloud.ScanFoundApps", p.FoundAppsCount)
                    : "";
            });

            var result = await _cloudAppsService
                .ScanAsync(udid, deviceAppleId, stageProgress, ct, detailProgress)
                .ConfigureAwait(true);

            if (ct.IsCancellationRequested || !ReferenceEquals(_cloudScanCts, cts)) return;

            _cloudLoadedForUdid = udid;
            _cloudPurchasesCheckedForEmail = result.PurchasesCheckedForAccount;

            DetectedOwnerAppleId = result.DetectedOwnerAppleId;
            if (!string.IsNullOrWhiteSpace(result.DetectedOwnerAppleId))
                _devices.RememberAppleId(udid, result.DetectedOwnerAppleId!);

            _suppressCloudSelectionRefresh = true;
            try
            {
                foreach (var item in result.CloudApps)
                {
                    var row = new CloudAppViewModel(item);
                    row.PropertyChanged += OnCloudRowPropertyChanged;
                    CloudApps.Add(row);
                }
            }
            finally
            {
                _suppressCloudSelectionRefresh = false;
            }

            ApplyCloudFilter();

            CloudScanProgress = 100;
            CloudScanPercentText = "100%";

            if (!result.StoreCheckSucceeded && result.TotalCloudCount > 0)
            {
                CloudScanStatusText = Loc.Get("L.OnDevice.Cloud.StoreCheckOffline");
            }
            else
            {
                CloudScanStatusText = "";
            }

            // Show detected cloud apps immediately! Never hold the full-screen spinner
            // hostage while icons or purchase history load in the background.
            StopCloudScanElapsedTimer();
            IsScanningCloud = false;
            RefreshCloudStateProperties();

            // Kick off purchase history ownership check in parallel right away so the user sees
            // the detected cloud apps immediately with a smooth loading pill in place of the badge.
            if (_auth.IsAuthenticated && CloudApps.Count > 0 && result.PurchasesCheckedForAccount is null)
            {
                _ = RefreshCloudPurchaseOwnershipAsync();
            }

            _ = LoadCloudIconsAsync(udid, ct);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another scan or device switch.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_cloudScanCts, cts))
            {
                CloudErrorText = Loc.Get("L.OnDevice.LoadFailed");
                CloudScanStatusText = "";
                AppLog.Warn($"Cloud scan failed for {udid}: {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_cloudScanCts, cts))
            {
                StopCloudScanElapsedTimer();
                IsScanningCloud = false;
                RefreshCloudStateProperties();
            }
        }
    }

    private async Task RefreshCloudPurchaseOwnershipAsync()
    {
        if (CloudApps.Count == 0 || !_auth.IsAuthenticated) return;

        _cloudPurchasesCts?.Cancel();
        _cloudPurchasesCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cloudPurchasesCts = cts;
        var ct = cts.Token;

        var rows = CloudApps.ToList();
        var items = rows.Select(r => r.Item).ToList();

        foreach (var row in rows)
            row.IsCheckingPurchases = true;

        try
        {
            var checkedEmail = await _cloudAppsService
                .EnrichWithSignedInPurchasesAsync(items, forceRefresh: false, ct)
                .ConfigureAwait(true);

            if (ct.IsCancellationRequested || !ReferenceEquals(_cloudPurchasesCts, cts)) return;

            _cloudPurchasesCheckedForEmail = checkedEmail;
            foreach (var row in rows)
            {
                row.IsCheckingPurchases = false;
                row.NotifyOwnershipChanged();
            }
        }
        catch (OperationCanceledException) { /* superseded */ }
        catch (Exception ex)
        {
            AppLog.Debug(() => $"Cloud purchases refresh skipped: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_cloudPurchasesCts, cts))
            {
                foreach (var row in rows)
                {
                    if (row.IsCheckingPurchases)
                    {
                        row.IsCheckingPurchases = false;
                        row.NotifyOwnershipChanged();
                    }
                }
            }
        }
    }

    private void OnCloudRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_suppressCloudSelectionRefresh) return;
        if (e.PropertyName != nameof(CloudAppViewModel.IsSelected)) return;
        RefreshCloudStateProperties();
    }

    private void ApplyCloudFilter()
    {
        VisibleCloudApps.Clear();
        var filtered = CloudAppService.FilterCloudApps(
            CloudApps.Select(r => r.Item),
            ShowAllCloudApps,
            CloudSearchText);

        var byItem = CloudApps.ToDictionary(r => r.Item);
        foreach (var item in filtered)
        {
            if (byItem.TryGetValue(item, out var row))
                VisibleCloudApps.Add(row);
        }

        RefreshCloudStateProperties();
    }

    [RelayCommand]
    private void ShowAllCloudAppsMode() => ShowAllCloudApps = true;

    [RelayCommand]
    private void ToggleSelectAllCloud()
    {
        var select = !AreAllCloudSelected;
        _suppressCloudSelectionRefresh = true;
        try
        {
            foreach (var app in VisibleCloudApps.ToList())
                app.IsSelected = select;
        }
        finally
        {
            _suppressCloudSelectionRefresh = false;
        }

        RefreshCloudStateProperties();
    }

    [RelayCommand]
    private void RemoveFromCloudList(CloudAppViewModel? item)
    {
        if (item is null) return;

        item.PropertyChanged -= OnCloudRowPropertyChanged;
        _dismissedCloudItems.Add(item);
        CloudApps.Remove(item);
        VisibleCloudApps.Remove(item);
        RefreshCloudStateProperties();
    }

    [RelayCommand]
    private void RestoreDismissedCloud()
    {
        if (_dismissedCloudItems.Count == 0) return;

        foreach (var item in _dismissedCloudItems)
        {
            item.PropertyChanged -= OnCloudRowPropertyChanged;
            item.PropertyChanged += OnCloudRowPropertyChanged;
            if (!CloudApps.Contains(item))
                CloudApps.Add(item);
        }
        _dismissedCloudItems.Clear();
        ApplyCloudFilter();
    }

    [RelayCommand]
    private async Task UninstallCloudAppAsync(CloudAppViewModel? item)
    {
        if (item is null || TargetDevice is null || !item.CanUninstall) return;

        var confirmed = ModernDialog.Confirm(
            Loc.Format("L.OnDevice.UninstallConfirmBody", item.Name, item.BundleId, DeviceName),
            Loc.Get("L.OnDevice.UninstallConfirmTitle"),
            ModernDialogType.Danger,
            isDestructive: true);
        if (!confirmed) return;

        item.IsUninstalling = true;
        item.ErrorText = null;

        try
        {
            var result = await _install.UninstallAsync(TargetDevice.Udid, item.BundleId).ConfigureAwait(true);
            if (result.Success)
            {
                item.PropertyChanged -= OnCloudRowPropertyChanged;
                CloudApps.Remove(item);
                VisibleCloudApps.Remove(item);

                if (string.Equals(TargetDevice.Udid, _loadedForUdid, StringComparison.OrdinalIgnoreCase))
                {
                    var installedMatch = Apps.FirstOrDefault(a =>
                        string.Equals(a.BundleId, item.BundleId, StringComparison.OrdinalIgnoreCase));
                    if (installedMatch is not null)
                    {
                        installedMatch.PropertyChanged -= OnRowPropertyChanged;
                        Apps.Remove(installedMatch);
                        ApplyFilter();
                        RefreshSelectionState();
                        OnPropertyChanged(nameof(IsEmpty));
                    }
                }

                RefreshCloudStateProperties();
                var msg = Loc.Format("L.OnDevice.Uninstalled", item.Name);
                NotifyToast(Loc.Get("L.OnDevice.Title"), msg, "✓");

                if (App.Services?.GetService(typeof(StatisticsService)) is StatisticsService stats)
                {
                    stats.RecordDeviceAction(
                        TargetDevice.Udid,
                        TargetDevice.Model,
                        "Uninstall",
                        $"Удалено приложение: {item.Name}",
                        item.BundleId,
                        new[] { item.Name },
                        succeeded: true);
                }
            }
            else
            {
                item.ErrorText = result.Error ?? Loc.Get("L.OnDevice.UninstallFailed");
                NotifyToast(Loc.Get("L.OnDevice.Title"), item.ErrorText, "✕");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Cloud uninstall '{item.BundleId}' failed: {ex.Message}");
            item.ErrorText = Loc.Get("L.OnDevice.UninstallFailed");
            NotifyToast(Loc.Get("L.OnDevice.Title"), item.ErrorText, "✕");
        }
        finally
        {
            item.IsUninstalling = false;
        }
    }

    private List<AppEntry> BuildCloudRestoreEntries()
    {
        var chosen = VisibleCloudApps.Where(a => a.IsSelected).ToList();
        if (chosen.Count == 0)
        {
            var priority = VisibleCloudApps.Where(a => !a.IsAvailableInAppStore).ToList();
            chosen = priority.Count > 0 ? priority : VisibleCloudApps.ToList();
        }

        var udid = TargetDevice?.Udid;
        var entries = new List<AppEntry>(chosen.Count);
        foreach (var row in chosen)
        {
            var entry = row.ToRestoreEntry();
            if (entry.CachedIconPath is null && !string.IsNullOrWhiteSpace(udid))
                entry.CachedIconPath = _install.GetCachedDeviceIconPath(udid, row.BundleId);
            entries.Add(entry);
        }
        return entries;
    }

    [RelayCommand(CanExecute = nameof(CanSignInAndInstallCloud))]
    private void SignInAndInstallCloud()
    {
        if (TargetDevice is null) return;

        var entries = BuildCloudRestoreEntries();
        if (entries.Count == 0) return;

        CancelBackgroundCloudWork();
        _navigator?.GoToLoginForCloudRestore(
            new CloudRestoreRequest(TargetDevice, DetectedOwnerAppleId, entries));
    }

    [RelayCommand(CanExecute = nameof(HasCloudSelection))]
    private void InstallSelectedCloud()
    {
        if (TargetDevice is null) return;

        var entries = BuildCloudRestoreEntries();
        if (entries.Count == 0) return;

        if (!_auth.IsAuthenticated)
        {
            SignInAndInstallCloud();
            return;
        }

        StartCloudRestoreOperation(TargetDevice, entries);
    }

    /// <summary>
    /// Starts a standard install queue operation for the given cloud apps on
    /// <paramref name="device"/> so progress, cancellation, minimizing, and the
    /// corner operations circle behave identically to every other install run.
    /// </summary>
    public void StartCloudRestoreOperation(Device device, IReadOnlyList<AppEntry> entries)
    {
        if (entries.Count == 0) return;

        // Stop any background cloud scan or full purchase-history scan before starting
        // downloads so ipatool list-purchases cannot compete for Apple API rate limits or cookies.
        CancelBackgroundCloudWork();

        AppLog.Info($"Cloud restore: queuing {entries.Count} app(s) for {device.Name}");

        var operation = _operations.StartQueueOperation(
            OperationKind.Install,
            Page.OnDevice,
            Loc.Get("L.OnDevice.Cloud.OpTitle"),
            device.Name,
            device,
            q => q.Build(entries, device));

        _lastCloudRestoreOperation = operation;
        _lastCloudRestoreDeviceUdid = device.Udid;

        _navigator?.GoToOperation(operation);
    }

    private void PruneCompletedCloudRestoreApps()
    {
        if (_lastCloudRestoreOperation?.Queue is not { } queue ||
            TargetDevice is null ||
            !string.Equals(TargetDevice.Udid, _lastCloudRestoreDeviceUdid, StringComparison.OrdinalIgnoreCase))
            return;

        var doneBundles = queue.Items
            .Where(i => i.Stage == QueueStage.Done && !string.IsNullOrWhiteSpace(i.App.BundleId))
            .Select(i => i.App.BundleId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (doneBundles.Count == 0) return;

        var removed = false;
        foreach (var row in CloudApps.Where(r => doneBundles.Contains(r.BundleId)).ToList())
        {
            row.PropertyChanged -= OnCloudRowPropertyChanged;
            CloudApps.Remove(row);
            VisibleCloudApps.Remove(row);
            removed = true;
        }

        if (removed)
            RefreshCloudStateProperties();
    }

    private async Task LoadCloudIconsAsync(string udid, CancellationToken ct)
    {
        var rows = CloudApps.ToList();
        if (rows.Count == 0) return;

        Dictionary<string, byte[]> icons;
        try
        {
            icons = await _install
                .GetAppIconsAsync(udid, rows.Select(r => r.BundleId).ToList(), ct)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch { return; }

        foreach (var row in rows)
        {
            if (ct.IsCancellationRequested) return;
            if (!icons.TryGetValue(row.BundleId, out var png)) continue;

            try
            {
                var image = new BitmapImage();
                using (var stream = new MemoryStream(png))
                {
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 80;
                    image.StreamSource = stream;
                    image.EndInit();
                }
                image.Freeze();
                row.Icon = image;
            }
            catch { /* keep letter tile fallback */ }
        }
    }

    /// <summary>
    /// What happens to work in flight when the user navigates away.
    ///
    /// With multitasking on the downloads are left running: they are registered as an operation,
    /// so the corner circle keeps showing them and "return" comes back to this page - the whole
    /// point of the mode. Cancelling here was what made this screen the exception, where walking
    /// away silently threw a half-finished download away.
    ///
    /// With multitasking off there is no corner circle, so a download left running would be
    /// invisible and unstoppable, and cancelling is still the honest thing to do.
    /// </summary>
    private void CancelBackgroundCloudWork()
    {
        try { _cloudScanCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _cloudPurchasesCts?.Cancel(); } catch (ObjectDisposedException) { }
        StopCloudScanElapsedTimer();
        if (IsScanningCloud)
        {
            IsScanningCloud = false;
            RefreshCloudStateProperties();
        }
    }

    private void LeavePage()
    {
        SaveViewPreferences();
        CancelBackgroundCloudWork();

        if (_operations.MultitaskingEnabled && _operation is { IsRunning: true })
        {
            AppLog.Info("On-device: left the page with downloads still running in the background");
            return;
        }

        CancelAll();
    }

    /// <summary>Stops every transfer in flight, including the batch that started them.</summary>
    private void CancelAll()
    {
        try { _batchCts?.Cancel(); }
        catch (ObjectDisposedException) { /* the batch finished on its own */ }

        foreach (var app in Apps)
            Cancel(app);
    }

    // ─────────────────────────── helpers ───────────────────────────

    /// <summary>
    /// Turns an installed app into a catalog entry the downloader can use.
    ///
    /// Prefers the store id the device itself reported: it identifies the exact app, while
    /// a bundle-id lookup can come back empty for apps that were renamed or pulled from
    /// the store in the user's region.
    /// </summary>
    /// <summary>
    /// Fills in the home-screen icons for the rows already on screen.
    ///
    /// Decoding happens here rather than in the service because a BitmapImage belongs to the
    /// UI layer; each one is frozen so the list can scroll without re-decoding it.
    /// </summary>
    private async Task LoadIconsAsync(string udid)
    {
        var rows = Apps.ToList();
        if (rows.Count == 0) return;

        var icons = await _install
            .GetAppIconsAsync(udid, rows.Select(r => r.BundleId).ToList())
            .ConfigureAwait(true);

        foreach (var row in rows)
        {
            if (!icons.TryGetValue(row.BundleId, out var png)) continue;

            try
            {
                var image = new BitmapImage();
                using (var stream = new MemoryStream(png))
                {
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    // Decoded at tile size: the artwork is up to 180 px square and the row
                    // shows it at 40, so full-size bitmaps would be wasted memory per app.
                    image.DecodePixelWidth = 80;
                    image.StreamSource = stream;
                    image.EndInit();
                }
                image.Freeze();
                row.Icon = image;
            }
            catch
            {
                // A single unreadable icon leaves that row on its letter tile.
            }
        }
    }

    /// <summary>
    /// Queues one resolved app onto the transfer being assembled, starting a new operation
    /// when there is no live one to append to.
    ///
    /// Appending matters: the user resolves ambiguous apps one at a time, and a new
    /// operation per chip would split one transfer into several competing for the same
    /// device instead of the single batch they asked for.
    /// </summary>
    private void QueueTransfer(AppEntry entry, Device destination)
    {
        // The "pick a match" notice has been acted on, so it goes now. ErrorText is otherwise
        // only cleared by a reload, which would leave the banner asking for matches that have
        // already been chosen.
        if (Apps.All(a => !a.HasCandidates)) ErrorText = null;

        // The destination check is what stops apps landing in the wrong batch.
        //
        // When every selected app needs a catalog match, TransferSelected returns before
        // starting an operation, so _pendingTransfer still points at whatever ran last — which
        // may be a transfer to a different device that is still going. The candidate chips
        // captured their own destination when they were offered, so the old test appended to
        // that unrelated batch: the item did go to the right device, but it was filed under an
        // operation titled for another one, where the user had no reason to look for it.
        if (_pendingTransfer is { IsRunning: true, Queue: not null } pending
            && _pendingTransferTo?.Udid == destination.Udid)
        {
            pending.Queue.Add(entry, destination);
            AppLog.Info($"Transfer: appended \"{entry.Name}\" to the pending batch " +
                        $"({pending.Queue.Items.Count} app(s) queued)");
            _navigator?.GoToOperation(pending);
            return;
        }

        _pendingTransfer = _operations.StartQueueOperation(
            OperationKind.Transfer,
            Page.OnDevice,
            Loc.Get("L.Ops.Kind.Transfer"),
            $"{DeviceName} → {destination.Name}",
            TargetDevice,
            q => q.Add(entry, destination));

        _pendingTransferTo = destination;

        _navigator?.GoToOperation(_pendingTransfer);
    }

    /// <summary>
    /// Shows the catalog apps whose names resemble this one, each able to proceed with its own
    /// store id. Does nothing when the catalog has no near match.
    /// </summary>
    /// <param name="transferTo">
    /// When set, picking a candidate queues a transfer to that device; otherwise it downloads
    /// the app to a folder. Without this the chips offered during a transfer would quietly do
    /// something else — save a file — instead of the install the user asked for.
    /// </param>
    private void OfferCatalogCandidates(InstalledAppViewModel item, Device? transferTo = null)
    {
        var candidates = _catalog.FindLocalCandidatesByName(item.Name);
        if (candidates.Count == 0) return;

        item.ShowCandidates(candidates.Select(entry => new CatalogCandidateViewModel(
            entry,
            new AsyncRelayCommand(() =>
            {
                if (transferTo is null)
                    return DownloadCoreAsync(item, CatalogEntryFor(item.App, entry));

                item.ClearCandidates();
                item.ErrorText = null;
                QueueTransfer(CatalogEntryFor(item.App, entry), transferTo);
                return Task.CompletedTask;
            }))));

        item.ErrorText = Loc.Get("L.OnDevice.PickCatalogMatch");
        AppLog.Info($"On-device: offering {candidates.Count} catalog match(es) for \"{item.Name}\" ({item.BundleId})");
    }

    /// <summary>
    /// The download request for an installed app addressed by a catalog entry's store id.
    ///
    /// The catalog's own name is carried, not the device's, so the log and the queue name the
    /// app that was actually requested; the saved file is still named after the device's app
    /// by the caller.
    /// </summary>
    private static AppEntry CatalogEntryFor(InstalledApp app, AppEntry catalogEntry) => new()
    {
        Name = catalogEntry.Name,
        AppStoreId = catalogEntry.AppStoreId,
        // The device's bundle id is deliberately not substituted here: it is the identifier the
        // store has just refused, and the downloader falls back to the bundle id when an id
        // request fails, which would resend the request that already failed.
        BundleId = catalogEntry.BundleId,
        LatestVersion = catalogEntry.LatestVersion ?? app.Version,
    };

    private async Task<AppEntry?> ResolveEntryAsync(InstalledApp app, CancellationToken ct)
    {
        if (app.StoreItemId is > 0)
        {
            var byId = await _catalog.LookupByAppStoreIdAsync(app.StoreItemId.Value, ct).ConfigureAwait(true);
            if (byId.Count > 0) return byId[0];

            // Delisted in this region: the id is still valid for a download that only needs
            // the numeric id, so fall back to a minimal entry rather than giving up.
            return new AppEntry
            {
                Name = app.Name,
                AppStoreId = app.StoreItemId.Value,
                BundleId = app.BundleId,
                LatestVersion = app.Version,
            };
        }

        // A recorded bundle -> store id pair comes before any network lookup: these are the
        // apps the lookup API cannot answer for at all (pulled from every storefront), so
        // asking first would only add a round trip before the same "not found" that used to
        // send the download back out as "-b com.inv.gen".
        if (_catalog.FindKnownAppStoreId(app.BundleId) is { } knownId)
        {
            AppLog.Info(
                $"On-device: {app.BundleId} has no store id of its own; using the known " +
                $"App Store id {knownId} instead of the bundle id");

            // The device's name and version are kept: they describe the app the user is
            // looking at, and only the identifier was missing.
            return new AppEntry
            {
                Name = app.Name,
                AppStoreId = knownId,
                // Left unset on purpose. The downloader falls back to the bundle id when an
                // id request fails, and this is the identifier the store has already refused.
                BundleId = null,
                LatestVersion = app.Version,
            };
        }

        var byBundle = await _catalog.SearchByBundleIdAsync(app.BundleId, ct).ConfigureAwait(true);
        if (byBundle.Count > 0) return byBundle[0];

        // The bundled catalog is a "name: id" list with no bundle identifiers in it, so an app
        // listed there cannot be reached by the only identifier a device provides. Prefer an
        // exact normalized name, even when several looser candidates exist. This is the same id
        // the working "Download IPA" page receives when the user selects that catalog row.
        //
        // In particular, an installed app called "Онлайн" must select the catalog entry named
        // "Онлайн" instead of retrying its now-unlisted bundle id. Falling back only to a unique
        // fuzzy match missed that case whenever several unrelated entries also contained the word.
        var candidates = _catalog.FindLocalCandidatesByName(app.Name)
            .Where(c => string.IsNullOrWhiteSpace(c.BundleId)
                        || string.IsNullOrWhiteSpace(app.BundleId)
                        || string.Equals(c.BundleId.Trim(), app.BundleId.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        var exact = candidates.FirstOrDefault(candidate =>
            string.Equals(NormalizeAppName(candidate.Name), NormalizeAppName(app.Name),
                StringComparison.OrdinalIgnoreCase));
        var resolved = exact
                       ?? (candidates.Count == 1 ? candidates[0] : null)
                       ?? _catalog.FindLocalUniqueByBundleTokens(app.BundleId);
        if (resolved is not null)
        {
            AppLog.Info(
                $"On-device: {app.BundleId} is not listed; using catalog id {resolved.AppStoreId} " +
                $"for \"{resolved.Name}\" instead of the bundle id");
            return CatalogEntryFor(app, resolved);
        }

        // Nothing in any storefront and no id from the device. The App Store can still hand
        // over an app the account owns when asked by bundle identifier, so the attempt is
        // made instead of refusing on the strength of a catalog that is merely incomplete:
        // the lookup API hides apps pulled from sale, apps restricted by region and apps
        // that were never listed publicly, all of which stay downloadable for their owner.
        AppLog.Info($"On-device: {app.BundleId} is not in the catalog; trying the bundle id directly");
        return new AppEntry
        {
            Name = app.Name,
            AppStoreId = 0,
            BundleId = app.BundleId,
            LatestVersion = app.Version,
        };
    }

    private static string NormalizeAppName(string name)
    {
        var normalized = new string(name
            .Where(character => char.IsLetterOrDigit(character) || char.IsWhiteSpace(character))
            .Select(char.ToLowerInvariant)
            .ToArray());
        return string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Renames the finished IPA to "App name - account.ipa" in the chosen folder.
    ///
    /// On failure the original file is kept and its path returned: a rename problem must
    /// not lose a download that already succeeded.
    /// </summary>
    private string MoveToRequestedName(string downloadedPath, string appName, string? account)
    {
        try
        {
            var baseName = string.IsNullOrWhiteSpace(account)
                ? appName
                : $"{appName} - {account}";

            // Created before the uniqueness check so that check runs against the real folder.
            Directory.CreateDirectory(DestinationFolder);

            var target = Path.Combine(DestinationFolder, SanitizeFileName(baseName) + ".ipa");
            target = MakeUnique(target);

            // Move, not copy: File.Move across volumes is handled by the runtime, and a
            // copy would leave a duplicate of a multi-gigabyte file behind.
            File.Move(downloadedPath, target);
            return target;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not rename to the requested name, keeping {downloadedPath}: {ex.Message}");
            return downloadedPath;
        }
    }

    /// <summary>
    /// Strips only what a filename cannot contain, keeping letters of any alphabet and the
    /// "@" of the Apple ID, so the name stays the readable one the user asked for.
    /// </summary>
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name
            .Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)
            .ToArray();

        var cleaned = new string(chars).Trim();

        // Windows also rejects a trailing dot or space.
        cleaned = cleaned.TrimEnd('.', ' ');

        // Leave room for the extension, the folder and the " (2)" suffix.
        if (cleaned.Length > 150) cleaned = cleaned[..150].TrimEnd('.', ' ');

        return cleaned.Length == 0 ? "app" : cleaned;
    }

    private static string MakeUnique(string path)
    {
        if (!File.Exists(path)) return path;

        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{name} ({Guid.NewGuid():N}){ext}");
    }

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
