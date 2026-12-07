using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.App.Views;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;

namespace IPAStudio.App.ViewModels;

public sealed class DeviceActionViewModel
{
    public string TimeText { get; init; } = "";
    public string IconGlyph { get; init; } = "\uE8EA";
    public string Title { get; init; } = "";
    public string Details { get; init; } = "";
    public List<string> Items { get; init; } = new();
    public bool HasItems => Items.Count > 0;
    public bool HasDetails => !string.IsNullOrWhiteSpace(Details);
    public bool Succeeded { get; init; } = true;
    public string Kind { get; init; } = "Connection";
}

public sealed class DeviceActionGroupViewModel
{
    public string DateTitle { get; init; } = "";
    public ObservableCollection<DeviceActionViewModel> Actions { get; } = new();
}

public sealed class DevicePassportViewModel
{
    public DevicePassportRecord Record { get; }
    public string Udid => Record.Udid;
    public string Name => string.IsNullOrWhiteSpace(Record.Name) ? Model : Record.Name;
    public string Model => string.IsNullOrWhiteSpace(Record.Model) ? "iPhone" : Record.Model;
    public string Subtitle => string.IsNullOrWhiteSpace(Record.OsVersion)
        ? Model
        : $"{Model} · iOS {Record.OsVersion}";
    public string LastConnectionType => string.IsNullOrWhiteSpace(Record.LastConnectionType) ? "USB" : Record.LastConnectionType;
    public bool IsOnline { get; init; }
    public string FirstSeenText => Record.FirstSeenAt.ToString("dd.MM.yyyy HH:mm");
    public string LastSeenText => Record.LastSeenAt.ToString("dd.MM.yyyy HH:mm");
    public int ActionCount => Record.Actions.Count;
    public string AppleId => Record.AppleId;
    public bool HasAppleId => !string.IsNullOrWhiteSpace(Record.AppleId);
    public string StorageSummary { get; init; } = "";
    public string BatterySummary { get; init; } = "";
    public List<DeviceInfoRow> InfoRows { get; init; } = new();
    public ObservableCollection<DeviceActionGroupViewModel> ActionGroups { get; } = new();
    public bool HasActions => ActionGroups.Count > 0;

    public bool MatchesQuery(string query, string digitsQuery)
    {
        if (Contains(Name, query) ||
            Contains(Model, query) ||
            Contains(Subtitle, query) ||
            Contains(Udid, query) ||
            Contains(AppleId, query) ||
            Contains(StorageSummary, query) ||
            Contains(BatterySummary, query) ||
            Contains(LastConnectionType, query) ||
            Contains(FirstSeenText, query) ||
            Contains(LastSeenText, query))
        {
            return true;
        }

        if (InfoRows.Any(r => Contains(r.Value, query)))
            return true;

        if (digitsQuery.Length >= 3 && !string.IsNullOrWhiteSpace(Record.PhoneNumber))
        {
            var phoneDigits = ExtractDigits(Record.PhoneNumber);
            if (phoneDigits.Contains(digitsQuery, StringComparison.Ordinal))
                return true;

            // Normalize RU 8... vs +7... prefix when >= 10 digits
            if (digitsQuery.Length >= 10 && phoneDigits.Length >= 10 &&
                phoneDigits[^10..] == digitsQuery[^10..])
            {
                return true;
            }
        }

        return Record.Actions.Any(a =>
            Contains(a.Title, query) ||
            Contains(a.Details, query) ||
            a.Items.Any(item => Contains(item, query)));
    }

    private static bool Contains(string? source, string query) =>
        !string.IsNullOrEmpty(source) && source.Contains(query, StringComparison.OrdinalIgnoreCase);

    public static string ExtractDigits(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        Span<char> buf = stackalloc char[input.Length];
        int len = 0;
        foreach (var ch in input)
        {
            if (char.IsAsciiDigit(ch)) buf[len++] = ch;
        }
        return new string(buf[..len]);
    }

