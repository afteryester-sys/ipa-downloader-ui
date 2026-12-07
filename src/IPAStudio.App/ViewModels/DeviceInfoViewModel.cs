using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;

namespace IPAStudio.App.ViewModels;

/// <summary>A single label/value row shown on the device information screen.</summary>
public sealed class DeviceInfoRow
{
    public required string Label { get; init; }
    public required string Value { get; init; }

    /// <summary>
    /// Shows a copy button for this row. Set only for identifiers people actually need
    /// to paste elsewhere (serial, IMEI, MEID, UDID); a button on every row would be
    /// noise, and nobody copies "iPhone 14 Pro".
    /// </summary>
    public bool Copyable { get; init; }
}

/// <summary>
/// Read-only detail screen for a connected device. Shows the associated Apple ID
/// (best effort) plus hardware and storage details read via ideviceinfo. Extra
/// details (disk usage, Apple ID) are fetched lazily when the page opens.
/// </summary>
public sealed partial class DeviceInfoViewModel : ObservableObject, IPageAware
{
    private readonly DeviceService _devices;
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private INavigator? _navigator;

    private Device? _device;

    [ObservableProperty]
    private string _deviceName = "";

    [ObservableProperty]
    private string _modelLine = "";

    [ObservableProperty]
    private string _appleId = "";

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>Storage usage as a 0-100 percentage, or -1 when unknown.</summary>
    [ObservableProperty]
    private double _storageUsedPercent = -1;

    [ObservableProperty]
    private string _storageSummary = "";

    /// <summary>Battery charge level 0-100; -1 = unknown.</summary>
    [ObservableProperty]
    private int _batteryLevel = -1;

    /// <summary>True when battery level is known (>= 0), so the card is shown.</summary>
    public bool BatteryVisible => BatteryLevel >= 0;

    partial void OnBatteryLevelChanged(int value) => OnPropertyChanged(nameof(BatteryVisible));

    /// <summary>Placeholder for future charging state; false until ideviceinfo reports it.</summary>
    [ObservableProperty]
    private bool _batteryCharging;

    /// <summary>Transient "Copied" confirmation; empty when nothing to show.</summary>
    [ObservableProperty]
    private string _copyStatus = "";

    public ObservableCollection<DeviceInfoRow> Rows { get; } = new();

    public DeviceInfoViewModel(DeviceService devices, AuthService auth, SettingsService settings)
    {
        _devices = devices;
        _auth = auth;
        _settings = settings;
    }

    public void SetDevice(Device device) => _device = device;

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        if (_device is null) return;

