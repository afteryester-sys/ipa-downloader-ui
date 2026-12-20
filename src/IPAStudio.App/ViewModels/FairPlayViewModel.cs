using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;
using Microsoft.Win32;

namespace IPAStudio.App.ViewModels;

public enum FairPlayStepState
{
    Pending,
    Active,
    Done,
    Failed
}

public sealed partial class FairPlayStepItem : ObservableObject
{
    public int Index { get; }
    public string Title { get; }
    public string Subtitle { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsDone))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    private FairPlayStepState _state = FairPlayStepState.Pending;

    [ObservableProperty]
    private string _detail = "";

    public bool IsPending => State == FairPlayStepState.Pending;
    public bool IsActive => State == FairPlayStepState.Active;
    public bool IsDone => State == FairPlayStepState.Done;
    public bool IsFailed => State == FairPlayStepState.Failed;

    public FairPlayStepItem(int index, string title, string subtitle)
    {
        Index = index;
        Title = title;
        Subtitle = subtitle;
    }
}

public sealed class SignedAppRow
{
    public SignedAppRecord Record { get; }

    public SignedAppRow(SignedAppRecord record) => Record = record;

    public string DisplayName => Record.DisplayName;
    public string BundleId => string.IsNullOrWhiteSpace(Record.BundleId) ? Path.GetFileName(Record.SourceIpaPath) : Record.BundleId;
    public string ExpiryLabel => Record.ExpiresAtUtc.HasValue
        ? (Record.DaysRemaining >= 0 ? $"Осталось {Record.DaysRemaining} дн." : "Истёк")
        : "Без срока";
    public string LastSignedLabel => Record.LastSignedAtUtc.ToLocalTime().ToString("dd.MM HH:mm");
}

/// <summary>
/// Unified ViewModel for FairPlay &amp; IPA Signing:
///   Tab 0 — FairPlay (3uFPSync): 3uTools AirFair keybag sync for c1f2 / permasigned App Store IPAs.
///   Tab 1 — Подпись IPA:
///     • Mode 0 — Apple ID (plumesign, free 7-day or paid 1-year, with inline 2FA support).
///     • Mode 1 — Certificate .p12 + .mobileprovision (zsign) with 1-click Wi-Fi re-signing.
/// </summary>
public sealed partial class FairPlayViewModel : ObservableObject, IPageAware
{
    private readonly FairPlaySyncService _fairPlay;
    private readonly IpaSignerService _signer;
    private readonly AppleIdSignerService _appleIdSigner;
    private readonly DeviceService _devices;
    private readonly OperationService _operations;
    private readonly SettingsService _settings;

    private INavigator? _navigator;
    private CancellationTokenSource? _statusCts;
    private CancellationTokenSource? _syncCts;
    private CancellationTokenSource? _signCts;
    private string? _lastStatusUdid;

    public ObservableCollection<Device> ConnectedDevices { get; } = new();
    public ObservableCollection<FairPlayStepItem> Steps { get; } = new();
    public ObservableCollection<SignedAppRow> SignedAppsHistory { get; } = new();

    public FairPlayViewModel(
        FairPlaySyncService fairPlay,
        IpaSignerService signer,
        AppleIdSignerService appleIdSigner,
        DeviceService devices,
        OperationService operations,
        SettingsService settings,
        AppActivityTracker? activity = null)
    {
        _fairPlay = fairPlay;
        _signer = signer;
        _appleIdSigner = appleIdSigner;
        _devices = devices;
        _operations = operations;
        _settings = settings;
        activity?.RegisterBusyProbe("fairplay", () => IsSyncing || IsSigning || IsDownloadingZsign || IsDownloadingPlumesign || IsAppleIdLoggingIn);

        InitSteps();
        LoadSavedSignerPaths();
        RefreshToolPaths(force: false);
        RefreshSavedAppleId();
        ReloadSignedHistory();

        _devices.DeviceConnected += (_, _) => RunOnUi(RefreshConnectedDevices);
        _devices.DeviceDisconnected += (_, _) => RunOnUi(RefreshConnectedDevices);
        _devices.DeviceUpdated += (_, _) => RunOnUi(RefreshConnectedDevices);
    }

