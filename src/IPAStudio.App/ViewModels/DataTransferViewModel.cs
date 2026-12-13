using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

public sealed partial class DataTransferViewModel : ObservableObject, IPageAware
{
    private readonly LocalWebTransferService _lanService;
    private readonly PeerTransferService _peerService;
    private readonly SettingsService _settings;
    private INavigator? _navigator;
    private PeerConnectionRequest? _pendingRequest;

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
    public ObservableCollection<TransferRowViewModel> LanTransfers { get; } = new();
    public bool HasSharedFiles => SharedFiles.Count > 0;
    public bool HasLanTransfers => LanTransfers.Count > 0;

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
    [ObservableProperty] private bool _isSendingPeerFiles;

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
        SettingsService settings)
    {
        _lanService = lanService;
        _peerService = peerService;
        _settings = settings;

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
        _peerService.DeviceName = DeviceName;
        OwnCode = _peerService.FormattedOwnCode;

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

        RefreshSharedFiles();
    }

    public void OnNavigatedTo(INavigator navigator) => Attach(navigator);

    public void Attach(INavigator navigator)
    {
        _navigator = navigator;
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

    private void AddFilesFromPaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths)
        {
            if (File.Exists(path) && _lanService.AddSharedFile(path) is not null)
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
        _lanService.SendHostText(text);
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
        OwnCode = _peerService.FormattedOwnCode;
        PeerNotice = string.Empty;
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
        _peerService.DisconnectSession(notifyPeer: true);
        PeerNotice = string.Empty;
    }

    [RelayCommand]
    private async Task SendFilesToPeerAsync()
    {
        if (!IsPeerConnected) return;
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = Loc.Get("L.DataTransfer.Peer.PickFilesTitle"),
        };
        if (dlg.ShowDialog() != true) return;
        await SendFilePathsToPeerAsync(dlg.FileNames).ConfigureAwait(true);
    }

    private async Task SendFilePathsToPeerAsync(IEnumerable<string> paths)
    {
        var valid = paths.Where(File.Exists).ToList();
        if (valid.Count == 0) return;

        IsSendingPeerFiles = true;
        PeerNotice = string.Empty;
        try
        {
            foreach (var file in valid)
                await _peerService.SendFileAsync(file).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            PeerNotice = ex.Message;
        }
        finally
        {
            IsSendingPeerFiles = false;
        }
    }

    // ===== Event handlers =====

    private void OnSharedFilesChanged()
    {
        Application.Current?.Dispatcher.InvokeAsync(RefreshSharedFiles);
    }

    private void OnLanPeersChanged()
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            ConnectedLanPeersCount = _lanService.ConnectedPeerCount;
            OnPropertyChanged(nameof(HasConnectedLanPeers));
            OnPropertyChanged(nameof(ConnectedLanPeersBadge));
        });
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

    private void OnPeerTransferUpdated(DataTransferProgressEvent ev)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            UpsertTransferRow(PeerTransfers, ev);
            OnPropertyChanged(nameof(HasPeerTransfers));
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
                PeerNotice = string.Empty;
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
