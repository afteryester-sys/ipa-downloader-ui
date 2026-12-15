using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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

public sealed partial class MonthPickerItem : ObservableObject
{
    public int Year { get; init; }
    public int Month { get; init; }
    public string ShortName { get; init; } = "";
    public bool HasData { get; init; }
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class DeviceDateOptionViewModel : ObservableObject
{
    public DateTime DateValue { get; init; }
    public string Label { get; init; } = "";
    public int Count { get; init; }
    [ObservableProperty] private bool _isSelected;
}

public sealed class DeviceDayGroupViewModel
{
    public string DayTitle { get; init; } = "";
    public DateTime DayDate { get; init; }
    public ObservableCollection<DevicePassportViewModel> Devices { get; } = new();
}

public sealed class DeviceMonthGroupViewModel
{
    public string MonthTitle { get; init; } = "";
    public int Year { get; init; }
    public int Month { get; init; }
    public int DeviceCount { get; set; }
    public ObservableCollection<DeviceDayGroupViewModel> DayGroups { get; } = new();
}

public sealed partial class DevicePassportViewModel : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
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
    public ObservableCollection<DeviceMonthGroupViewModel> GroupedDevices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDevice))]
    private DevicePassportViewModel? _selectedDevice;

    partial void OnSelectedDeviceChanged(DevicePassportViewModel? value)
    {
        foreach (var d in _allDevices)
            d.IsSelected = ReferenceEquals(d, value);
    }

    public bool HasSelectedDevice => SelectedDevice is not null;
    public bool HasAnyDevices => _allDevices.Count > 0;
    public bool HasFilteredDevices => FilteredDevices.Count > 0;

    // ===== Overview Custom Month Picker =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPeriodIndex))]
    private StatisticsPeriod _selectedPeriod = StatisticsPeriod.Month;

    [ObservableProperty]
    private bool _isMonthPickerOpen;

    [ObservableProperty]
    private int _pickerYear = DateTime.Now.Year;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomMonthSelected))]
    [NotifyPropertyChangedFor(nameof(CustomMonthBadgeText))]
    [NotifyPropertyChangedFor(nameof(SelectedPeriodIndex))]
    private int? _customYear;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomMonthSelected))]
    [NotifyPropertyChangedFor(nameof(CustomMonthBadgeText))]
    [NotifyPropertyChangedFor(nameof(SelectedPeriodIndex))]
    private int? _customMonth;

    public bool IsCustomMonthSelected => CustomYear.HasValue && CustomMonth.HasValue;
    public int SelectedPeriodIndex => IsCustomMonthSelected ? -1 : (int)SelectedPeriod;
    public string CustomMonthBadgeText => IsCustomMonthSelected
        ? FormatMonthYear(CustomYear!.Value, CustomMonth!.Value)
        : "";

    public ObservableCollection<MonthPickerItem> PickerMonths { get; } = new();

    // ===== Devices Tab Date Filter (All / By Day / By Month) =====
    [ObservableProperty]
    private bool _isDeviceDateFilterOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDeviceFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsDeviceFilterDay))]
    [NotifyPropertyChangedFor(nameof(IsDeviceFilterMonth))]
    private string _deviceDateFilterMode = "All";

    public bool IsDeviceFilterAll => DeviceDateFilterMode == "All";
    public bool IsDeviceFilterDay => DeviceDateFilterMode == "Day";
    public bool IsDeviceFilterMonth => DeviceDateFilterMode == "Month";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveDeviceDateFilter))]
    [NotifyPropertyChangedFor(nameof(ActiveDeviceDateFilterText))]
    private DateTime? _selectedDeviceFilterDay;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveDeviceDateFilter))]
    [NotifyPropertyChangedFor(nameof(ActiveDeviceDateFilterText))]
    private DateTime? _selectedDeviceFilterMonth;

    public bool HasActiveDeviceDateFilter => SelectedDeviceFilterDay.HasValue || SelectedDeviceFilterMonth.HasValue;
    public string ActiveDeviceDateFilterText =>
        SelectedDeviceFilterDay.HasValue
            ? SelectedDeviceFilterDay.Value.ToString("dd.MM.yyyy")
            : SelectedDeviceFilterMonth.HasValue
                ? FormatMonthYear(SelectedDeviceFilterMonth.Value.Year, SelectedDeviceFilterMonth.Value.Month)
                : "";

    public ObservableCollection<DeviceDateOptionViewModel> AvailableDeviceDays { get; } = new();
    public ObservableCollection<DeviceDateOptionViewModel> AvailableDeviceMonths { get; } = new();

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
            CustomYear = null;
            CustomMonth = null;
            IsMonthPickerOpen = false;
            SelectedPeriod = period;
            RefreshData();
        }
    }

    [RelayCommand]
    private void ToggleMonthPicker()
    {
        if (!IsMonthPickerOpen)
        {
            PickerYear = CustomYear ?? DateTime.Now.Year;
            RebuildPickerMonths();
        }
        IsMonthPickerOpen = !IsMonthPickerOpen;
    }

    [RelayCommand]
    private void CloseMonthPicker() => IsMonthPickerOpen = false;

    [RelayCommand]
    private void PrevPickerYear()
    {
        if (PickerYear > 2020)
        {
            PickerYear--;
            RebuildPickerMonths();
        }
    }

    [RelayCommand]
    private void NextPickerYear()
    {
        if (PickerYear < DateTime.Now.Year + 1)
        {
            PickerYear++;
            RebuildPickerMonths();
        }
    }

    [RelayCommand]
    private void SelectCustomMonth(MonthPickerItem? item)
    {
        if (item is null) return;
        CustomYear = item.Year;
        CustomMonth = item.Month;
        IsMonthPickerOpen = false;
        RebuildPickerMonths();
        RefreshData();
    }

    [RelayCommand]
    private void SelectDevice(DevicePassportViewModel? device)
    {
        if (device is not null)
            SelectedDevice = device;
    }

    [RelayCommand]
    private void ToggleDeviceDateFilter()
    {
        IsDeviceDateFilterOpen = !IsDeviceDateFilterOpen;
    }

    [RelayCommand]
    private void SetDeviceDateFilterMode(string mode)
    {
        DeviceDateFilterMode = mode;
        if (mode == "All")
        {
            SelectedDeviceFilterDay = null;
            SelectedDeviceFilterMonth = null;
            IsDeviceDateFilterOpen = false;
            ApplyDeviceFilter();
        }
    }

    [RelayCommand]
    private void SelectDeviceFilterDay(DeviceDateOptionViewModel? option)
    {
        if (option is null) return;
        SelectedDeviceFilterMonth = null;
        SelectedDeviceFilterDay = option.DateValue.Date;
        DeviceDateFilterMode = "Day";
        IsDeviceDateFilterOpen = false;
        UpdateDeviceDateOptionSelection();
        ApplyDeviceFilter();
    }

    [RelayCommand]
    private void SelectDeviceFilterMonth(DeviceDateOptionViewModel? option)
    {
        if (option is null) return;
        SelectedDeviceFilterDay = null;
        SelectedDeviceFilterMonth = new DateTime(option.DateValue.Year, option.DateValue.Month, 1);
        DeviceDateFilterMode = "Month";
        IsDeviceDateFilterOpen = false;
        UpdateDeviceDateOptionSelection();
        ApplyDeviceFilter();
    }

    [RelayCommand]
    private void ClearDeviceDateFilter()
    {
        SelectedDeviceFilterDay = null;
        SelectedDeviceFilterMonth = null;
        DeviceDateFilterMode = "All";
        IsDeviceDateFilterOpen = false;
        UpdateDeviceDateOptionSelection();
        ApplyDeviceFilter();
    }

    private void RebuildPickerMonths()
    {
        var available = new HashSet<(int, int)>(_stats.GetAvailableYearMonths());
        var culture = CultureInfo.CurrentUICulture;
        PickerMonths.Clear();
        for (var m = 1; m <= 12; m++)
        {
            var raw = culture.DateTimeFormat.GetAbbreviatedMonthName(m).TrimEnd('.');
            var shortName = raw.Length > 0 ? char.ToUpper(raw[0], culture) + raw[1..] : m.ToString();
            PickerMonths.Add(new MonthPickerItem
            {
                Year = PickerYear,
                Month = m,
                ShortName = shortName,
                HasData = available.Contains((PickerYear, m)),
                IsSelected = CustomYear == PickerYear && CustomMonth == m
            });
        }
    }

    private static string FormatMonthYear(int year, int month)
    {
        var culture = CultureInfo.CurrentUICulture;
        var name = culture.DateTimeFormat.GetMonthName(month);
        if (!string.IsNullOrEmpty(name))
            name = char.ToUpper(name[0], culture) + name[1..];
        return $"{name} {year}";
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
            var summary = _stats.GetSummary(SelectedPeriod, CustomYear, CustomMonth);

            TotalInstalls = summary.TotalInstalls;
            TodayInstalls = summary.TodayInstalls;
            UniqueDevices = summary.UniqueDevices;
            TotalIpaDownloads = summary.TotalIpaDownloads;
            IpaVolumeText = summary.IpaVolumeText;
            TotalFirmwareDownloads = summary.TotalFirmwareDownloads;
            FirmwareVolumeText = summary.FirmwareVolumeText;
            TotalConnections = summary.TotalConnections;

            PeriodTitle = IsCustomMonthSelected
                ? FormatMonthYear(CustomYear!.Value, CustomMonth!.Value)
                : SelectedPeriod switch
                {
                    StatisticsPeriod.Today => Loc.Get("L.Stats.Period.Today"),
                    StatisticsPeriod.Week => Loc.Get("L.Stats.Period.Week"),
                    StatisticsPeriod.Month => FormatMonthYear(DateTime.Now.Year, DateTime.Now.Month),
                    StatisticsPeriod.Year => DateTime.Now.Year.ToString(),
                    _ => Loc.Get("L.Stats.Period.AllTime")
                };

            RebuildPickerMonths();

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
        RebuildDeviceDateOptions();
        ApplyDeviceFilter(previousUdid);
    }

    private void RebuildDeviceDateOptions()
    {
        var dayCounts = new Dictionary<DateTime, int>();
        var monthCounts = new Dictionary<DateTime, int>();

        foreach (var d in _allDevices)
        {
            var seenDays = new HashSet<DateTime> { d.Record.LastSeenAt.Date };
            foreach (var a in d.Record.Actions)
                seenDays.Add(a.Timestamp.Date);

            foreach (var day in seenDays)
                dayCounts[day] = dayCounts.GetValueOrDefault(day) + 1;

            foreach (var month in seenDays.Select(x => new DateTime(x.Year, x.Month, 1)).Distinct())
                monthCounts[month] = monthCounts.GetValueOrDefault(month) + 1;
        }

        var today = DateTime.Today;
        var yesterday = today.AddDays(-1);

        AvailableDeviceDays.Clear();
        foreach (var kv in dayCounts.OrderByDescending(x => x.Key).Take(31))
        {
            var suffix = kv.Key == today
                ? $" ({Loc.Get("L.Stats.Period.Today")})"
                : kv.Key == yesterday
                    ? $" ({Loc.Get("L.Stats.Devices.Yesterday")})"
                    : "";
            AvailableDeviceDays.Add(new DeviceDateOptionViewModel
            {
                DateValue = kv.Key,
                Label = kv.Key.ToString("dd.MM.yyyy") + suffix,
                Count = kv.Value,
                IsSelected = SelectedDeviceFilterDay.HasValue && SelectedDeviceFilterDay.Value.Date == kv.Key
            });
        }

        AvailableDeviceMonths.Clear();
        foreach (var kv in monthCounts.OrderByDescending(x => x.Key).Take(24))
        {
            AvailableDeviceMonths.Add(new DeviceDateOptionViewModel
            {
                DateValue = kv.Key,
                Label = FormatMonthYear(kv.Key.Year, kv.Key.Month),
                Count = kv.Value,
                IsSelected = SelectedDeviceFilterMonth.HasValue
                    && SelectedDeviceFilterMonth.Value.Year == kv.Key.Year
                    && SelectedDeviceFilterMonth.Value.Month == kv.Key.Month
            });
        }
    }

    private void UpdateDeviceDateOptionSelection()
    {
        foreach (var opt in AvailableDeviceDays)
            opt.IsSelected = SelectedDeviceFilterDay.HasValue && SelectedDeviceFilterDay.Value.Date == opt.DateValue.Date;
        foreach (var opt in AvailableDeviceMonths)
            opt.IsSelected = SelectedDeviceFilterMonth.HasValue
                && SelectedDeviceFilterMonth.Value.Year == opt.DateValue.Year
                && SelectedDeviceFilterMonth.Value.Month == opt.DateValue.Month;
    }

    private static bool MatchesDeviceDay(DevicePassportViewModel d, DateTime day)
    {
        if (d.Record.LastSeenAt.Date == day || d.Record.FirstSeenAt.Date == day)
            return true;
        return d.Record.Actions.Any(a => a.Timestamp.Date == day);
    }

    private static bool MatchesDeviceMonth(DevicePassportViewModel d, int year, int month)
    {
        if ((d.Record.LastSeenAt.Year == year && d.Record.LastSeenAt.Month == month) ||
            (d.Record.FirstSeenAt.Year == year && d.Record.FirstSeenAt.Month == month))
            return true;
        return d.Record.Actions.Any(a => a.Timestamp.Year == year && a.Timestamp.Month == month);
    }

    private void ApplyDeviceFilter(string? preferredUdid = null)
    {
        var udidToSelect = preferredUdid ?? SelectedDevice?.Udid;
        var query = DeviceSearchQuery?.Trim() ?? "";

        FilteredDevices.Clear();
        GroupedDevices.Clear();

        IEnumerable<DevicePassportViewModel> items = _allDevices;
        if (SelectedDeviceFilterDay.HasValue)
        {
            var day = SelectedDeviceFilterDay.Value.Date;
            items = items.Where(d => MatchesDeviceDay(d, day));
        }
        else if (SelectedDeviceFilterMonth.HasValue)
        {
            var ym = SelectedDeviceFilterMonth.Value;
            items = items.Where(d => MatchesDeviceMonth(d, ym.Year, ym.Month));
        }

        if (!string.IsNullOrEmpty(query))
        {
            var digitsQuery = DevicePassportViewModel.ExtractDigits(query);
            items = items.Where(d => d.MatchesQuery(query, digitsQuery));
        }

        var ordered = items.OrderByDescending(d => d.Record.LastSeenAt).ToList();
        foreach (var item in ordered)
            FilteredDevices.Add(item);

        var today = DateTime.Today;
        var yesterday = today.AddDays(-1);
        var culture = CultureInfo.CurrentUICulture;

        foreach (var monthGroup in ordered.GroupBy(d => (d.Record.LastSeenAt.Year, d.Record.LastSeenAt.Month)))
        {
            var mgVm = new DeviceMonthGroupViewModel
            {
                Year = monthGroup.Key.Year,
                Month = monthGroup.Key.Month,
                MonthTitle = FormatMonthYear(monthGroup.Key.Year, monthGroup.Key.Month),
                DeviceCount = monthGroup.Count()
            };

            foreach (var dayGroup in monthGroup.GroupBy(d => d.Record.LastSeenAt.Date))
            {
                string dayTitle;
                if (dayGroup.Key == today)
                    dayTitle = $"{dayGroup.Key.ToString("d MMMM", culture)} · {Loc.Get("L.Stats.Period.Today")}";
                else if (dayGroup.Key == yesterday)
                    dayTitle = $"{dayGroup.Key.ToString("d MMMM", culture)} · {Loc.Get("L.Stats.Devices.Yesterday")}";
                else
                    dayTitle = dayGroup.Key.ToString("d MMMM", culture);

                var dgVm = new DeviceDayGroupViewModel
                {
                    DayDate = dayGroup.Key,
                    DayTitle = dayTitle
                };
                foreach (var dev in dayGroup)
                    dgVm.Devices.Add(dev);

                mgVm.DayGroups.Add(dgVm);
            }

            GroupedDevices.Add(mgVm);
        }

        OnPropertyChanged(nameof(HasFilteredDevices));
        SelectedDevice = (!string.IsNullOrEmpty(udidToSelect)
                ? FilteredDevices.FirstOrDefault(d => string.Equals(d.Udid, udidToSelect, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? FilteredDevices.FirstOrDefault();
    }
}