    // ────────────────────────── Navigation Tabs ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFairPlayTab))]
    [NotifyPropertyChangedFor(nameof(IsSignTab))]
    private int _activeTabIndex;

    public bool IsFairPlayTab => ActiveTabIndex == 0;
    public bool IsSignTab => ActiveTabIndex == 1;

    [RelayCommand]
    private void SetActiveTab(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx) && idx is 0 or 1)
            ActiveTabIndex = idx;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppleIdMode))]
    [NotifyPropertyChangedFor(nameof(IsP12Mode))]
    [NotifyPropertyChangedFor(nameof(CanSignOnly))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyCanExecuteChangedFor(nameof(SignOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private int _signModeIndex; // 0 = Apple ID, 1 = .p12

    public bool IsAppleIdMode => SignModeIndex == 0;
    public bool IsP12Mode => SignModeIndex == 1;

    [RelayCommand]
    private void SetSignMode(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx) && idx is 0 or 1)
        {
            SignModeIndex = idx;
            SignerHasError = false;
            SignerSucceeded = false;
        }
    }

    // ────────────────────────── Device Selection ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDevice))]
    [NotifyPropertyChangedFor(nameof(CanStartSync))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyPropertyChangedFor(nameof(DeviceCaption))]
    [NotifyPropertyChangedFor(nameof(ProfileDeviceMatchText))]
    [NotifyCanExecuteChangedFor(nameof(StartSyncCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshStatusCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private Device? _selectedDevice;

    public bool HasDevice => SelectedDevice is not null;
    public bool CanStartSync => SelectedDevice is not null && !IsSyncing && SyncCooldownSeconds <= 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSync))]
    [NotifyPropertyChangedFor(nameof(PrimaryButtonText))]
    [NotifyCanExecuteChangedFor(nameof(StartSyncCommand))]
    private int _syncCooldownSeconds;

    private async Task StartRetryCooldownAsync(int seconds = 5)
    {
        SyncCooldownSeconds = seconds;
        while (SyncCooldownSeconds > 0)
        {
            await Task.Delay(1000);
            if (SyncCooldownSeconds > 0) SyncCooldownSeconds--;
        }
    }
    public string DeviceCaption => SelectedDevice is null
        ? "Устройство не подключено"
        : $"{SelectedDevice.Model} · iOS {SelectedDevice.OsVersion} · {(DeviceTransport.IsNetwork(SelectedDevice.Udid) ? "Wi-Fi" : "USB")}";

    // ────────────────────────── Tab 0: FairPlay Sync ──────────────────────────

    private void InitSteps()
    {
        Steps.Clear();
        Steps.Add(new FairPlayStepItem(1, "Запрос токена у 3uTools", "step2 (0x64D2) → Grappa"));
        Steps.Add(new FairPlayStepItem(2, "Параметры FairPlay", "com.apple.mobile.iTunes"));
        Steps.Add(new FairPlayStepItem(3, "Канал AirTraffic Control", "com.apple.atc · Keybag"));
        Steps.Add(new FairPlayStepItem(4, "Чтение afsync.rq", "AFC /AirFair/sync/"));
        Steps.Add(new FairPlayStepItem(5, "Получение ключей", "step3 (0x64CC) → afsync.rs"));
        Steps.Add(new FairPlayStepItem(6, "Применение в keybag", "FinishedSyncingMetadata"));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSync))]
    [NotifyPropertyChangedFor(nameof(PrimaryButtonText))]
    [NotifyCanExecuteChangedFor(nameof(StartSyncCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshStatusCommand))]
    private bool _isSyncing;

    [ObservableProperty]
    private bool _isCheckingStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(PrimaryButtonText))]
    private bool _isDeviceAuthorized;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBadgeText))]
    private bool _hasStatusLoaded;

    public string StatusBadgeText => !HasDevice
        ? "Нет устройства"
        : IsCheckingStatus
            ? "Проверка…"
            : !HasStatusLoaded
                ? "Не проверено"
                : IsDeviceAuthorized
                    ? "Авторизован"
                    : "Не авторизован";

    public string PrimaryButtonText => IsSyncing
        ? "Синхронизация…"
        : SyncCooldownSeconds > 0
            ? $"Повторить ({SyncCooldownSeconds} с)"
            : IsDeviceAuthorized
                ? "Повторить синхронизацию"
                : "Активировать FairPlay";

    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusMessage = "Подключите iPhone или iPad и нажмите «Активировать FairPlay».";
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private bool _hasCompletedSuccessfully;
    [ObservableProperty] private string _authNumbersText = "—";
    [ObservableProperty] private string _deviceTypeText = "—";
    [ObservableProperty] private string _keyTypeSupportText = "—";
    [ObservableProperty] private string _certificateSizeText = "—";
    [ObservableProperty] private string _lastSyncTimingText = "";

    // ────────────────────────── Tab 1: Shared Signer Fields ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceIpaDisplay))]
    [NotifyPropertyChangedFor(nameof(CanSignOnly))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyCanExecuteChangedFor(nameof(SignOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private string _sourceIpaPath = "";

    public string SourceIpaDisplay => string.IsNullOrWhiteSpace(SourceIpaPath)
        ? "Выберите или перетащите .ipa"
        : Path.GetFileName(SourceIpaPath);

    [ObservableProperty] private string _customBundleId = "";
    [ObservableProperty] private string _customDisplayName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignOnly))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyCanExecuteChangedFor(nameof(SignOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private bool _isSigning;

    [ObservableProperty] private string _signerStatusText = "Перетащите самописный .ipa и выберите способ подписи.";
    [ObservableProperty] private bool _signerHasError;
    [ObservableProperty] private bool _signerSucceeded;

    public bool HasSignedHistory => SignedAppsHistory.Count > 0;

    // ────────────────────────── Tab 1 · Mode 0: Apple ID (plumesign) ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlumesign))]
    private string? _plumesignPath;

    public bool HasPlumesign => !string.IsNullOrWhiteSpace(PlumesignPath) && File.Exists(PlumesignPath);

    [ObservableProperty] private bool _isDownloadingPlumesign;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppleIdSignedIn))]
    [NotifyPropertyChangedFor(nameof(CanSignOnly))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyCanExecuteChangedFor(nameof(SignOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private string? _appleIdSignedInEmail;

    public bool IsAppleIdSignedIn => !string.IsNullOrWhiteSpace(AppleIdSignedInEmail);

    [ObservableProperty] private string _appleIdEmailInput = "";
    [ObservableProperty] private string _appleIdPasswordInput = "";
    [ObservableProperty] private string _appleIdTwoFactorCode = "";
    [ObservableProperty] private bool _needsAppleIdTwoFactor;
    [ObservableProperty] private bool _isAppleIdLoggingIn;

    // ────────────────────────── Tab 1 · Mode 1: Certificate .p12 (zsign) ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasZsign))]
    private string? _zsignPath;

    public bool HasZsign => !string.IsNullOrWhiteSpace(ZsignPath) && File.Exists(ZsignPath);

    [ObservableProperty] private bool _isDownloadingZsign;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CertFileDisplay))]
    [NotifyPropertyChangedFor(nameof(CanSignOnly))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyCanExecuteChangedFor(nameof(SignOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private string _certPath = "";

    public string CertFileDisplay => string.IsNullOrWhiteSpace(CertPath) ? "Не выбран (.p12)" : Path.GetFileName(CertPath);

    [ObservableProperty] private string _certPassword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProvisionFileDisplay))]
    [NotifyPropertyChangedFor(nameof(CanSignOnly))]
    [NotifyPropertyChangedFor(nameof(CanSignAndInstall))]
    [NotifyCanExecuteChangedFor(nameof(SignOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignAndInstallCommand))]
    private string _provisionPath = "";

    public string ProvisionFileDisplay => string.IsNullOrWhiteSpace(ProvisionPath) ? "Не выбран (.mobileprovision)" : Path.GetFileName(ProvisionPath);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileInfo))]
    [NotifyPropertyChangedFor(nameof(ProfileSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProfileDeviceMatchText))]
    private ProvisioningProfileInfo? _profileInfo;

    public bool HasProfileInfo => ProfileInfo is not null;

    public string ProfileSummaryText
    {
        get
        {
            if (ProfileInfo is not { } p) return "Профиль не загружен";
            var exp = p.ExpirationDate.HasValue
                ? $"до {p.ExpirationDate.Value:dd.MM.yyyy} ({p.DaysRemaining} дн.)"
                : "без даты истечения";
            return $"{p.Name} · {p.TeamName} · {exp}";
        }
    }

    public string ProfileDeviceMatchText
    {
        get
        {
            if (ProfileInfo is not { } p) return "";
            if (p.ProvisionsAllDevices) return "Поддерживает все устройства (Enterprise)";
            if (SelectedDevice is null) return $"Устройств в профиле: {p.ProvisionedUdids.Count}";
            return p.SupportsUdid(SelectedDevice.Udid)
                ? $"UDID {SelectedDevice.Name} найден в профиле ✓"
                : $"Внимание: UDID {SelectedDevice.Name} отсутствует в профиле";
        }
    }

    public bool CanSignOnly
    {
        get
        {
            if (IsSigning || !File.Exists(SourceIpaPath)) return false;
            return IsAppleIdMode
                ? IsAppleIdSignedIn && HasPlumesign
                : File.Exists(CertPath) && File.Exists(ProvisionPath);
        }
    }

    public bool CanSignAndInstall => CanSignOnly && SelectedDevice is not null;

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        RefreshConnectedDevices();
        RefreshToolPaths(force: false);
        RefreshSavedAppleId();
        ReloadSignedHistory();

        if (SelectedDevice is not null && !IsSyncing && _lastStatusUdid != SelectedDevice.Udid)
            _ = LoadStatusAsync(SelectedDevice.Udid);
    }

    partial void OnSelectedDeviceChanged(Device? value)
    {
        HasCompletedSuccessfully = false;
        HasError = false;
        ResetStepStates();
        ProgressPercent = 0;

        if (value is not null)
        {
            if (_lastStatusUdid != value.Udid)
                _ = LoadStatusAsync(value.Udid);
        }
        else
        {
            _lastStatusUdid = null;
            HasStatusLoaded = false;
            IsDeviceAuthorized = false;
            AuthNumbersText = "—";
            DeviceTypeText = "—";
            KeyTypeSupportText = "—";
            CertificateSizeText = "—";
            StatusMessage = "Подключите iPhone или iPad по USB или Wi-Fi.";
        }
    }

    partial void OnCertPathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
        {
            _settings.Current.LastSignerCertPath = value;
            _settings.Save();
        }
    }

    partial void OnProvisionPathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
        {
            _settings.Current.LastSignerProvisionPath = value;
            _settings.Save();
            ProfileInfo = IpaSignerService.ParseMobileProvisionFile(value);
        }
        else
        {
            ProfileInfo = null;
        }
    }

    private void LoadSavedSignerPaths()
    {
        if (!string.IsNullOrWhiteSpace(_settings.Current.LastSignerCertPath) &&
            File.Exists(_settings.Current.LastSignerCertPath))
            CertPath = _settings.Current.LastSignerCertPath;

        if (!string.IsNullOrWhiteSpace(_settings.Current.LastSignerProvisionPath) &&
            File.Exists(_settings.Current.LastSignerProvisionPath))
            ProvisionPath = _settings.Current.LastSignerProvisionPath;
    }

    private void RefreshToolPaths(bool force)
    {
        ZsignPath = _signer.FindZsignPath();
        PlumesignPath = _appleIdSigner.FindPlumesignPath(forceRefresh: force);
    }

    private void RefreshSavedAppleId()
    {
        AppleIdSignedInEmail = _appleIdSigner.GetSavedAccountEmail();
    }

    private void ReloadSignedHistory()
    {
        SignedAppsHistory.Clear();
        foreach (var rec in _signer.LoadHistory())
            SignedAppsHistory.Add(new SignedAppRow(rec));
        OnPropertyChanged(nameof(HasSignedHistory));
    }

    private void RefreshConnectedDevices()
    {
        var currentUdid = SelectedDevice?.Udid;
        var list = _devices.ConnectedDevices.ToList();

        ConnectedDevices.Clear();
        foreach (var d in list)
            ConnectedDevices.Add(d);

        if (currentUdid is not null)
        {
            var match = ConnectedDevices.FirstOrDefault(d => d.Udid == currentUdid);
            if (match is not null)
            {
                SelectedDevice = match;
                return;
            }
        }

        SelectedDevice = ConnectedDevices.FirstOrDefault();
    }

    private void ResetStepStates()
    {
        foreach (var step in Steps)
        {
            step.State = FairPlayStepState.Pending;
            step.Detail = "";
        }
    }

    [RelayCommand]
    private void Back() => _navigator?.GoBack();

    [RelayCommand]
    private void GoHome() => _navigator?.GoTo(Page.Devices);

    // ────────────────────────── FairPlay Sync Commands ──────────────────────────

    [RelayCommand(CanExecute = nameof(CanStartSync))]
    private async Task RefreshStatusAsync()
    {
        if (SelectedDevice is null) return;
        _lastStatusUdid = null;
        await LoadStatusAsync(SelectedDevice.Udid);
    }

    private async Task LoadStatusAsync(string udid)
    {
        _statusCts?.Cancel();
        var cts = new CancellationTokenSource();
        _statusCts = cts;
        _lastStatusUdid = udid;

        IsCheckingStatus = true;
        OnPropertyChanged(nameof(StatusBadgeText));

        try
        {
            var status = await _fairPlay.ReadDeviceStatusAsync(udid, cts.Token);
            if (cts.IsCancellationRequested || SelectedDevice?.Udid != udid) return;

            HasStatusLoaded = true;
            IsDeviceAuthorized = status.IsAuthorized;
            AuthNumbersText = string.IsNullOrWhiteSpace(status.AuthNumbers) ? "—" : status.AuthNumbers;
            DeviceTypeText = status.FairPlayDeviceType.HasValue ? status.FairPlayDeviceType.Value.ToString() : "—";
            KeyTypeSupportText = status.KeyTypeSupportVersion.HasValue ? status.KeyTypeSupportVersion.Value.ToString() : "—";
            CertificateSizeText = status.CertificateBytes > 0 ? $"{status.CertificateBytes} B" : "—";

            if (!IsSyncing)
            {
                if (status.Error is not null)
                {
                    StatusMessage = status.Error;
                    HasError = true;
                }
                else if (status.IsAuthorized)
                {
                    HasError = false;
                    StatusMessage = "На устройстве найден профиль 3uTools FairPlay (3utools.acc).";
                }
                else
                {
                    HasError = false;
                    StatusMessage = "Профиль FairPlay ещё не активирован. Нажмите «Активировать FairPlay».";
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"FairPlayViewModel: LoadStatus failed: {ex.Message}");
        }
        finally
        {
            if (_statusCts == cts)
            {
                IsCheckingStatus = false;
                OnPropertyChanged(nameof(StatusBadgeText));
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartSync))]
    private async Task StartSyncAsync()
    {
        var device = SelectedDevice;
        if (device is null || IsSyncing) return;

        _syncCts?.Cancel();
        var cts = new CancellationTokenSource();
        _syncCts = cts;

        IsSyncing = true;
        HasError = false;
        HasCompletedSuccessfully = false;
        LastSyncTimingText = "";
        ProgressPercent = 4;
        ResetStepStates();
        StatusMessage = "Подключение к серверу 3uTools…";

        var op = _operations.Start(new Operation(
            OperationKind.Transfer,
            Page.FairPlay,
            "FairPlay (3uFPSync)",
            device.Name,
            device,
            cancel: () => cts.Cancel()));

        var progress = new Progress<FairPlaySyncProgress>(p =>
        {
            RunOnUi(() =>
            {
                ProgressPercent = p.Percent;
                StatusMessage = p.StageTitle;
                op.Progress = p.Percent;
                op.Detail = p.StageTitle;

                for (var i = 0; i < Steps.Count; i++)
                {
                    var stepNum = i + 1;
                    if (stepNum < p.StepIndex)
                        Steps[i].State = FairPlayStepState.Done;
                    else if (stepNum == p.StepIndex)
                    {
                        Steps[i].State = p.Percent >= 100 ? FairPlayStepState.Done : FairPlayStepState.Active;
                        if (!string.IsNullOrWhiteSpace(p.Detail))
                            Steps[i].Detail = p.Detail;
                    }
                    else
                        Steps[i].State = FairPlayStepState.Pending;
                }
            });
        });

        try
        {
            var result = await _fairPlay.SyncAsync(device.Udid, progress, cts.Token);
            if (result.Success)
            {
                foreach (var s in Steps) s.State = FairPlayStepState.Done;
                ProgressPercent = 100;
                HasCompletedSuccessfully = true;
                HasError = false;
                IsDeviceAuthorized = true;
                HasStatusLoaded = true;
                if (!string.IsNullOrWhiteSpace(result.AuthNumbers))
                    AuthNumbersText = result.AuthNumbers;
                LastSyncTimingText = $"{result.ElapsedSeconds:0.0} с · rs={result.ResponseBytes} B · sig={result.SignatureBytes} B";
                StatusMessage = $"Устройство авторизовано за {result.ElapsedSeconds:0.0} с.";
                op.Finish(OperationState.Done);

                if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
                    shell.ShowToast("FairPlay активирован", device.Name, "✓");

                _lastStatusUdid = null;
                _ = LoadStatusAsync(device.Udid);
            }
            else
            {
                MarkActiveStepFailed();
                HasError = true;
                StatusMessage = result.Error ?? "Не удалось выполнить синхронизацию FairPlay.";
                op.Finish(cts.IsCancellationRequested ? OperationState.Cancelled : OperationState.Failed, result.Error);
                if (!cts.IsCancellationRequested)
                    _ = StartRetryCooldownAsync(5);
            }
        }
        catch (OperationCanceledException)
        {
            MarkActiveStepFailed();
            StatusMessage = "Синхронизация отменена.";
            op.Finish(OperationState.Cancelled);
        }
        catch (Exception ex)
        {
            MarkActiveStepFailed();
            HasError = true;
            StatusMessage = ex.Message;
            op.Finish(OperationState.Failed, ex.Message);
            AppLog.Warn($"FairPlayViewModel: Sync error: {ex.Message}");
        }
        finally
        {
            IsSyncing = false;
        }
    }

    [RelayCommand]
    private void CancelSync()
    {
        try { _syncCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    // ────────────────────────── Apple ID Commands ──────────────────────────

    [RelayCommand]
    private async Task DownloadPlumesignAsync()
    {
        if (IsDownloadingPlumesign) return;
        IsDownloadingPlumesign = true;
        SignerHasError = false;
        SignerStatusText = "Скачивание plumesign…";
        try
        {
            var (ok, path, err) = await _appleIdSigner.DownloadPlumesignAsync(
                new Progress<string>(msg => RunOnUi(() => SignerStatusText = msg)));
            if (ok && path is not null)
            {
                PlumesignPath = path;
                SignerStatusText = "plumesign установлен. Войдите в Apple ID.";
            }
            else
            {
                SignerHasError = true;
                SignerStatusText = err ?? "Не удалось скачать plumesign.";
            }
        }
        finally
        {
            IsDownloadingPlumesign = false;
        }
    }

    [RelayCommand]
    private async Task LoginAppleIdAsync()
    {
        if (IsAppleIdLoggingIn) return;
        IsAppleIdLoggingIn = true;
        SignerHasError = false;
        SignerSucceeded = false;
        try
        {
            var res = await _appleIdSigner.LoginAsync(
                AppleIdEmailInput,
                AppleIdPasswordInput,
                NeedsAppleIdTwoFactor ? AppleIdTwoFactorCode : null,
                new Progress<string>(msg => RunOnUi(() => SignerStatusText = msg)));

            if (res.Success)
            {
                NeedsAppleIdTwoFactor = false;
                AppleIdTwoFactorCode = "";
                AppleIdPasswordInput = "";
                RefreshSavedAppleId();
                SignerSucceeded = true;
                SignerStatusText = $"Вход выполнен: {AppleIdSignedInEmail}";
            }
            else if (res.NeedsTwoFactor)
            {
                NeedsAppleIdTwoFactor = true;
                SignerHasError = false;
                SignerStatusText = res.Error ?? "Введите 6-значный код подтверждения Apple (2FA).";
            }
            else
            {
                SignerHasError = true;
                SignerStatusText = res.Error ?? "Не удалось войти в Apple ID.";
            }
        }
        finally
        {
            IsAppleIdLoggingIn = false;
        }
    }

    [RelayCommand]
    private async Task LogoutAppleIdAsync()
    {
        await _appleIdSigner.LogoutAsync();
        AppleIdSignedInEmail = null;
        NeedsAppleIdTwoFactor = false;
        AppleIdTwoFactorCode = "";
        SignerHasError = false;
        SignerStatusText = "Вы вышли из Apple ID.";
    }

    // ────────────────────────── File Picker & Signer Commands ──────────────────────────

    [RelayCommand]
    private void PickSourceIpa()
    {
        var dlg = new OpenFileDialog { Filter = "IPA files (*.ipa)|*.ipa|All files (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
            SetSourceIpa(dlg.FileName);
    }

    public void SetSourceIpa(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        SourceIpaPath = path;
        SignerHasError = false;
        SignerSucceeded = false;
        SignerStatusText = $"Выбран файл: {Path.GetFileName(path)}";
    }

    [RelayCommand]
    private void PickCert()
    {
        var dlg = new OpenFileDialog { Filter = "Apple Certificate (*.p12;*.pfx)|*.p12;*.pfx|All files (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
            CertPath = dlg.FileName;
    }

    [RelayCommand]
    private void PickProvision()
    {
        var dlg = new OpenFileDialog { Filter = "Provisioning Profile (*.mobileprovision)|*.mobileprovision|All files (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
            ProvisionPath = dlg.FileName;
    }

    [RelayCommand]
    private async Task DownloadZsignAsync()
    {
        if (IsDownloadingZsign) return;
        IsDownloadingZsign = true;
        SignerHasError = false;
        SignerStatusText = "Скачивание zsign для Windows…";
        try
        {
            var (ok, path, err) = await _signer.TryDownloadZsignAsync(
                new Progress<string>(msg => RunOnUi(() => SignerStatusText = msg)));
            if (ok && path is not null)
            {
                ZsignPath = path;
                SignerStatusText = "zsign установлен.";
            }
            else
            {
                SignerHasError = true;
                SignerStatusText = err ?? "Не удалось скачать zsign.";
            }
        }
        finally
        {
            IsDownloadingZsign = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSignOnly))]
    private Task SignOnlyAsync() => RunSignAsync(installToDevice: false);

    [RelayCommand(CanExecute = nameof(CanSignAndInstall))]
    private Task SignAndInstallAsync() => RunSignAsync(installToDevice: true);

    [RelayCommand]
    private async Task ResignHistoryItemAsync(SignedAppRow? row)
    {
        if (row is null || IsSigning) return;
        if (SelectedDevice is null)
        {
            SignerHasError = true;
            SignerStatusText = "Подключите iPhone (по USB или Wi-Fi) для переподписи.";
            return;
        }

        SignModeIndex = 1;
        SourceIpaPath = row.Record.SourceIpaPath;
        if (File.Exists(row.Record.CertPath)) CertPath = row.Record.CertPath;
        if (File.Exists(row.Record.ProvisionPath)) ProvisionPath = row.Record.ProvisionPath;
        CustomBundleId = row.Record.BundleId;
        CustomDisplayName = row.Record.DisplayName;

        await RunSignAsync(installToDevice: true);
    }

    [RelayCommand]
    private void RemoveHistoryItem(SignedAppRow? row)
    {
        if (row is null) return;
        var list = _signer.LoadHistory().Where(r => r.Id != row.Record.Id).ToList();
        _signer.SaveHistory(list);
        ReloadSignedHistory();
    }

    private async Task RunSignAsync(bool installToDevice)
    {
        if (IsSigning) return;
        _signCts?.Cancel();
        var cts = new CancellationTokenSource();
        _signCts = cts;

        IsSigning = true;
        SignerHasError = false;
        SignerSucceeded = false;
        var targetDevice = installToDevice ? SelectedDevice : null;
        var modeLabel = IsAppleIdMode ? "Apple ID" : "p12";
        var title = targetDevice is not null
            ? $"Подпись ({modeLabel}) → {targetDevice.Name}"
            : $"Подпись IPA ({modeLabel})";

        var op = _operations.Start(new Operation(
            OperationKind.Install,
            Page.FairPlay,
            title,
            Path.GetFileName(SourceIpaPath),
            targetDevice,
            cancel: () => cts.Cancel()));

        try
        {
            if (IsAppleIdMode)
            {
                var res = await _appleIdSigner.SignAndInstallAsync(
                    SourceIpaPath,
                    targetDevice?.Udid,
                    CustomBundleId,
                    CustomDisplayName,
                    new Progress<string>(msg => RunOnUi(() =>
                    {
                        SignerStatusText = msg;
                        op.Detail = msg;
                    })),
                    cts.Token);

                if (res.Success)
                {
                    SignerSucceeded = true;
                    SignerHasError = false;
                    SignerStatusText = targetDevice is not null
                        ? $"Готово! Подписано через Apple ID и установлено на {targetDevice.Name}."
                        : $"Готово! Сохранено: {res.SignedIpaPath}";
                    op.Finish(OperationState.Done);
                    if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
                        shell.ShowToast("Подпись IPA", targetDevice is not null ? $"Установлено на {targetDevice.Name}" : "IPA подписан", "✓");
                }
                else
                {
                    SignerHasError = true;
                    SignerStatusText = res.Error ?? "Не удалось подписать через Apple ID.";
                    op.Finish(cts.IsCancellationRequested ? OperationState.Cancelled : OperationState.Failed, res.Error);
                }
            }
            else
            {
                var result = await _signer.SignAndInstallAsync(
                    sourceIpaPath: SourceIpaPath,
                    p12Path: CertPath,
                    p12Password: CertPassword,
                    mobileProvisionPath: ProvisionPath,
                    customBundleId: CustomBundleId,
                    customDisplayName: CustomDisplayName,
                    targetUdid: targetDevice?.Udid,
                    status: new Progress<string>(msg => RunOnUi(() =>
                    {
                        SignerStatusText = msg;
                        op.Detail = msg;
                    })),
                    ct: cts.Token);

                if (result.Success)
                {
                    SignerSucceeded = true;
                    SignerHasError = false;
                    SignerStatusText = result.Installed
                        ? $"Готово! Подписано и установлено на {targetDevice?.Name} ({(DeviceTransport.IsNetwork(targetDevice?.Udid ?? "") ? "Wi-Fi" : "USB")})."
                        : $"Готово! Сохранено: {result.SignedIpaPath}";
                    op.Finish(OperationState.Done);
                    ReloadSignedHistory();

                    if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
                        shell.ShowToast("Подпись IPA", result.Installed ? $"Установлено на {targetDevice?.Name}" : "IPA подписан", "✓");
                }
                else
                {
                    SignerHasError = true;
                    SignerStatusText = result.Error ?? "Не удалось подписать IPA.";
                    op.Finish(cts.IsCancellationRequested ? OperationState.Cancelled : OperationState.Failed, result.Error);
                }
            }
        }
        finally
        {
            IsSigning = false;
        }
    }

    [RelayCommand]
    private void CancelSign()
    {
        try { _signCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void MarkActiveStepFailed()
    {
        var active = Steps.FirstOrDefault(s => s.State == FairPlayStepState.Active);
        if (active is not null)
            active.State = FairPlayStepState.Failed;
    }

    private static void RunOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
