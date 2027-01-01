using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;
using Microsoft.Win32;
using QRCoder;

namespace IPAStudio.App.ViewModels;

public sealed partial class TransferRowViewModel : ObservableObject
{
    public string TransferId { get; }
    public string FileName { get; }
    public DataTransferDirection Direction { get; }
    public string? TextContent { get; private set; }
    public bool IsText => !string.IsNullOrWhiteSpace(TextContent);
    public bool IsUrl =>
        IsText &&
        Uri.TryCreate(TextContent!.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public string DirectionGlyph =>
        IsText ? "\uE8BD"
        : Direction == DataTransferDirection.Incoming ? "\uE896" : "\uE898";

    [ObservableProperty] private long _transferredBytes;
    [ObservableProperty] private long _totalBytes;
    [ObservableProperty] private double _bytesPerSecond;
    [ObservableProperty] private DataTransferState _state;
    [ObservableProperty] private string? _savedPath;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _sourceDevice;
    [ObservableProperty] private string? _targetDevice;

    public string RouteText =>
        !string.IsNullOrWhiteSpace(SourceDevice) && !string.IsNullOrWhiteSpace(TargetDevice)
            ? $"{SourceDevice} → {TargetDevice}"
            : Direction == DataTransferDirection.Incoming
                ? Loc.Get("L.DataTransfer.DirIncoming")
                : Loc.Get("L.DataTransfer.DirOutgoing");

    public double ProgressPercent =>
        TotalBytes > 0 ? Math.Clamp(100.0 * TransferredBytes / TotalBytes, 0, 100)
        : State == DataTransferState.Completed ? 100.0 : 0.0;

    public bool IsInProgress => State == DataTransferState.InProgress;
    public bool IsCompleted => State == DataTransferState.Completed;
    public bool IsFailed => State is DataTransferState.Failed or DataTransferState.Cancelled;
    public bool CanReveal => IsCompleted && !string.IsNullOrWhiteSpace(SavedPath) && File.Exists(SavedPath);

    public string DetailText
    {
        get
        {
            var route = RouteText;

            return State switch
            {
                DataTransferState.Completed => $"{route} · {FormatBytes(TotalBytes > 0 ? TotalBytes : TransferredBytes)} · {Loc.Get("L.DataTransfer.StateDone")}",
                DataTransferState.Failed => $"{route} · {Loc.Get("L.DataTransfer.StateFailed")}" +
                                            (string.IsNullOrWhiteSpace(ErrorMessage) ? "" : $" ({ErrorMessage})"),
                DataTransferState.Cancelled => $"{route} · {Loc.Get("L.DataTransfer.StateCancelled")}",
                _ => $"{route} · {(int)Math.Round(ProgressPercent)}% · {FormatBytes(TransferredBytes)} / {FormatBytes(TotalBytes)}" +
                     (BytesPerSecond > 1 ? $" · {FormatBytes((long)BytesPerSecond)}/с" : ""),
            };
        }
    }

    public TransferRowViewModel(DataTransferProgressEvent ev)
    {
        TransferId = ev.TransferId;
        FileName = ev.FileName;
        Direction = ev.Direction;
        Update(ev);
    }

    public void Update(DataTransferProgressEvent ev)
    {
        TransferredBytes = ev.TransferredBytes;
        TotalBytes = ev.TotalBytes;
        BytesPerSecond = ev.BytesPerSecond;
        State = ev.State;
        if (!string.IsNullOrWhiteSpace(ev.SavedPath))
            SavedPath = ev.SavedPath;
        if (!string.IsNullOrWhiteSpace(ev.SourceDevice))
            SourceDevice = ev.SourceDevice;
        if (!string.IsNullOrWhiteSpace(ev.TargetDevice))
            TargetDevice = ev.TargetDevice;
        if (!string.IsNullOrWhiteSpace(ev.TextContent))
            TextContent = ev.TextContent;
        ErrorMessage = ev.ErrorMessage;

        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(IsInProgress));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(CanReveal));
        OnPropertyChanged(nameof(IsText));
        OnPropertyChanged(nameof(IsUrl));
        OnPropertyChanged(nameof(DirectionGlyph));
        OnPropertyChanged(nameof(RouteText));
        OnPropertyChanged(nameof(DetailText));
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} Б";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} КБ";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} МБ";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} ГБ";
    }
}

public sealed partial class SavedPeerItemViewModel : ObservableObject
{
    private readonly Action<SavedPeerItemViewModel, bool>? _onAutoApproveChanged;

    public string PeerId { get; }
    public string PeerName { get; }
    public string RawCode { get; }
    public string FormattedCode => PeerTransferService.FormatCode(RawCode);
    public bool IsTrusted { get; }
    public string LastConnectedText { get; }
    public bool HasCode => !string.IsNullOrWhiteSpace(RawCode);

    [ObservableProperty] private bool _autoApprove;

    partial void OnAutoApproveChanged(bool value) => _onAutoApproveChanged?.Invoke(this, value);

    public SavedPeerItemViewModel(
        string peerId,
        string peerName,
        string rawCode,
        DateTimeOffset lastConnectedAt,
        bool isTrusted,
        bool autoApprove,
        Action<SavedPeerItemViewModel, bool>? onAutoApproveChanged = null)
    {
        PeerId = peerId;
        PeerName = string.IsNullOrWhiteSpace(peerName) ? "Windows PC" : peerName;
        RawCode = PeerTransferService.NormalizeCode(rawCode);
        IsTrusted = isTrusted;
        _autoApprove = autoApprove;
        _onAutoApproveChanged = onAutoApproveChanged;
        LastConnectedText = lastConnectedAt.ToLocalTime().ToString("dd.MM HH:mm");
    }
}

public sealed partial class LanPeerItemViewModel : ObservableObject
{
    public string ClientId { get; }
    public string Name { get; }
    public string Platform { get; }
    public string ColorHex { get; }
    public bool IsMobile { get; }
    public bool IsAll { get; }
    public Brush AccentBrush { get; }
    public Brush SoftBrush { get; }

    public string DeviceGlyph =>
        IsAll ? "\uE774"
        : IsMobile ? "\uE8EA"
        : "\uE7F4";

    [ObservableProperty] private bool _isSelected;

    public LanPeerItemViewModel(string clientId, string name, string platform, string colorHex, bool isMobile, bool isAll, bool isSelected)
    {
        ClientId = clientId;
        Name = name;
        Platform = platform;
        ColorHex = colorHex;
        IsMobile = isMobile;
        IsAll = isAll;
        _isSelected = isSelected;

        Color parsed;
        try { parsed = (Color)ColorConverter.ConvertFromString(colorHex); }
        catch { parsed = Color.FromRgb(0, 122, 255); }

        var accent = new SolidColorBrush(parsed);
        accent.Freeze();
        AccentBrush = accent;

        var soft = new SolidColorBrush(Color.FromArgb(34, parsed.R, parsed.G, parsed.B));
        soft.Freeze();
        SoftBrush = soft;
    }
}

public sealed partial class DataTransferViewModel : ObservableObject, IPageAware
{
    private readonly LocalWebTransferService _lanService;
    private readonly PeerTransferService _peerService;
    private readonly SettingsService _settings;
    private readonly OperationService _operations;
    private INavigator? _navigator;
    private PeerConnectionRequest? _pendingRequest;
    private CancellationTokenSource? _peerBatchCts;
    private Operation? _activePeerOperation;
    private long _batchCompletedBytesBeforeCurrent;
    private long _batchTotalBytes;
    private int _batchTotalFiles;
    private int _batchCurrentIndex;
    private string _batchCurrentFileName = string.Empty;
    private bool _batchIsOutgoing;
    private string? _activeIncomingTransferId;

    // ===== In-app Remote Control state =====
    private RemoteControlHostSession? _rcHostSession;
    private RemoteControlRelayTransport? _rcHostRelay;
    private RemoteControlChannel? _rcHostDirect;
    private Views.RemoteControlHostBanner? _rcHostBanner;
    private RemoteControlViewerSession? _rcViewerSession;
    private RemoteControlRelayTransport? _rcViewerRelay;
    private RemoteControlChannel? _rcViewerDirect;
    private Views.RemoteControlViewerWindow? _rcViewerWindow;
    private string? _pendingOutgoingRcRequestId;
    private TaskCompletionSource<(System.Net.Sockets.TcpClient Client, byte[] Key)>? _pendingIncomingRcTcp;