    public DevicePassportViewModel(DevicePassportRecord record, bool isOnline)
    {
        Record = record;
        IsOnline = isOnline;
        StorageSummary = FormatStorage(record);
        BatterySummary = FormatBattery(record);
        InfoRows = BuildInfoRows(record);

        var today = DateTime.Today;
        var yesterday = today.AddDays(-1);
        foreach (var dayGroup in record.Actions
                     .OrderByDescending(a => a.Timestamp)
                     .GroupBy(a => a.Timestamp.Date))
        {
            var dateLabel = dayGroup.Key == today
                ? Loc.Get("L.Stats.Period.Today")
                : dayGroup.Key == yesterday
                    ? Loc.Get("L.Stats.Devices.Yesterday")
                    : dayGroup.Key.ToString("dd.MM.yyyy");

            var groupVm = new DeviceActionGroupViewModel { DateTitle = dateLabel };
            foreach (var action in dayGroup)
            {
                groupVm.Actions.Add(new DeviceActionViewModel
                {
                    TimeText = action.Timestamp.ToString("HH:mm"),
                    IconGlyph = action.Kind switch
                    {
                        "Install" => "\uE896",
                        "Uninstall" => "\uE74D",
                        "CacheClean" => "\uEA99",
                        "PhotoExport" => "\uE8B9",
                        "PhotoImport" => "\uE8B6",
                        _ => "\uE8EA",
                    },
                    Title = action.Title,
                    Details = action.Details,
                    Items = action.Items,
                    Succeeded = action.Succeeded,
                    Kind = action.Kind,
                });
            }
            ActionGroups.Add(groupVm);
        }
    }

    private static List<DeviceInfoRow> BuildInfoRows(DevicePassportRecord r)
    {
        var rows = new List<DeviceInfoRow>();
        void Add(string label, string value, bool copyable = false)
        {
            if (!string.IsNullOrWhiteSpace(value))
                rows.Add(new DeviceInfoRow { Label = label, Value = value, Copyable = copyable });
        }

        Add(Loc.Get("L.DeviceInfo.Model"), r.Model);
        Add(Loc.Get("L.DeviceInfo.ModelIdentifier"), r.ProductType);
        Add(Loc.Get("L.DeviceInfo.HardwareModel"), r.HardwareModel);
        Add(Loc.Get("L.DeviceInfo.HardwarePlatform"), r.HardwarePlatform);
        Add(Loc.Get("L.DeviceInfo.CpuArchitecture"), r.CpuArchitecture);
        Add(Loc.Get("L.DeviceInfo.OsVersion"), r.OsVersion);
        Add(Loc.Get("L.DeviceInfo.Build"), r.BuildVersion);
        Add(Loc.Get("L.DeviceInfo.DeviceClass"), r.DeviceClass);
        Add(Loc.Get("L.DeviceInfo.ActivationState"), r.ActivationState);
        if (!string.IsNullOrWhiteSpace(r.PasswordProtected))
        {
            var passText = string.Equals(r.PasswordProtected, "true", StringComparison.OrdinalIgnoreCase)
                ? Loc.Get("L.Common.Yes")
                : string.Equals(r.PasswordProtected, "false", StringComparison.OrdinalIgnoreCase)
                    ? Loc.Get("L.Common.No")
                    : r.PasswordProtected;
            Add(Loc.Get("L.DeviceInfo.Passcode"), passText);
        }
        Add(Loc.Get("L.DeviceInfo.TimeZone"), r.TimeZone);
        Add(Loc.Get("L.DeviceInfo.SerialNumber"), r.SerialNumber, copyable: true);
        Add("IMEI", r.Imei, copyable: true);
        Add("IMEI 2", r.Imei2, copyable: true);
        Add("MEID", r.Meid, copyable: true);
        Add("UDID", r.Udid, copyable: true);
        Add(Loc.Get("L.DeviceInfo.PhoneNumber"), r.PhoneNumber, copyable: true);
        Add(Loc.Get("L.DeviceInfo.Region"), AppleRegionCodes.Describe(r.RegionInfo));
        Add(Loc.Get("L.DeviceInfo.WifiAddress"), r.WifiAddress, copyable: true);
        Add(Loc.Get("L.DeviceInfo.BluetoothAddress"), r.BluetoothAddress, copyable: true);
        return rows;
    }