        Render();
        _ = LoadExtraAsync();
    }

    private async Task LoadExtraAsync()
    {
        if (_device is null) return;
        IsLoading = true;
        try
        {
            await _devices.EnrichInfoAsync(_device);
            if (string.IsNullOrEmpty(_device.AppleId))
            {
                var id = await _devices.TryReadAppleIdAsync(_device.Udid);
                if (!string.IsNullOrEmpty(id))
                {
                    _device.AppleId = id;
                }
            }
        }
        catch { /* show whatever we already have */ }
        finally
        {
            IsLoading = false;
            Render();
            if (_device is not null && App.Services?.GetService(typeof(StatisticsService)) is StatisticsService stats)
            {
                stats.UpsertDevicePassport(_device);
            }
        }
    }

    private void Render()
    {
        if (_device is null) return;

        DeviceName = _device.Name;
        ModelLine = string.IsNullOrEmpty(_device.Model)
            ? $"iOS {_device.OsVersion}"
            : $"{_device.Model} · iOS {_device.OsVersion}";

        // Apple ID: only show what the device actually exposes or what was previously cached for this UDID.
        // Never fall back to the PC's IPA Studio login — that belongs to the App Store downloader, not the device.
        var knownAccount = !string.IsNullOrWhiteSpace(_device.AppleId)
            ? _device.AppleId
            : (_settings.Current.DeviceAppleIds.TryGetValue(_device.Udid, out var cachedId) && !string.IsNullOrWhiteSpace(cachedId))
                ? cachedId
                : null;

        AppleId = knownAccount ?? (IsLoading
            ? Loc.Get("L.DeviceInfo.Detecting")
            : Loc.Get("L.DeviceInfo.AppleIdHidden"));

        StorageSummary = FormatStorage(_device);
        StorageUsedPercent = _device is { TotalDiskCapacity: > 0, FreeDiskSpace: >= 0 }
            ? Math.Clamp(100.0 * (_device.TotalDiskCapacity - _device.FreeDiskSpace) / _device.TotalDiskCapacity, 0, 100)
            : -1;

        // Battery card
        BatteryLevel = _device.BatteryLevel;

        Rows.Clear();
        // Always show the battery-capacity row, even when the value can't be read,
        // so the item is present in the list (with an honest fallback string).
        Rows.Add(new DeviceInfoRow
        {
            Label = Loc.Get("L.DeviceInfo.BatteryCapacity"),
            Value = FormatBatteryHealth(_device),
        });
        AddRow(Loc.Get("L.DeviceInfo.Model"), _device.Model);
        AddRow(Loc.Get("L.DeviceInfo.ModelIdentifier"), _device.ProductType);
        AddRow(Loc.Get("L.DeviceInfo.HardwareModel"), _device.HardwareModel);
        AddRow(Loc.Get("L.DeviceInfo.HardwarePlatform"), _device.HardwarePlatform);
        AddRow(Loc.Get("L.DeviceInfo.CpuArchitecture"), _device.CpuArchitecture);
        AddRow(Loc.Get("L.DeviceInfo.OsVersion"), _device.OsVersion);
        AddRow(Loc.Get("L.DeviceInfo.Build"), _device.BuildVersion);
        AddRow(Loc.Get("L.DeviceInfo.DeviceClass"), _device.DeviceClass);
        AddRow(Loc.Get("L.DeviceInfo.ActivationState"), _device.ActivationState);
        AddRow(Loc.Get("L.DeviceInfo.Passcode"), FormatBool(_device.PasswordProtected));
        AddRow(Loc.Get("L.DeviceInfo.TimeZone"), _device.TimeZone);
        // Identifiers get a copy button: these are the values people transcribe into
        // warranty checks, carrier forms and provisioning profiles, where a typo in a
        // 40-character UDID is both easy to make and hard to spot.
        AddRow(Loc.Get("L.DeviceInfo.SerialNumber"), _device.SerialNumber, copyable: true);
        AddRow("IMEI", _device.Imei, copyable: true);
        AddRow("IMEI 2", _device.Imei2, copyable: true);
        AddRow("MEID", _device.Meid, copyable: true);
        AddRow("UDID", _device.Udid, copyable: true);
        AddRow(Loc.Get("L.DeviceInfo.PhoneNumber"), _device.PhoneNumber);
        // Shown as "LL/A · США": the code stays first because that is what warranty and
        // carrier lookups ask for, with the country spelled out for everyone else.
        AddRow(Loc.Get("L.DeviceInfo.Region"), AppleRegionCodes.Describe(_device.RegionInfo));
        AddRow(Loc.Get("L.DeviceInfo.WifiAddress"), _device.WifiAddress);
        AddRow(Loc.Get("L.DeviceInfo.BluetoothAddress"), _device.BluetoothAddress);
    }

    private void AddRow(string label, string value, bool copyable = false)
    {
        if (!string.IsNullOrWhiteSpace(value))
            Rows.Add(new DeviceInfoRow { Label = label, Value = value, Copyable = copyable });
    }

    private static string FormatBool(string raw)
    {
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
            return Loc.Get("L.Common.Yes");
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            return Loc.Get("L.Common.No");
        return raw;
    }

    /// <summary>
    /// Formats the remaining battery capacity (iOS "Maximum Capacity") plus cycle
    /// count when available, e.g. "89% · 320 cycles". Empty when nothing was read.
    /// </summary>
    private string FormatBatteryHealth(Device device)
    {
        var parts = new List<string>(2);
        if (device.BatteryHealthPercent >= 0)
            parts.Add($"{device.BatteryHealthPercent}%");
        if (device.BatteryCycleCount >= 0)
            parts.Add(Loc.Format("L.DeviceInfo.Cycles", device.BatteryCycleCount));

        if (parts.Count > 0)
            return string.Join(" · ", parts);

        if (IsLoading) return Loc.Get("L.DeviceInfo.Detecting");

        // Battery health comes from the diagnostics relay (AppleSmartBattery), which iOS
        // only exposes on an unlocked, trusted device — and some iOS builds close it over
        // USB entirely. The old text always said "unlock the device", which was
        // misleading whenever that was not the cause, so show what actually happened when
        // we know it.
        return string.IsNullOrEmpty(device.BatteryHealthError)
            ? Loc.Get("L.Battery.Unavailable")
            : Loc.Format("L.Battery.UnavailableReason", device.BatteryHealthError);
    }

    private static string FormatStorage(Device device)
    {
        if (device.TotalDiskCapacity <= 0) return "";
        var total = FormatBytes(device.TotalDiskCapacity);
        if (device.FreeDiskSpace < 0) return total;

        var used = FormatBytes(device.TotalDiskCapacity - device.FreeDiskSpace);
        var free = FormatBytes(device.FreeDiskSpace);
        return Loc.Format("L.DeviceInfo.StorageSummary", used, total, free);
    }

    private static string FormatBytes(long bytes)
    {
        // Apple reports storage in DECIMAL units (1 GB = 1000 MB) everywhere the
        // user sees it — iOS Settings, Finder and iTunes. Using binary units
        // (÷1024) here made a 128 GB iPhone read as "119 GB", which looked wrong.
        // Divide by 1000 so our numbers match what the device itself shows.
        string[] units =
        {
            Loc.Get("L.Unit.B"), Loc.Get("L.Unit.KB"), Loc.Get("L.Unit.MB"),
            Loc.Get("L.Unit.GB"), Loc.Get("L.Unit.TB"),
        };
        double value = bytes;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        // Whole numbers for GB/TB (matches iOS), one decimal for smaller units.
        return unit >= 3 ? $"{value:0.#} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    /// <summary>
    /// Copies an identifier to the clipboard and briefly confirms it on screen.
    /// </summary>
    [RelayCommand]
    private void CopyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        try
        {
            // Can throw when another process holds the clipboard open. WPF's Clipboard
            // already retries internally, so no retry count is passed here — the four
            // argument overload with retryTimes/retryDelay belongs to WinForms, not WPF.
            // copy: true keeps the value on the clipboard after this app exits.
            Clipboard.SetDataObject(value, true);
            _ = FlashCopiedAsync(Loc.Get("L.Common.Copied"));
        }
        catch
        {
            _ = FlashCopiedAsync(Loc.Get("L.Common.CopyFailed"));
        }
    }

    /// <summary>
    /// Shows a short confirmation, then clears it. Uses a token so that rapid taps on
    /// several rows don't have an earlier timer wipe the newest message.
    /// </summary>
    private async Task FlashCopiedAsync(string message)
    {
        var token = ++_copyFlashToken;
        CopyStatus = message;
        await Task.Delay(1600);
        if (_copyFlashToken == token) CopyStatus = "";
    }

    private int _copyFlashToken;

    [RelayCommand]
    private void Back() => _navigator?.GoTo(Page.Devices);
}
