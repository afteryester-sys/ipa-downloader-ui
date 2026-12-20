using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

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

/// <summary>
/// ViewModel for the FairPlay (3uFPSync) tool: inspects connected iOS devices' 3uTools FairPlay
/// authorization status and performs the 6-step AirFair keybag sync with live animated progress
/// and full cancellation support.
/// </summary>
public sealed partial class FairPlayViewModel : ObservableObject, IPageAware
{
    private readonly FairPlaySyncService _fairPlay;
    private readonly DeviceService _devices;
    private readonly OperationService _operations;
    private INavigator? _navigator;
    private CancellationTokenSource? _statusCts;
    private CancellationTokenSource? _syncCts;
    private Operation? _activeOp;

    public ObservableCollection<Device> ConnectedDevices { get; } = new();
    public ObservableCollection<FairPlayStepItem> Steps { get; } = new();

    public FairPlayViewModel(
        FairPlaySyncService fairPlay,
        DeviceService devices,
        OperationService operations,
        AppActivityTracker? activity = null)
    {
        _fairPlay = fairPlay;
        _devices = devices;
        _operations = operations;
        activity?.RegisterBusyProbe("fairplay", () => IsSyncing);

        InitSteps();

        _devices.DeviceConnected += (_, _) => RunOnUi(RefreshConnectedDevices);
        _devices.DeviceDisconnected += (_, _) => RunOnUi(RefreshConnectedDevices);
        _devices.DeviceUpdated += (_, _) => RunOnUi(RefreshConnectedDevices);
    }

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
    [NotifyPropertyChangedFor(nameof(HasDevice))]
    [NotifyPropertyChangedFor(nameof(CanStartSync))]
    [NotifyPropertyChangedFor(nameof(DeviceCaption))]
    [NotifyCanExecuteChangedFor(nameof(StartSyncCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshStatusCommand))]
    private Device? _selectedDevice;

    public bool HasDevice => SelectedDevice is not null;
    public bool CanStartSync => SelectedDevice is not null && !IsSyncing;
    public string DeviceCaption => SelectedDevice is null
        ? "Устройство не подключено"
        : $"{SelectedDevice.Model} · iOS {SelectedDevice.OsVersion} · {(DeviceTransport.IsNetwork(SelectedDevice.Udid) ? "Wi-Fi" : "USB")}";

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
        : IsDeviceAuthorized
            ? "Повторить синхронизацию"
            : "Активировать FairPlay";

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _statusMessage = "Подключите iPhone или iPad и нажмите «Активировать FairPlay».";

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private bool _hasCompletedSuccessfully;

    [ObservableProperty]
    private string _authNumbersText = "—";

    [ObservableProperty]
    private string _deviceTypeText = "—";

    [ObservableProperty]
    private string _keyTypeSupportText = "—";

    [ObservableProperty]
    private string _certificateSizeText = "—";

    [ObservableProperty]
    private string _lastSyncTimingText = "";

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        RefreshConnectedDevices();
        if (SelectedDevice is not null && !IsSyncing)
        {
            _ = LoadStatusAsync(SelectedDevice.Udid);
        }
    }

    partial void OnSelectedDeviceChanged(Device? value)
    {
        HasCompletedSuccessfully = false;
        HasError = false;
        ResetStepStates();
        ProgressPercent = 0;

        if (value is not null)
        {
            _ = LoadStatusAsync(value.Udid);
        }
        else
        {
            HasStatusLoaded = false;
            IsDeviceAuthorized = false;
            AuthNumbersText = "—";
            DeviceTypeText = "—";
            KeyTypeSupportText = "—";
            CertificateSizeText = "—";
            StatusMessage = "Подключите iPhone или iPad по USB или Wi-Fi.";
        }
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

    [RelayCommand(CanExecute = nameof(CanStartSync))]
    private async Task RefreshStatusAsync()
    {
        if (SelectedDevice is null) return;
        await LoadStatusAsync(SelectedDevice.Udid);
    }

    private async Task LoadStatusAsync(string udid)
    {
        _statusCts?.Cancel();
        var cts = new CancellationTokenSource();
        _statusCts = cts;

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
                    StatusMessage = "На устройстве уже найден профиль 3uTools FairPlay (3utools.acc). Можно повторить синхронизацию при необходимости.";
                }
                else
                {
                    HasError = false;
                    StatusMessage = "Профиль FairPlay ещё не активирован. Нажмите «Активировать FairPlay» для синхронизации.";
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
        _activeOp = op;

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
                StatusMessage = $"Устройство авторизовано за {result.ElapsedSeconds:0.0} с. Теперь можно устанавливать c1f2 / permasigned IPA без Apple ID.";
                op.Finish(OperationState.Done);

                if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
                    shell.ShowToast("FairPlay активирован", device.Name, "✓");

                _ = LoadStatusAsync(device.Udid);
            }
            else
            {
                MarkActiveStepFailed();
                HasError = true;
                StatusMessage = result.Error ?? "Не удалось выполнить синхронизацию FairPlay.";
                op.Finish(cts.IsCancellationRequested ? OperationState.Cancelled : OperationState.Failed, result.Error);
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
            if (_activeOp == op) _activeOp = null;
        }
    }

    [RelayCommand]
    private void CancelSync()
    {
        try { _syncCts?.Cancel(); } catch (ObjectDisposedException) { }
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