    private static string FormatStorage(DevicePassportRecord r)
    {
        if (r.TotalDiskCapacity <= 0) return "";
        var total = OnDeviceViewModel.FormatBytesPublic(r.TotalDiskCapacity);
        if (r.FreeDiskSpace < 0) return total;
        var used = OnDeviceViewModel.FormatBytesPublic(Math.Max(0, r.TotalDiskCapacity - r.FreeDiskSpace));
        var free = OnDeviceViewModel.FormatBytesPublic(r.FreeDiskSpace);
        return Loc.Format("L.DeviceInfo.StorageSummary", used, total, free);
    }

    private static string FormatBattery(DevicePassportRecord r)
    {
        var parts = new List<string>(3);
        if (r.BatteryLevel >= 0) parts.Add($"{r.BatteryLevel}%");
        if (r.BatteryHealthPercent >= 0) parts.Add($"{Loc.Get("L.DeviceInfo.BatteryCapacity")}: {r.BatteryHealthPercent}%");
        if (r.BatteryCycleCount >= 0) parts.Add(Loc.Format("L.DeviceInfo.Cycles", r.BatteryCycleCount));
        return parts.Count > 0 ? string.Join(" · ", parts) : "";
    }
}

public sealed partial class StatisticsViewModel : ObservableObject, IPageAware
{
    private readonly StatisticsService _stats;
    private INavigator? _navigator;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverviewTab))]
    [NotifyPropertyChangedFor(nameof(ActiveTabIndex))]
    private bool _isDevicesTab;

    public bool IsOverviewTab => !IsDevicesTab;
    public int ActiveTabIndex => IsDevicesTab ? 1 : 0;

    [ObservableProperty]
    private string _deviceSearchQuery = "";

    partial void OnDeviceSearchQueryChanged(string value) => ApplyDeviceFilter();

    private readonly List<DevicePassportViewModel> _allDevices = new();

    public ObservableCollection<DevicePassportViewModel> FilteredDevices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDevice))]
    private DevicePassportViewModel? _selectedDevice;

    public bool HasSelectedDevice => SelectedDevice is not null;
    public bool HasAnyDevices => _allDevices.Count > 0;
    public bool HasFilteredDevices => FilteredDevices.Count > 0;

    [ObservableProperty]
    private StatisticsPeriod _selectedPeriod = StatisticsPeriod.Month;

    [ObservableProperty]
    private string _periodTitle = "";

    [ObservableProperty]
    private string _periodSubtitle = "";

    [ObservableProperty]
    private int _totalInstalls;

    [ObservableProperty]
    private int _todayInstalls;

    [ObservableProperty]
    private int _uniqueDevices;

    [ObservableProperty]
    private int _totalIpaDownloads;

    [ObservableProperty]
    private string _ipaVolumeText = "0 GB";

    [ObservableProperty]
    private int _totalFirmwareDownloads;

    [ObservableProperty]
    private string _firmwareVolumeText = "0 GB";

    [ObservableProperty]
    private int _totalConnections;

    [ObservableProperty]
    private ObservableCollection<TopItemStat> _topApps = new();

    [ObservableProperty]
    private ObservableCollection<TopItemStat> _topDevices = new();

    [ObservableProperty]
    private ObservableCollection<MethodBreakdownStat> _methods = new();

    [ObservableProperty]
    private ObservableCollection<TimelinePointStat> _timeline = new();

    [ObservableProperty]
    private ObservableCollection<RecentActivityStat> _recentActivity = new();

    public StatisticsViewModel(StatisticsService stats)
    {
        _stats = stats;
        _stats.StatisticsChanged += (_, _) => RefreshData();
        RefreshData();
    }

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        RefreshData();
    }

    [RelayCommand]
    private void GoBack() => _navigator?.GoBack();

    [RelayCommand]
    private void GoHome() => _navigator?.GoHome();

    [RelayCommand]
    private void SetTab(string tab)
    {
        IsDevicesTab = string.Equals(tab, "Devices", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void CopyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            Clipboard.SetText(value);
            if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
            {
                shell.ShowToast(value, Loc.Get("L.Common.Copied"), "✓");
            }
        }
        catch { /* best effort */ }
    }

    [RelayCommand]
    private void ClearDeviceHistory()
    {
        var prompt = new PasswordPromptWindow("SEREGA")
        {
            Owner = Application.Current?.MainWindow
        };
        if (prompt.ShowDialog() == true)
        {
            _stats.ClearDeviceHistory();
            SelectedDevice = null;
            RefreshData();
        }
    }

    [RelayCommand]
    private void SetPeriod(string periodStr)
    {
        if (Enum.TryParse<StatisticsPeriod>(periodStr, true, out var period))
        {
            SelectedPeriod = period;
            RefreshData();
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        RefreshData();
    }

    [RelayCommand]
    private void ClearStats()
    {
        var confirmed = ModernDialog.Confirm(
            Loc.Get("L.Stats.ClearConfirmText"),
            Loc.Get("L.Stats.ClearConfirmTitle"),
            ModernDialogType.Danger,
            confirmText: Loc.Get("L.Stats.Clear"),
            cancelText: Loc.Get("L.Cancel"),
            isDestructive: true);

        if (confirmed)
        {
            _stats.ClearAll();
            RefreshData();
        }
    }

    public void RefreshData()
    {
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            var summary = _stats.GetSummary(SelectedPeriod);

            TotalInstalls = summary.TotalInstalls;
            TodayInstalls = summary.TodayInstalls;
            UniqueDevices = summary.UniqueDevices;
            TotalIpaDownloads = summary.TotalIpaDownloads;
            IpaVolumeText = summary.IpaVolumeText;
            TotalFirmwareDownloads = summary.TotalFirmwareDownloads;
            FirmwareVolumeText = summary.FirmwareVolumeText;
            TotalConnections = summary.TotalConnections;

            PeriodTitle = SelectedPeriod switch
            {
                StatisticsPeriod.Today => Loc.Get("L.Stats.Period.Today"),
                StatisticsPeriod.Week => Loc.Get("L.Stats.Period.Week"),
                StatisticsPeriod.Month => Loc.Get("L.Stats.Period.Month"),
                StatisticsPeriod.Year => Loc.Get("L.Stats.Period.Year"),
                _ => Loc.Get("L.Stats.Period.AllTime")
            };

            TopApps.Clear();
            foreach (var item in summary.TopApps) TopApps.Add(item);

            TopDevices.Clear();
            foreach (var item in summary.TopDevices) TopDevices.Add(item);

            Methods.Clear();
            foreach (var item in summary.Methods) Methods.Add(item);

            Timeline.Clear();
            foreach (var item in summary.Timeline) Timeline.Add(item);

            RecentActivity.Clear();
            foreach (var item in summary.RecentActivity) RecentActivity.Add(item);

            RefreshDevicePassports();
        });
    }

    private void RefreshDevicePassports()
    {
        var previousUdid = SelectedDevice?.Udid;
        var connected = (App.Services?.GetService(typeof(DeviceService)) as DeviceService)?.ConnectedDevices;
        var onlineUdids = new HashSet<string>(
            connected?.Select(d => d.Udid) ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        _allDevices.Clear();
        foreach (var record in _stats.GetDevicePassports())
        {
            _allDevices.Add(new DevicePassportViewModel(record, onlineUdids.Contains(record.Udid)));
        }

        OnPropertyChanged(nameof(HasAnyDevices));
        ApplyDeviceFilter(previousUdid);
    }

    private void ApplyDeviceFilter(string? preferredUdid = null)
    {
        var udidToSelect = preferredUdid ?? SelectedDevice?.Udid;
        var query = DeviceSearchQuery?.Trim() ?? "";

        FilteredDevices.Clear();
        IEnumerable<DevicePassportViewModel> items = _allDevices;
        if (!string.IsNullOrEmpty(query))
        {
            var digitsQuery = DevicePassportViewModel.ExtractDigits(query);
            items = items.Where(d => d.MatchesQuery(query, digitsQuery));
        }

        foreach (var item in items)
        {
            FilteredDevices.Add(item);
        }

        OnPropertyChanged(nameof(HasFilteredDevices));
        SelectedDevice = (!string.IsNullOrEmpty(udidToSelect)
                ? FilteredDevices.FirstOrDefault(d => string.Equals(d.Udid, udidToSelect, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? FilteredDevices.FirstOrDefault();
    }
}