    [ObservableProperty] private bool _remoteControlAllowIncoming = true;
    [ObservableProperty] private int _remoteControlQualityIndex;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrustedRemotePeers))]
    [NotifyPropertyChangedFor(nameof(TrustedRemotePeersText))]
    private int _trustedRemotePeersCount;

    public bool HasTrustedRemotePeers => TrustedRemotePeersCount > 0;
    public string TrustedRemotePeersText => Loc.Format("L.RC.TrustedCount", TrustedRemotePeersCount);
    public bool IsRemoteControlBusy => _rcHostSession is not null || _rcViewerSession is not null || _pendingOutgoingRcRequestId is not null;

    public ObservableCollection<SavedPeerItemViewModel> SavedPeers { get; } = new();
    public bool HasSavedPeers => SavedPeers.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLanTab))]
    [NotifyPropertyChangedFor(nameof(IsInternetTab))]
    private int _selectedTabIndex;

    public bool IsLanTab => SelectedTabIndex == 0;
    public bool IsInternetTab => SelectedTabIndex == 1;

    // ===== Shared settings =====
    [ObservableProperty] private string _saveDirectory = string.Empty;
    [ObservableProperty] private string _toastHint = string.Empty;
    public bool HasToastHint => !string.IsNullOrWhiteSpace(ToastHint);

    // ===== Tab 1: Local Web Server =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerButtonText))]
    [NotifyPropertyChangedFor(nameof(ServerStatusLabel))]
    private bool _isServerRunning;

    [ObservableProperty] private string _serverUrl = string.Empty;
    [ObservableProperty] private BitmapImage? _qrCodeImage;
    [ObservableProperty] private string _lanTextInput = string.Empty;
    [ObservableProperty] private string _peerTextInput = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectedLanPeers))]
    [NotifyPropertyChangedFor(nameof(ConnectedLanPeersBadge))]
    private int _connectedLanPeersCount;

    public bool HasConnectedLanPeers => IsServerRunning && ConnectedLanPeersCount > 0;
    public string ConnectedLanPeersBadge => Loc.Format("L.DataTransfer.Lan.PeersCount", ConnectedLanPeersCount + 1);

    public string ServerButtonText => IsServerRunning
        ? Loc.Get("L.DataTransfer.Lan.StopServer")
        : Loc.Get("L.DataTransfer.Lan.StartServer");

    public string ServerStatusLabel => IsServerRunning
        ? Loc.Get("L.DataTransfer.Lan.StatusRunning")
        : Loc.Get("L.DataTransfer.Lan.StatusStopped");

    public ObservableCollection<SharedLocalFile> SharedFiles { get; } = new();
    public ObservableCollection<LanPeerItemViewModel> ConnectedLanPeers { get; } = new();
    public ObservableCollection<TransferRowViewModel> LanTransfers { get; } = new();
    public bool HasSharedFiles => SharedFiles.Count > 0;
    public bool HasLanTransfers => LanTransfers.Count > 0;
    public bool HasIndividualLanPeers => ConnectedLanPeers.Count > 1;
    [ObservableProperty] private string _selectedLanTargetId = "all";
    [ObservableProperty] private string _selectedLanTargetName = string.Empty;

    // ===== Tab 2: Internet PC-to-PC =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInternetWorkspace))]
    private bool _needsDeviceNameSetup;

    [ObservableProperty] private string _deviceNameInput = string.Empty;
    [ObservableProperty] private string _deviceName = string.Empty;
    [ObservableProperty] private string _ownCode = string.Empty;
    [ObservableProperty] private string _remoteCodeInput = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeerConnected))]
    [NotifyPropertyChangedFor(nameof(IsPeerConnecting))]
    [NotifyPropertyChangedFor(nameof(CanConnectByCode))]
    [NotifyPropertyChangedFor(nameof(PeerStatusText))]
    private PeerConnectionState _peerState = PeerConnectionState.Offline;

    [ObservableProperty] private string _connectedPeerName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TransportModeBadge))]
    private PeerTransportMode _transportMode = PeerTransportMode.None;

    [ObservableProperty] private bool _hasPendingRequest;
    [ObservableProperty] private string _pendingPeerName = string.Empty;
    [ObservableProperty] private string _peerNotice = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeerBatchActive))]
    [NotifyPropertyChangedFor(nameof(ShowPendingBatchBar))]
    private bool _isSendingPeerFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeerBatchActive))]
    [NotifyPropertyChangedFor(nameof(ShowPendingBatchBar))]
    private bool _isReceivingPeerFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeerPauseButtonText))]
    private bool _isPeerTransferPaused;

    [ObservableProperty] private string _peerBatchTitle = string.Empty;
    [ObservableProperty] private string _peerBatchDetail = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeerBatchPercentText))]
    private double _peerBatchProgress;

    public ObservableCollection<string> PendingPeerBatchFiles { get; } = new();
    public bool HasPendingPeerBatch => PendingPeerBatchFiles.Count > 0;
    public bool IsPeerBatchActive => IsSendingPeerFiles || IsReceivingPeerFiles;
    public bool ShowPendingBatchBar => HasPendingPeerBatch && !IsPeerBatchActive;
    public string PeerBatchPercentText => $"{PeerBatchProgress:0}%";

    public string PeerPauseButtonText => IsPeerTransferPaused
        ? Loc.Get("L.DataTransfer.Batch.Resume")
        : Loc.Get("L.DataTransfer.Batch.Pause");

    public string PendingPeerBatchSummary
    {
        get
        {
            long total = 0;
            foreach (var p in PendingPeerBatchFiles)
            {
                try { total += new FileInfo(p).Length; } catch { }
            }
            return Loc.Format("L.DataTransfer.Batch.StagedSummary", PendingPeerBatchFiles.Count, TransferRowViewModel.FormatBytes(total));
        }
    }

    public bool ShowInternetWorkspace => !NeedsDeviceNameSetup;
    public bool IsPeerConnected => PeerState == PeerConnectionState.Connected;
    public bool IsPeerConnecting => PeerState == PeerConnectionState.Connecting;
    public bool CanConnectByCode => !IsPeerConnecting && !IsPeerConnected;
    public bool HasPeerNotice => !string.IsNullOrWhiteSpace(PeerNotice);

    public string PeerStatusText => PeerState switch
    {
        PeerConnectionState.Connected => Loc.Format("L.DataTransfer.Peer.StatusConnected", ConnectedPeerName),
        PeerConnectionState.Connecting => Loc.Get("L.DataTransfer.Peer.StatusConnecting"),
        PeerConnectionState.AwaitingApproval => Loc.Format("L.DataTransfer.Peer.StatusAwaiting", PendingPeerName),
        PeerConnectionState.Ready => Loc.Get("L.DataTransfer.Peer.StatusReady"),
        _ => Loc.Get("L.DataTransfer.Peer.StatusOffline"),
    };

    public string TransportModeBadge => TransportMode switch
    {
        PeerTransportMode.DirectTcp => Loc.Get("L.DataTransfer.Peer.ModeDirect"),
        PeerTransportMode.EncryptedRelay => Loc.Get("L.DataTransfer.Peer.ModeEncrypted"),
        _ => string.Empty,
    };

    public ObservableCollection<TransferRowViewModel> PeerTransfers { get; } = new();
    public bool HasPeerTransfers => PeerTransfers.Count > 0;

    public DataTransferViewModel(
        LocalWebTransferService lanService,
        PeerTransferService peerService,
        SettingsService settings,
        OperationService operations)
    {
        _lanService = lanService;
        _peerService = peerService;
        _settings = settings;
        _operations = operations;

        var configuredDir = _settings.Current.TransferDownloadFolder;
        SaveDirectory = string.IsNullOrWhiteSpace(configuredDir)
            ? LocalWebTransferService.GetDefaultSaveDirectory()
            : configuredDir;

        _lanService.SaveDirectory = SaveDirectory;
        _peerService.SaveDirectory = SaveDirectory;

        var savedName = _settings.Current.TransferDeviceName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(savedName))
        {
            NeedsDeviceNameSetup = true;
            DeviceNameInput = Environment.MachineName;
            DeviceName = Environment.MachineName;
        }
        else
        {
            NeedsDeviceNameSetup = false;
            DeviceName = savedName;
            DeviceNameInput = savedName;
        }

        _lanService.DeviceName = DeviceName;
        _lanService.AutoCleanupRelayedFiles = _settings.Current.AutoCleanupRelayedTransferFiles;
        _peerService.DeviceName = DeviceName;
        if (string.IsNullOrWhiteSpace(_settings.Current.PeerDeviceId))
        {
            _settings.Current.PeerDeviceId = Guid.NewGuid().ToString("N");
            _settings.Save();
        }
        _peerService.LocalPeerId = _settings.Current.PeerDeviceId;
        if (!string.IsNullOrWhiteSpace(_settings.Current.OwnPeerCode))
        {
            _peerService.SetOwnCode(_settings.Current.OwnPeerCode);
        }
        else
        {
            _settings.Current.OwnPeerCode = _peerService.OwnCode;
            _settings.Save();
        }
        RemoteControlAllowIncoming = _settings.Current.RemoteControlAllowIncoming;
        RemoteControlQualityIndex = Math.Clamp((int)_settings.Current.RemoteControlQuality, 0, 3);
        TrustedRemotePeersCount = _settings.Current.TrustedRemoteControlPeers?.Count ?? 0;
        OwnCode = _peerService.FormattedOwnCode;
        RefreshSavedPeers();

        IsServerRunning = _lanService.IsRunning;
        ServerUrl = _lanService.PrimaryUrl;
        if (IsServerRunning && !string.IsNullOrWhiteSpace(ServerUrl))
            QrCodeImage = GenerateQrBitmap(ServerUrl);

        _lanService.TransferUpdated += OnLanTransferUpdated;
        _lanService.SharedFilesChanged += OnSharedFilesChanged;
        _lanService.PeersChanged += OnLanPeersChanged;

        _peerService.StateChanged += OnPeerStateChanged;
        _peerService.IncomingConnectionRequested += OnIncomingPeerRequest;
        _peerService.StatusMessage += OnPeerStatusMessage;
        _peerService.TransferUpdated += OnPeerTransferUpdated;
        _peerService.PauseStateChanged += OnPeerPauseStateChanged;
        _peerService.RemoteControlSignalReceived += OnRemoteControlSignalReceived;
        _peerService.IncomingRemoteControlTcp += OnIncomingRemoteControlTcp;
        _peerService.ShouldAutoApproveIncoming = IsPeerAutoApproved;

        RefreshSharedFiles();
        RefreshLanPeers();
    }

    public void OnNavigatedTo(INavigator navigator) => Attach(navigator);

    public void Attach(INavigator navigator)
    {
        _navigator = navigator;
        _lanService.AutoCleanupRelayedFiles = _settings.Current.AutoCleanupRelayedTransferFiles;
        RefreshLanPeers();
        if (IsInternetTab && !NeedsDeviceNameSetup && _peerService.State == PeerConnectionState.Offline)
            _peerService.StartListening();
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 1 && !NeedsDeviceNameSetup && _peerService.State == PeerConnectionState.Offline)
            _peerService.StartListening();
    }

    partial void OnToastHintChanged(string value) => OnPropertyChanged(nameof(HasToastHint));
    partial void OnPeerNoticeChanged(string value) => OnPropertyChanged(nameof(HasPeerNotice));

    partial void OnRemoteControlAllowIncomingChanged(bool value)
    {
        if (_settings.Current.RemoteControlAllowIncoming == value) return;
        _settings.Current.RemoteControlAllowIncoming = value;
        _settings.Save();
    }

    partial void OnRemoteControlQualityIndexChanged(int value)
    {
        var q = (RemoteControlQuality)Math.Clamp(value, 0, 3);
        if (_settings.Current.RemoteControlQuality == q) return;
        _settings.Current.RemoteControlQuality = q;
        _settings.Save();
    }

    [RelayCommand]
    private async Task RequestRemoteControlAsync() => await SendRemoteControlRequestAsync(RemoteControlAccessMode.FullControl);

    [RelayCommand]
    private async Task RequestViewOnlyAsync() => await SendRemoteControlRequestAsync(RemoteControlAccessMode.ViewOnly);

    [RelayCommand]
    private void ResetTrustedRemotePeers()
    {
        _settings.Current.TrustedRemoteControlPeers.Clear();
        _settings.Save();
        TrustedRemotePeersCount = 0;
        RefreshSavedPeers();
        ShowTemporaryToast(Loc.Get("L.RC.TrustedCleared"));
    }

    private async Task SendRemoteControlRequestAsync(RemoteControlAccessMode mode)
    {
        if (!_peerService.TryGetActiveSessionContext(out _, out var peerName, out _, out _, out _))
        {
            PeerNotice = Loc.Get("L.RC.Error.NotConnected");
            return;
        }
        if (IsRemoteControlBusy)
        {
            PeerNotice = Loc.Get("L.RC.Error.AlreadyActive");
            return;
        }

        var requestId = Guid.NewGuid().ToString("N")[..12];
        var h2v = RemoteControlProtocol.GeneratePipeTopic("iparc-v");
        var v2h = RemoteControlProtocol.GeneratePipeTopic("iparc-i");
        _pendingOutgoingRcRequestId = requestId;
        OnPropertyChanged(nameof(IsRemoteControlBusy));
        PeerNotice = Loc.Format("L.RC.Status.WaitingConsent", peerName);

        try
        {
            await _peerService.SendRemoteControlSignalAsync(new RemoteControlSignal(
                Type: "rc_request",
                RequestId: requestId,
                FromPeerId: _peerService.LocalPeerId,
                FromName: DeviceName,
                Mode: mode == RemoteControlAccessMode.FullControl ? "control" : "view",
                HostToViewerTopic: h2v,
                ViewerToHostTopic: v2h,
                DirectPort: _peerService.LocalTcpPort));
        }
        catch (Exception ex)
        {
            _pendingOutgoingRcRequestId = null;
            OnPropertyChanged(nameof(IsRemoteControlBusy));
            PeerNotice = ex.Message;
        }
    }

    private void OnIncomingRemoteControlTcp(System.Net.Sockets.TcpClient client, byte[] sessionKey)
    {
        var pending = _pendingIncomingRcTcp;
        if (pending is not null && pending.TrySetResult((client, sessionKey)))
            return;
        client.Dispose();
    }

    private void OnRemoteControlSignalReceived(RemoteControlSignal signal)
    {
        Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            switch (signal.Type)
            {
                case "rc_request":
                    await HandleIncomingRemoteControlRequestAsync(signal);
                    break;
                case "rc_approve":
                    await HandleRemoteControlApprovedAsync(signal);
                    break;
                case "rc_reject":
                    if (string.Equals(_pendingOutgoingRcRequestId, signal.RequestId, StringComparison.Ordinal))
                    {
                        _pendingOutgoingRcRequestId = null;
                        OnPropertyChanged(nameof(IsRemoteControlBusy));
                        PeerNotice = string.IsNullOrWhiteSpace(signal.Reason)
                            ? Loc.Format("L.RC.Status.Rejected", signal.FromName)
                            : signal.Reason;
                    }
                    break;
                case "rc_stop":
                    await StopAllRemoteControlSessionsAsync(notifyPeer: false);
                    PeerNotice = Loc.Get("L.RC.Status.StoppedByPeer");
                    break;
            }
        });
    }

    private async Task HandleIncomingRemoteControlRequestAsync(RemoteControlSignal signal)
    {
        if (!RemoteControlAllowIncoming)
        {
            await SafeSendRcSignalAsync(signal with { Type = "rc_reject", Reason = Loc.Get("L.RC.Status.IncomingDisabled") });
            return;
        }
        if (!_peerService.TryGetActiveSessionContext(out var sessionKey, out var connectedName, out var connectedPeerId, out _, out _))
            return;

        var peerId = string.IsNullOrWhiteSpace(signal.FromPeerId) ? connectedPeerId : signal.FromPeerId;
        var peerName = string.IsNullOrWhiteSpace(signal.FromName) ? connectedName : signal.FromName;
        var requested = string.Equals(signal.Mode, "view", StringComparison.OrdinalIgnoreCase)
            ? RemoteControlAccessMode.ViewOnly
            : RemoteControlAccessMode.FullControl;

        RemoteControlAccessMode? granted = null;

        // Check remembered trusted peers list first.
        var remembered = !string.IsNullOrWhiteSpace(peerId)
            ? _settings.Current.TrustedRemoteControlPeers.FirstOrDefault(p => string.Equals(p.PeerId, peerId, StringComparison.Ordinal))
            : null;

        if (remembered is not null)
        {
            granted = (requested == RemoteControlAccessMode.FullControl && remembered.AllowFullControl)
                ? RemoteControlAccessMode.FullControl
                : RemoteControlAccessMode.ViewOnly;
        }
        else
        {
            var dlg = new Views.RemoteControlConsentDialog(peerName, requested)
            {
                Owner = Application.Current?.MainWindow,
            };
            if (dlg.ShowDialog() == true && dlg.Decision != Views.RemoteControlConsentDecision.Deny)
            {
                granted = dlg.Decision == Views.RemoteControlConsentDecision.FullControl
                    ? RemoteControlAccessMode.FullControl
                    : RemoteControlAccessMode.ViewOnly;

                if (dlg.RememberPeer && !string.IsNullOrWhiteSpace(peerId))
                {
                    _settings.Current.TrustedRemoteControlPeers.RemoveAll(p => string.Equals(p.PeerId, peerId, StringComparison.Ordinal));
                    _settings.Current.TrustedRemoteControlPeers.Add(new TrustedRemoteControlPeer
                    {
                        PeerId = peerId,
                        PeerName = peerName,
                        AllowFullControl = granted == RemoteControlAccessMode.FullControl,
                        RememberedAt = DateTimeOffset.UtcNow,
                    });
                    _settings.Save();
                    TrustedRemotePeersCount = _settings.Current.TrustedRemoteControlPeers.Count;
                    RefreshSavedPeers();
                }
            }
        }

        if (granted is null)
        {
            await SafeSendRcSignalAsync(new RemoteControlSignal(
                "rc_reject", signal.RequestId, _peerService.LocalPeerId, DeviceName,
                "deny", string.Empty, string.Empty, 0));
            return;
        }

        await StopHostSessionAsync(notifyPeer: false);

        var tcs = new TaskCompletionSource<(System.Net.Sockets.TcpClient, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingIncomingRcTcp = tcs;

        await SafeSendRcSignalAsync(new RemoteControlSignal(
            "rc_approve",
            signal.RequestId,
            _peerService.LocalPeerId,
            DeviceName,
            granted == RemoteControlAccessMode.FullControl ? "control" : "view",
            signal.HostToViewerTopic,
            signal.ViewerToHostTopic,
            _peerService.LocalTcpPort));

        // Prefer Direct TCP if viewer reaches us within 2.5s; otherwise fall back seamlessly to encrypted relay pipes.
        RemoteControlChannel? direct = null;
        try
        {
            var accepted = await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(2600));
            var s = accepted.Item1.GetStream();
            direct = new RemoteControlChannel(s, s, PeerTransportMode.DirectTcp, accepted.Item1);
        }
        catch { }
        finally
        {
            if (ReferenceEquals(_pendingIncomingRcTcp, tcs))
                _pendingIncomingRcTcp = null;
        }

        var capturer = new WindowsScreenCapturer();
        var injector = new WindowsInputInjector();
        var initialQuality = (RemoteControlQuality)Math.Clamp(RemoteControlQualityIndex, 0, 3);

        if (direct is not null)
        {
            _rcHostDirect = direct;
            _rcHostSession = new RemoteControlHostSession(
                peerName, PeerTransportMode.DirectTcp, granted.Value, initialQuality,
                capturer, injector, sessionKey,
                (t, p, ct) => direct.SendAsync(sessionKey, t, p, ct),
                ct => direct.ReceiveAsync(sessionKey, ct));
        }
        else
        {
            var relay = await _peerService.CreateRelayRemoteControlTransportAsync(
                sendTopic: signal.HostToViewerTopic,
                recvTopic: signal.ViewerToHostTopic,
                sessionKey);
            relay.StartSending();
            _rcHostRelay = relay;
            _rcHostSession = new RemoteControlHostSession(
                peerName, PeerTransportMode.EncryptedRelay, granted.Value, initialQuality,
                capturer, injector, sessionKey,
                (t, p, ct) => relay.SendAsync(t, p, ct).AsTask(),
                ct => relay.ReceiveAsync(ct),
                relay.GetRelayStats);
        }

        _rcHostSession.SessionEnded += reason =>
        {
            Application.Current?.Dispatcher.InvokeAsync(async () =>
            {
                await StopHostSessionAsync(notifyPeer: false);
                PeerNotice = reason;
            });
        };
        _rcHostSession.Start();

        _rcHostBanner = new Views.RemoteControlHostBanner(peerName, granted.Value);
        _rcHostBanner.StopRequested += async () => await StopHostSessionAsync(notifyPeer: true);
        _rcHostBanner.Show();
        OnPropertyChanged(nameof(IsRemoteControlBusy));
        PeerNotice = Loc.Format("L.RC.Status.HostActive", peerName);
    }

    private async Task HandleRemoteControlApprovedAsync(RemoteControlSignal signal)
    {
        if (!string.Equals(_pendingOutgoingRcRequestId, signal.RequestId, StringComparison.Ordinal))
            return;

        _pendingOutgoingRcRequestId = null;
        if (!_peerService.TryGetActiveSessionContext(out var sessionKey, out var peerName, out _, out var directIp, out var directPort))
        {
            OnPropertyChanged(nameof(IsRemoteControlBusy));
            return;
        }

        var grantedMode = string.Equals(signal.Mode, "view", StringComparison.OrdinalIgnoreCase)
            ? RemoteControlAccessMode.ViewOnly
            : RemoteControlAccessMode.FullControl;

        await StopViewerSessionAsync(notifyPeer: false);

        var targetPort = signal.DirectPort > 0 ? signal.DirectPort : directPort;
        var direct = await _peerService.TryOpenDirectRemoteControlChannelAsync(directIp, targetPort, sessionKey);

        if (direct is not null)
        {
            _rcViewerDirect = direct;
            _rcViewerSession = new RemoteControlViewerSession(
                peerName, PeerTransportMode.DirectTcp, grantedMode,
                (t, p, ct) => direct.SendAsync(sessionKey, t, p, ct),
                ct => direct.ReceiveAsync(sessionKey, ct));
        }
        else
        {
            var relay = await _peerService.CreateRelayRemoteControlTransportAsync(
                sendTopic: signal.ViewerToHostTopic,
                recvTopic: signal.HostToViewerTopic,
                sessionKey);
            relay.StartSending();
            _rcViewerRelay = relay;
            _rcViewerSession = new RemoteControlViewerSession(
                peerName, PeerTransportMode.EncryptedRelay, grantedMode,
                (t, p, ct) => relay.SendAsync(t, p, ct).AsTask(),
                ct => relay.ReceiveAsync(ct));
        }

        var quality = (RemoteControlQuality)Math.Clamp(RemoteControlQualityIndex, 0, 3);
        var monitor = Math.Max(0, _settings.Current.RemoteControlLastMonitorIndex);

        _rcViewerSession.SessionEnded += reason =>
        {
            Application.Current?.Dispatcher.InvokeAsync(async () =>
            {
                await StopViewerSessionAsync(notifyPeer: false);
                PeerNotice = reason;
            });
        };

        _rcViewerWindow = new Views.RemoteControlViewerWindow(
            _rcViewerSession,
            quality,
            monitor,
            onQualityChanged: q =>
            {
                RemoteControlQualityIndex = (int)q;
            },
            onMonitorChanged: m =>
            {
                _settings.Current.RemoteControlLastMonitorIndex = m;
                _settings.Save();
            });
        _rcViewerWindow.Closed += async (_, _) => await StopViewerSessionAsync(notifyPeer: false);
        _rcViewerWindow.Show();
        _rcViewerSession.Start();
        OnPropertyChanged(nameof(IsRemoteControlBusy));
        PeerNotice = string.Empty;
    }

    private async Task StopHostSessionAsync(bool notifyPeer)
    {
        var session = _rcHostSession;
        var direct = _rcHostDirect;
        var relay = _rcHostRelay;
        var banner = _rcHostBanner;
        _rcHostSession = null;
        _rcHostDirect = null;
        _rcHostRelay = null;
        _rcHostBanner = null;

        if (banner is not null)
        {
            try { banner.Close(); } catch { }
        }
        if (session is not null)
        {
            try { await session.StopAsync(notifyPeer); } catch { }
        }
        if (direct is not null)
        {
            try { await direct.DisposeAsync(); } catch { }
        }
        if (relay is not null)
        {
            try { await relay.DisposeAsync(); } catch { }
        }
        OnPropertyChanged(nameof(IsRemoteControlBusy));
    }

    private async Task StopViewerSessionAsync(bool notifyPeer)
    {
        var session = _rcViewerSession;
        var direct = _rcViewerDirect;
        var relay = _rcViewerRelay;
        var window = _rcViewerWindow;
        _rcViewerSession = null;
        _rcViewerDirect = null;
        _rcViewerRelay = null;
        _rcViewerWindow = null;

        if (session is not null)
        {
            try { await session.StopAsync(notifyPeer); } catch { }
        }
        if (direct is not null)
        {
            try { await direct.DisposeAsync(); } catch { }
        }
        if (relay is not null)
        {
            try { await relay.DisposeAsync(); } catch { }
        }
        if (window is not null && window.IsLoaded)
        {
            try { window.Close(); } catch { }
        }
        OnPropertyChanged(nameof(IsRemoteControlBusy));
    }

    private async Task StopAllRemoteControlSessionsAsync(bool notifyPeer)
    {
        _pendingOutgoingRcRequestId = null;
        await StopHostSessionAsync(notifyPeer);
        await StopViewerSessionAsync(notifyPeer);
    }

    private async Task SafeSendRcSignalAsync(RemoteControlSignal signal)
    {
        try { await _peerService.SendRemoteControlSignalAsync(signal); }
        catch { }
    }

    [RelayCommand]
    private void Back() => _navigator?.GoBack();

    [RelayCommand]
    private void GoHome() => _navigator?.GoHome();

    [RelayCommand]
    private void SelectTab(string tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out var idx))
            SelectedTabIndex = idx;
    }

    // ===== Tab 1 Commands =====

    [RelayCommand]
    private void ToggleServer()
    {
        if (_lanService.IsRunning)
        {
            _lanService.Stop();
            IsServerRunning = false;
            ServerUrl = string.Empty;
            QrCodeImage = null;
            return;
        }

        try
        {
            _lanService.SaveDirectory = SaveDirectory;
            _lanService.DeviceName = DeviceName;
            _lanService.Start();
            IsServerRunning = true;
            ServerUrl = _lanService.PrimaryUrl;
            QrCodeImage = GenerateQrBitmap(ServerUrl);
            ShowTemporaryToast(Loc.Get("L.DataTransfer.Lan.StartedHint"));
        }
        catch (Exception ex)
        {
            ShowTemporaryToast(ex.Message);
        }
    }

    [RelayCommand]
    private void CopyServerUrl()
    {
        if (string.IsNullOrWhiteSpace(ServerUrl)) return;
        try
        {
            Clipboard.SetText(ServerUrl);
            ShowTemporaryToast(Loc.Get("L.DataTransfer.Copied"));
        }
        catch { }
    }

    [RelayCommand]
    private void OpenServerInBrowser()
    {
        if (string.IsNullOrWhiteSpace(ServerUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(ServerUrl) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void AddSharedFiles()
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = Loc.Get("L.DataTransfer.Lan.PickFilesTitle"),
        };
        if (dlg.ShowDialog() != true) return;
        AddFilesFromPaths(dlg.FileNames);
    }

    public void HandleDroppedFiles(string[] paths)
    {
        if (paths.Length == 0) return;
        if (IsLanTab)
        {
            AddFilesFromPaths(paths);
        }
        else if (IsInternetTab && IsPeerConnected)
        {
            _ = SendFilePathsToPeerAsync(paths);
        }
    }

    [RelayCommand]
    private void SelectLanTarget(LanPeerItemViewModel? peer)
    {
        if (peer is null) return;
        SelectedLanTargetId = peer.ClientId;
        SelectedLanTargetName = peer.Name;
        foreach (var item in ConnectedLanPeers)
            item.IsSelected = string.Equals(item.ClientId, SelectedLanTargetId, StringComparison.Ordinal);
    }

    private void AddFilesFromPaths(IEnumerable<string> paths)
    {
        var targetId = string.IsNullOrWhiteSpace(SelectedLanTargetId) ? "all" : SelectedLanTargetId;
        var targetName = string.IsNullOrWhiteSpace(SelectedLanTargetName)
            ? Loc.Get("L.DataTransfer.Lan.TargetAll")
            : SelectedLanTargetName;

        var added = 0;
        foreach (var path in paths)
        {
            if (File.Exists(path) && _lanService.AddSharedFile(path, targetId, targetName) is not null)
                added++;
        }
        if (added > 0)
            ShowTemporaryToast(Loc.Format("L.DataTransfer.Lan.FilesAdded", added));
    }

    [RelayCommand]
    private void RemoveSharedFile(SharedLocalFile? file)
    {
        if (file is null) return;
        _lanService.RemoveSharedFile(file.Id);
    }

    [RelayCommand]
    private void ClearSharedFiles() => _lanService.ClearSharedFiles();

    [RelayCommand]
    private void ClearLanTransfers()
    {
        for (var i = LanTransfers.Count - 1; i >= 0; i--)
        {
            if (!LanTransfers[i].IsInProgress)
                LanTransfers.RemoveAt(i);
        }
        OnPropertyChanged(nameof(HasLanTransfers));
    }

    [RelayCommand]
    private void ClearPeerTransfers()
    {
        for (var i = PeerTransfers.Count - 1; i >= 0; i--)
        {
            if (!PeerTransfers[i].IsInProgress)
                PeerTransfers.RemoveAt(i);
        }
        OnPropertyChanged(nameof(HasPeerTransfers));
    }

    [RelayCommand]
    private void BrowseSaveFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = Loc.Get("L.DataTransfer.PickSaveFolderTitle"),
            InitialDirectory = Directory.Exists(SaveDirectory) ? SaveDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

        SaveDirectory = dlg.FolderName;
        _lanService.SaveDirectory = SaveDirectory;
        _peerService.SaveDirectory = SaveDirectory;
        _settings.Current.TransferDownloadFolder = SaveDirectory;
        _settings.Save();
    }

    [RelayCommand]
    private void OpenSaveFolder()
    {
        try
        {
            Directory.CreateDirectory(SaveDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", SaveDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void RevealTransferFile(TransferRowViewModel? row)
    {
        if (row?.SavedPath is null || !File.Exists(row.SavedPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.SavedPath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void CopyTransferText(TransferRowViewModel? row)
    {
        if (string.IsNullOrWhiteSpace(row?.TextContent)) return;
        try
        {
            Clipboard.SetText(row.TextContent);
            ShowTemporaryToast(Loc.Get("L.DataTransfer.Copied"));
        }
        catch { }
    }

    [RelayCommand]
    private void OpenTransferUrl(TransferRowViewModel? row)
    {
        if (row is null || !row.IsUrl || string.IsNullOrWhiteSpace(row.TextContent)) return;
        try
        {
            Process.Start(new ProcessStartInfo(row.TextContent.Trim()) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void SendLanText()
    {
        var text = (LanTextInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (!_lanService.IsRunning)
        {
            ShowTemporaryToast(Loc.Get("L.DataTransfer.Lan.StatusStopped"));
            return;
        }
        var targetId = string.IsNullOrWhiteSpace(SelectedLanTargetId) ? "all" : SelectedLanTargetId;
        var targetName = targetId == "all" || string.IsNullOrWhiteSpace(SelectedLanTargetName)
            ? Loc.Get("L.DataTransfer.Lan.TargetAll")
            : SelectedLanTargetName;
        _lanService.SendHostText(text, targetId, targetName);
        LanTextInput = string.Empty;
    }

    [RelayCommand]
    private async Task SendPeerTextAsync()
    {
        if (!IsPeerConnected) return;
        var text = (PeerTextInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;
        PeerNotice = string.Empty;
        try
        {
            await _peerService.SendTextAsync(text).ConfigureAwait(true);
            PeerTextInput = string.Empty;
        }
        catch (Exception ex)
        {
            PeerNotice = ex.Message;
        }
    }

    // ===== Tab 2 Commands =====

    [RelayCommand]
    private void SaveDeviceName()
    {
        var cleaned = (DeviceNameInput ?? string.Empty).Trim();
        if (cleaned.Length < 2)
        {
            PeerNotice = Loc.Get("L.DataTransfer.Peer.NameTooShort");
            return;
        }
        if (cleaned.Length > 40)
            cleaned = cleaned[..40];

        DeviceName = cleaned;
        DeviceNameInput = cleaned;
        NeedsDeviceNameSetup = false;
        PeerNotice = string.Empty;

        _lanService.DeviceName = DeviceName;
        _peerService.DeviceName = DeviceName;
        _settings.Current.TransferDeviceName = DeviceName;
        _settings.Save();

        _peerService.StartListening();
        OwnCode = _peerService.FormattedOwnCode;
    }

    [RelayCommand]
    private void EditDeviceName()
    {
        DeviceNameInput = DeviceName;
        NeedsDeviceNameSetup = true;
    }

    [RelayCommand]
    private void CopyOwnCode()
    {
        if (string.IsNullOrWhiteSpace(OwnCode)) return;
        try
        {
            Clipboard.SetText(OwnCode);
            ShowTemporaryToast(Loc.Get("L.DataTransfer.Copied"));
        }
        catch { }
    }

    [RelayCommand]
    private void RegenerateOwnCode()
    {
        _peerService.RegenerateOwnCode();
        _settings.Current.OwnPeerCode = _peerService.OwnCode;
        _settings.Save();
        OwnCode = _peerService.FormattedOwnCode;
        PeerNotice = string.Empty;
    }

    [RelayCommand]
    private async Task ConnectSavedPeerAsync(SavedPeerItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.RawCode) || IsPeerConnected) return;
        RemoteCodeInput = item.FormattedCode;
        await ConnectByCodeAsync();
    }

    [RelayCommand]
    private void RemoveSavedPeer(SavedPeerItemViewModel? item)
    {
        if (item is null) return;
        _settings.Current.SavedRemotePeers ??= new List<SavedRemotePeer>();
        _settings.Current.SavedRemotePeers.RemoveAll(p =>
            (!string.IsNullOrWhiteSpace(item.PeerId) && string.Equals(p.PeerId, item.PeerId, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(item.RawCode) && string.Equals(p.PairingCode, item.RawCode, StringComparison.Ordinal)));
        _settings.Save();
        RefreshSavedPeers();
    }

    private bool IsPeerAutoApproved(string? peerId, string? peerCode)
    {
        var list = _settings.Current.SavedRemotePeers;
        if (list is null || list.Count == 0)
            return false;

        var normCode = PeerTransferService.NormalizeCode(peerCode);
        return list.Any(p =>
            p.AutoApprove && (
                (!string.IsNullOrWhiteSpace(peerId) && string.Equals(p.PeerId, peerId, StringComparison.Ordinal)) ||
                (!string.IsNullOrWhiteSpace(normCode) && string.Equals(PeerTransferService.NormalizeCode(p.PairingCode), normCode, StringComparison.Ordinal))));
    }

    private void SetSavedPeerAutoApprove(SavedPeerItemViewModel item, bool autoApprove)
    {
        _settings.Current.SavedRemotePeers ??= new List<SavedRemotePeer>();
        var matches = _settings.Current.SavedRemotePeers.Where(p =>
            (!string.IsNullOrWhiteSpace(item.PeerId) && string.Equals(p.PeerId, item.PeerId, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(item.RawCode) && string.Equals(PeerTransferService.NormalizeCode(p.PairingCode), item.RawCode, StringComparison.Ordinal))).ToList();

        if (matches.Count > 0)
        {
            foreach (var match in matches)
                match.AutoApprove = autoApprove;
        }
        else if (autoApprove)
        {
            _settings.Current.SavedRemotePeers.Insert(0, new SavedRemotePeer
            {
                PeerId = item.PeerId,
                PeerName = item.PeerName,
                PairingCode = item.RawCode,
                LastConnectedAt = DateTimeOffset.UtcNow,
                AutoApprove = true,
            });
        }

        _settings.Save();
    }

    private void SaveCurrentConnectedPeer(string peerName)
    {
        var peerId = _peerService.ConnectedPeerId ?? string.Empty;
        var peerCode = PeerTransferService.NormalizeCode(_peerService.ConnectedPeerCode);
        if (string.IsNullOrWhiteSpace(peerCode))
            peerCode = PeerTransferService.NormalizeCode(RemoteCodeInput);
        if (string.IsNullOrWhiteSpace(peerName) || (string.IsNullOrWhiteSpace(peerId) && string.IsNullOrWhiteSpace(peerCode)))
            return;

        _settings.Current.SavedRemotePeers ??= new List<SavedRemotePeer>();
        var matches = _settings.Current.SavedRemotePeers.Where(p =>
            (!string.IsNullOrWhiteSpace(peerId) && string.Equals(p.PeerId, peerId, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(peerCode) && string.Equals(p.PairingCode, peerCode, StringComparison.Ordinal))).ToList();

        var existingAutoApprove = matches.Any(m => m.AutoApprove);

        // Preserve any previously known PeerId or PairingCode when reconnecting from the other direction / older build.
        foreach (var existing in matches)
        {
            if (string.IsNullOrWhiteSpace(peerId) && !string.IsNullOrWhiteSpace(existing.PeerId))
                peerId = existing.PeerId;
            if (string.IsNullOrWhiteSpace(peerCode) && !string.IsNullOrWhiteSpace(existing.PairingCode))
                peerCode = PeerTransferService.NormalizeCode(existing.PairingCode);
            _settings.Current.SavedRemotePeers.Remove(existing);
        }

        _settings.Current.SavedRemotePeers.Insert(0, new SavedRemotePeer
        {
            PeerId = peerId,
            PeerName = peerName,
            PairingCode = peerCode,
            LastConnectedAt = DateTimeOffset.UtcNow,
            AutoApprove = existingAutoApprove,
        });
        while (_settings.Current.SavedRemotePeers.Count > 12)
            _settings.Current.SavedRemotePeers.RemoveAt(_settings.Current.SavedRemotePeers.Count - 1);

        _settings.Save();
        RefreshSavedPeers();
    }

    private void RefreshSavedPeers()
    {
        SavedPeers.Clear();
        _settings.Current.SavedRemotePeers ??= new List<SavedRemotePeer>();
        var trustedList = _settings.Current.TrustedRemoteControlPeers ?? new List<TrustedRemoteControlPeer>();
        var trustedIds = new HashSet<string>(trustedList.Select(p => p.PeerId), StringComparer.Ordinal);

        var combined = _settings.Current.SavedRemotePeers.ToList();
        foreach (var t in trustedList)
        {
            if (string.IsNullOrWhiteSpace(t.PeerId)) continue;
            if (!combined.Any(s => string.Equals(s.PeerId, t.PeerId, StringComparison.Ordinal)))
            {
                combined.Add(new SavedRemotePeer
                {
                    PeerId = t.PeerId,
                    PeerName = string.IsNullOrWhiteSpace(t.PeerName) ? "Windows PC" : t.PeerName,
                    PairingCode = string.Empty,
                    LastConnectedAt = t.RememberedAt,
                });
            }
        }

        foreach (var p in combined.OrderByDescending(x => x.LastConnectedAt))
        {
            var isTrusted = !string.IsNullOrWhiteSpace(p.PeerId) && trustedIds.Contains(p.PeerId);
            SavedPeers.Add(new SavedPeerItemViewModel(
                p.PeerId,
                p.PeerName,
                p.PairingCode,
                p.LastConnectedAt,
                isTrusted,
                p.AutoApprove,
                SetSavedPeerAutoApprove));
        }
        OnPropertyChanged(nameof(HasSavedPeers));
    }

    [RelayCommand]
    private async Task ConnectByCodeAsync()
    {
        PeerNotice = string.Empty;
        var clean = PeerTransferService.NormalizeCode(RemoteCodeInput);
        if (clean.Length is < 6 or > 10)
        {
            PeerNotice = Loc.Get("L.DataTransfer.Peer.InvalidCode");
            return;
        }

        try
        {
            await _peerService.ConnectByCodeAsync(clean).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            PeerNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ApproveIncomingAsync()
    {
        var req = _pendingRequest;
        if (req is null) return;
        HasPendingRequest = false;
        _pendingRequest = null;

        try
        {
            await _peerService.ApproveIncomingAsync(req).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            PeerNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task RejectIncomingAsync()
    {
        var req = _pendingRequest;
        if (req is null) return;
        HasPendingRequest = false;
        _pendingRequest = null;
        await _peerService.RejectIncomingAsync(req).ConfigureAwait(true);
    }

    [RelayCommand]
    private void DisconnectPeer()
    {
        CancelPeerTransfer();
        PendingPeerBatchFiles.Clear();
        NotifyPendingBatchChanged();
        _peerService.DisconnectSession(notifyPeer: true);
        PeerNotice = string.Empty;
    }

    [RelayCommand]
    private void SendFilesToPeer()
    {
        if (!IsPeerConnected) return;
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = Loc.Get("L.DataTransfer.Peer.PickFilesTitle"),
        };
        if (dlg.ShowDialog() != true) return;
        AddFilesToPeerBatch(dlg.FileNames);
    }

    /// <summary>Stages files into the PC-to-PC outgoing batch queue so the user can review and press Start.</summary>
    public void AddFilesToPeerBatch(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            if (!PendingPeerBatchFiles.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
            {
                PendingPeerBatchFiles.Add(path);
                added++;
            }
        }
        if (added > 0)
            NotifyPendingBatchChanged();
    }

    [RelayCommand]
    private void ClearPeerBatch()
    {
        PendingPeerBatchFiles.Clear();
        NotifyPendingBatchChanged();
    }

    [RelayCommand]
    private void TogglePeerPause()
    {
        if (!IsPeerBatchActive) return;
        if (_peerService.IsTransferPaused)
            _peerService.ResumeTransfer();
        else
            _peerService.PauseTransfer();
    }

    [RelayCommand]
    private void CancelPeerTransfer()
    {
        try { _peerBatchCts?.Cancel(); } catch { }
        _peerService.CancelActiveTransfers();
        IsPeerTransferPaused = false;
        if (_activePeerOperation is { IsFinished: false } op)
            op.Finish(OperationState.Cancelled, Loc.Get("L.DataTransfer.StateCancelled"));
        _activePeerOperation = null;
        IsReceivingPeerFiles = false;
        _activeIncomingTransferId = null;
    }

    [RelayCommand]
    private async Task StartPeerBatchAsync()
    {
        if (!IsPeerConnected || IsSendingPeerFiles || PendingPeerBatchFiles.Count == 0) return;

        var files = PendingPeerBatchFiles.Where(File.Exists).ToList();
        PendingPeerBatchFiles.Clear();
        NotifyPendingBatchChanged();
        if (files.Count == 0) return;

        await SendFilePathsToPeerAsync(files).ConfigureAwait(true);
    }

    private void NotifyPendingBatchChanged()
    {
        OnPropertyChanged(nameof(HasPendingPeerBatch));
        OnPropertyChanged(nameof(ShowPendingBatchBar));
        OnPropertyChanged(nameof(PendingPeerBatchSummary));
    }

    private async Task SendFilePathsToPeerAsync(IEnumerable<string> paths)
    {
        var valid = paths.Where(File.Exists).ToList();
        if (valid.Count == 0) return;

        _peerService.ResumeTransfer();
        IsPeerTransferPaused = false;

        _peerBatchCts?.Dispose();
        _peerBatchCts = new CancellationTokenSource();
        var ct = _peerBatchCts.Token;

        _batchIsOutgoing = true;
        _batchTotalFiles = valid.Count;
        _batchCurrentIndex = 0;
        _batchCompletedBytesBeforeCurrent = 0;
        _batchTotalBytes = valid.Sum(p => { try { return new FileInfo(p).Length; } catch { return 0L; } });
        PeerBatchProgress = 0;
        IsSendingPeerFiles = true;
        PeerNotice = string.Empty;

        var op = _operations.Start(new Operation(
            kind: OperationKind.Transfer,
            returnPage: Page.DataTransfer,
            title: Loc.Get("L.DataTransfer.Title"),
            subtitle: $"{DeviceName} → {ConnectedPeerName}",
            cancel: CancelPeerTransfer));
        _activePeerOperation = op;

        var completedCount = 0;
        try
        {
            foreach (var file in valid)
            {
                ct.ThrowIfCancellationRequested();
                _batchCurrentIndex++;
                var info = new FileInfo(file);
                _batchCurrentFileName = info.Name;
                PeerBatchTitle = Loc.Format("L.DataTransfer.Batch.SendingHeader", _batchCurrentIndex, _batchTotalFiles, _batchCurrentFileName);
                PeerBatchDetail = $"{TransferRowViewModel.FormatBytes(_batchCompletedBytesBeforeCurrent)} / {TransferRowViewModel.FormatBytes(_batchTotalBytes)}";
                op.Detail = $"{_batchCurrentIndex}/{_batchTotalFiles} · {_batchCurrentFileName}";

                await _peerService.SendFileAsync(file, ct).ConfigureAwait(true);

                _batchCompletedBytesBeforeCurrent += info.Length;
                completedCount++;
                PeerBatchProgress = _batchTotalBytes > 0
                    ? Math.Clamp(100.0 * _batchCompletedBytesBeforeCurrent / _batchTotalBytes, 0, 100)
                    : Math.Clamp(100.0 * completedCount / _batchTotalFiles, 0, 100);
                op.Progress = PeerBatchProgress;
            }

            var doneMsg = Loc.Format("L.DataTransfer.Batch.DoneSummary", completedCount, _batchTotalFiles);
            op.Finish(OperationState.Done, doneMsg);
            ShowTemporaryToast(doneMsg);
        }
        catch (OperationCanceledException)
        {
            op.Finish(OperationState.Cancelled, Loc.Get("L.DataTransfer.StateCancelled"));
            PeerNotice = Loc.Get("L.DataTransfer.StateCancelled");
        }
        catch (Exception ex)
        {
            op.Finish(OperationState.Failed, ex.Message);
            PeerNotice = ex.Message;
        }
        finally
        {
            _activePeerOperation = null;
            IsSendingPeerFiles = false;
            IsPeerTransferPaused = false;
            _peerBatchCts?.Dispose();
            _peerBatchCts = null;
        }
    }

    // ===== Event handlers =====

    private void OnSharedFilesChanged()
    {
        Application.Current?.Dispatcher.InvokeAsync(RefreshSharedFiles);
    }

    private void OnLanPeersChanged()
    {
        Application.Current?.Dispatcher.InvokeAsync(RefreshLanPeers);
    }

    private void RefreshLanPeers()
    {
        var active = _lanService.GetActivePeers();
        ConnectedLanPeersCount = active.Count;

        if (!string.Equals(SelectedLanTargetId, "all", StringComparison.Ordinal) &&
            !active.Any(p => string.Equals(p.ClientId, SelectedLanTargetId, StringComparison.Ordinal)))
        {
            SelectedLanTargetId = "all";
        }

        var allLabel = Loc.Get("L.DataTransfer.Lan.TargetAll");
        if (string.Equals(SelectedLanTargetId, "all", StringComparison.Ordinal))
            SelectedLanTargetName = allLabel;

        ConnectedLanPeers.Clear();
        ConnectedLanPeers.Add(new LanPeerItemViewModel(
            "all", allLabel, string.Empty, "#007AFF",
            isMobile: false, isAll: true,
            isSelected: string.Equals(SelectedLanTargetId, "all", StringComparison.Ordinal)));

        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in active)
        {
            nameCounts.TryGetValue(p.Name, out var seen);
            seen++;
            nameCounts[p.Name] = seen;
            var displayName = seen > 1 ? $"{p.Name} #{seen}" : p.Name;
            var isSelected = string.Equals(p.ClientId, SelectedLanTargetId, StringComparison.Ordinal);
            if (isSelected)
                SelectedLanTargetName = displayName;

            ConnectedLanPeers.Add(new LanPeerItemViewModel(
                p.ClientId,
                displayName,
                p.Platform,
                p.ColorHex,
                LocalWebTransferService.IsMobilePlatform(p.Platform),
                isAll: false,
                isSelected: isSelected));
        }

        OnPropertyChanged(nameof(HasConnectedLanPeers));
        OnPropertyChanged(nameof(ConnectedLanPeersBadge));
        OnPropertyChanged(nameof(HasIndividualLanPeers));
    }

    private void RefreshSharedFiles()
    {
        SharedFiles.Clear();
        foreach (var f in _lanService.GetSharedFiles())
            SharedFiles.Add(f);
        OnPropertyChanged(nameof(HasSharedFiles));
    }

    private void OnLanTransferUpdated(DataTransferProgressEvent ev)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            UpsertTransferRow(LanTransfers, ev);
            OnPropertyChanged(nameof(HasLanTransfers));
        });
    }

    private void OnPeerPauseStateChanged(bool paused)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            IsPeerTransferPaused = paused;
            if (paused)
            {
                PeerBatchDetail = Loc.Get("L.DataTransfer.Batch.PausedStatus");
                if (_activePeerOperation is { IsFinished: false } op)
                    op.Detail = Loc.Get("L.DataTransfer.Batch.PausedStatus");
            }
        });
    }

    private void OnPeerTransferUpdated(DataTransferProgressEvent ev)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            UpsertTransferRow(PeerTransfers, ev);
            OnPropertyChanged(nameof(HasPeerTransfers));

            if (!string.IsNullOrWhiteSpace(ev.TextContent))
                return;

            // Update outgoing batch progress & Operations Center circle
            if (ev.Direction == DataTransferDirection.Outgoing && IsSendingPeerFiles && _batchIsOutgoing)
            {
                var currentDone = _batchCompletedBytesBeforeCurrent + ev.TransferredBytes;
                var pct = _batchTotalBytes > 0
                    ? Math.Clamp(100.0 * currentDone / _batchTotalBytes, 0, 100)
                    : 0;
                PeerBatchProgress = pct;
                if (!IsPeerTransferPaused)
                {
                    var speed = ev.BytesPerSecond > 0 ? $" · {TransferRowViewModel.FormatBytes((long)ev.BytesPerSecond)}/с" : "";
                    PeerBatchDetail = $"{TransferRowViewModel.FormatBytes(currentDone)} / {TransferRowViewModel.FormatBytes(_batchTotalBytes)}{speed}";
                }
                if (_activePeerOperation is { IsFinished: false } op)
                {
                    op.Progress = pct;
                    op.Detail = IsPeerTransferPaused
                        ? Loc.Get("L.DataTransfer.Batch.PausedStatus")
                        : $"{_batchCurrentIndex}/{_batchTotalFiles} · {TransferRowViewModel.FormatBytes(currentDone)} / {TransferRowViewModel.FormatBytes(_batchTotalBytes)}";
                }
                return;
            }

            // Update incoming transfer progress & Operations Center circle
            if (ev.Direction == DataTransferDirection.Incoming)
            {
                if (ev.State == DataTransferState.InProgress)
                {
                    IsReceivingPeerFiles = true;
                    _activeIncomingTransferId = ev.TransferId;
                    var pct = ev.TotalBytes > 0 ? Math.Clamp(100.0 * ev.TransferredBytes / ev.TotalBytes, 0, 100) : 0;
                    PeerBatchTitle = Loc.Format("L.DataTransfer.Batch.ReceivingHeader", ev.FileName);
                    PeerBatchProgress = pct;
                    if (!IsPeerTransferPaused)
                    {
                        var speed = ev.BytesPerSecond > 0 ? $" · {TransferRowViewModel.FormatBytes((long)ev.BytesPerSecond)}/с" : "";
                        PeerBatchDetail = $"{TransferRowViewModel.FormatBytes(ev.TransferredBytes)} / {TransferRowViewModel.FormatBytes(ev.TotalBytes)}{speed}";
                    }

                    if (_activePeerOperation is null || _activePeerOperation.IsFinished)
                    {
                        _activePeerOperation = _operations.Start(new Operation(
                            kind: OperationKind.Transfer,
                            returnPage: Page.DataTransfer,
                            title: Loc.Get("L.DataTransfer.Title"),
                            subtitle: $"{ConnectedPeerName} → {DeviceName}",
                            cancel: CancelPeerTransfer));
                    }

                    _activePeerOperation.Progress = pct;
                    _activePeerOperation.Detail = IsPeerTransferPaused
                        ? Loc.Get("L.DataTransfer.Batch.PausedStatus")
                        : $"{ev.FileName} · {pct:0}%";
                }
                else if (string.Equals(_activeIncomingTransferId, ev.TransferId, StringComparison.Ordinal))
                {
                    IsReceivingPeerFiles = false;
                    _activeIncomingTransferId = null;
                    if (_activePeerOperation is { IsFinished: false } op && !IsSendingPeerFiles)
                    {
                        var opState = ev.State switch
                        {
                            DataTransferState.Completed => OperationState.Done,
                            DataTransferState.Cancelled => OperationState.Cancelled,
                            _ => OperationState.Failed,
                        };
                        op.Finish(opState, ev.FileName);
                        _activePeerOperation = null;
                    }
                }
            }
        });
    }

    private static void UpsertTransferRow(ObservableCollection<TransferRowViewModel> list, DataTransferProgressEvent ev)
    {
        var existing = list.FirstOrDefault(r => string.Equals(r.TransferId, ev.TransferId, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Update(ev);
        }
        else
        {
            list.Insert(0, new TransferRowViewModel(ev));
            while (list.Count > 50)
                list.RemoveAt(list.Count - 1);
        }
    }

    private void OnPeerStateChanged(PeerConnectionState state, string? peerName, PeerTransportMode mode)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            ConnectedPeerName = peerName ?? string.Empty;
            TransportMode = mode;
            PeerState = state;
            if (state != PeerConnectionState.AwaitingApproval)
                HasPendingRequest = false;
            if (state == PeerConnectionState.Connected)
            {
                PeerNotice = string.Empty;
                SaveCurrentConnectedPeer(peerName ?? string.Empty);
            }
            else if (state is PeerConnectionState.Offline or PeerConnectionState.Ready)
                _ = StopAllRemoteControlSessionsAsync(notifyPeer: false);
            OnPropertyChanged(nameof(PeerStatusText));
        });
    }

    private void OnIncomingPeerRequest(PeerConnectionRequest req)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            _pendingRequest = req;
            PendingPeerName = req.PeerName;
            HasPendingRequest = true;
            OnPropertyChanged(nameof(PeerStatusText));
        });
    }

    private void OnPeerStatusMessage(string msg)
    {
        Application.Current?.Dispatcher.InvokeAsync(() => PeerNotice = msg);
    }

    private void ShowTemporaryToast(string message)
    {
        ToastHint = message;
        _ = Task.Run(async () =>
        {
            await Task.Delay(2600).ConfigureAwait(false);
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (ToastHint == message)
                    ToastHint = string.Empty;
            });
        });
    }

    private static BitmapImage? GenerateQrBitmap(string content)
    {
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
            using var qr = new PngByteQRCode(data);
            var png = qr.GetGraphic(6, darkColorRgba: [17, 24, 39, 255], lightColorRgba: [255, 255, 255, 255]);

            var bmp = new BitmapImage();
            using var ms = new MemoryStream(png);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
