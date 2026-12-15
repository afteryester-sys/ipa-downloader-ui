using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

public sealed class StatisticsService
{
    private readonly string _storagePath;
    private readonly string _deviceHistoryPath;
    private readonly ToolLocator _tools;
    private readonly object _lock = new();
    private StatisticsStore _store = new();
    private DeviceHistoryStore _deviceStore = new();

    private const int MaxStoredDevices = 250;
    private const int MaxActionsPerDevice = 150;
    private const int MaxItemsPerAction = 50;

    public event EventHandler? StatisticsChanged;

    public StatisticsService(ToolLocator? tools = null)
    {
        _tools = tools ?? new ToolLocator();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(localAppData, "IPAStudio");
        Directory.CreateDirectory(dir);
        _storagePath = Path.Combine(dir, "statistics.json");
        _deviceHistoryPath = Path.Combine(dir, "device_history.json");

        if (!File.Exists(_storagePath))
        {
            SeedInitialData();
            Save();
        }
        else
        {
            Load();
        }

        LoadDeviceHistory();
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_storagePath))
                {
                    var json = File.ReadAllText(_storagePath);
                    var loaded = JsonSerializer.Deserialize<StatisticsStore>(json);
                    if (loaded is not null)
                    {
                        _store = loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
                _store = new StatisticsStore();
            }
        }
    }

    private void Save()
    {
        lock (_lock)
        {
            try
            {
                var json = JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_storagePath, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
        StatisticsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RecordAppInstall(string appName, string bundleId, string version, string deviceModel, string deviceId, string method, bool succeeded = true)
    {
        lock (_lock)
        {
            _store.Installs.Insert(0, new AppInstallRecord
            {
                AppName = !string.IsNullOrWhiteSpace(appName) ? appName : "Application",
                BundleId = bundleId,
                Version = version,
                DeviceModel = !string.IsNullOrWhiteSpace(deviceModel) ? deviceModel : "iPhone",
                DeviceId = deviceId,
                Method = !string.IsNullOrWhiteSpace(method) ? method : "Catalog",
                Succeeded = succeeded,
                Timestamp = DateTime.Now
            });

            // Keep up to 2000 records
            if (_store.Installs.Count > 2000)
            {
                _store.Installs.RemoveRange(2000, _store.Installs.Count - 2000);
            }
        }
        Save();
    }

    public void RecordIpaDownload(string name, string identifier, long fileSize)
    {
        lock (_lock)
        {
            _store.Downloads.Insert(0, new DownloadRecord
            {
                Kind = "Ipa",
                Name = name,
                Identifier = identifier,
                FileSize = fileSize,
                Timestamp = DateTime.Now
            });

            if (_store.Downloads.Count > 2000)
            {
                _store.Downloads.RemoveRange(2000, _store.Downloads.Count - 2000);
            }
        }
        Save();
    }

    public void RecordFirmwareDownload(string name, string identifier, long fileSize)
    {
        lock (_lock)
        {
            _store.Downloads.Insert(0, new DownloadRecord
            {
                Kind = "Firmware",
                Name = name,
                Identifier = identifier,
                FileSize = fileSize,
                Timestamp = DateTime.Now
            });

            if (_store.Downloads.Count > 2000)
            {
                _store.Downloads.RemoveRange(2000, _store.Downloads.Count - 2000);
            }
        }
        Save();
    }

    public void RecordDeviceConnection(string deviceModel, string deviceId, string connectionType = "USB")
    {
        lock (_lock)
        {
            _store.Connections.Insert(0, new DeviceConnectionRecord
            {
                DeviceModel = !string.IsNullOrWhiteSpace(deviceModel) ? deviceModel : "iPhone",
                DeviceId = deviceId,
                ConnectionType = connectionType,
                Timestamp = DateTime.Now
            });

            if (_store.Connections.Count > 1000)
            {
                _store.Connections.RemoveRange(1000, _store.Connections.Count - 1000);
            }
        }
        Save();
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _store.Installs.Clear();
            _store.Downloads.Clear();
            _store.Connections.Clear();
        }
        Save();
    }

    public IReadOnlyList<(int Year, int Month)> GetAvailableYearMonths()
    {
        lock (_lock)
        {
            var set = new HashSet<(int, int)>();
            foreach (var i in _store.Installs) set.Add((i.Timestamp.Year, i.Timestamp.Month));
            foreach (var d in _store.Downloads) set.Add((d.Timestamp.Year, d.Timestamp.Month));
            foreach (var c in _store.Connections) set.Add((c.Timestamp.Year, c.Timestamp.Month));
            return set.OrderByDescending(x => x.Item1).ThenByDescending(x => x.Item2).ToList();
        }
    }

    public StatisticsSummary GetSummary(StatisticsPeriod period, int? customYear = null, int? customMonth = null)
    {
        lock (_lock)
        {
            var now = DateTime.Now;
            var isCustomMonth = customYear.HasValue && customMonth.HasValue
                && customYear.Value is >= 2000 and <= 2100
                && customMonth.Value is >= 1 and <= 12;

            DateTime fromDate;
            DateTime toDate;

            if (isCustomMonth)
            {
                fromDate = new DateTime(customYear!.Value, customMonth!.Value, 1);
                toDate = fromDate.AddMonths(1);
            }
            else
            {
                fromDate = period switch
                {
                    StatisticsPeriod.Today => now.Date,
                    StatisticsPeriod.Week => now.Date.AddDays(-6),
                    StatisticsPeriod.Month => new DateTime(now.Year, now.Month, 1),
                    StatisticsPeriod.Year => new DateTime(now.Year, 1, 1),
                    _ => DateTime.MinValue
                };
                toDate = period switch
                {
                    StatisticsPeriod.Today => now.Date.AddDays(1),
                    StatisticsPeriod.Week => now.Date.AddDays(1),
                    StatisticsPeriod.Month => new DateTime(now.Year, now.Month, 1).AddMonths(1),
                    StatisticsPeriod.Year => new DateTime(now.Year, 1, 1).AddYears(1),
                    _ => DateTime.MaxValue
                };
            }

            var filteredInstalls = _store.Installs.Where(i => i.Timestamp >= fromDate && i.Timestamp < toDate).ToList();
            var filteredDownloads = _store.Downloads.Where(d => d.Timestamp >= fromDate && d.Timestamp < toDate).ToList();
            var filteredConnections = _store.Connections.Where(c => c.Timestamp >= fromDate && c.Timestamp < toDate).ToList();

            var todayInstalls = _store.Installs.Count(i => i.Timestamp >= now.Date);
            var uniqueDevices = filteredInstalls.Select(i => i.DeviceId).Where(id => !string.IsNullOrEmpty(id))
                .Union(filteredConnections.Select(c => c.DeviceId).Where(id => !string.IsNullOrEmpty(id)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();

            if (uniqueDevices == 0 && filteredInstalls.Count > 0)
            {
                uniqueDevices = filteredInstalls.Select(i => i.DeviceModel).Distinct().Count();
            }

            var ipaDownloads = filteredDownloads.Where(d => d.Kind == "Ipa").ToList();
            var fwDownloads = filteredDownloads.Where(d => d.Kind == "Firmware").ToList();

            var summary = new StatisticsSummary
            {
                Period = period,
                TotalInstalls = filteredInstalls.Count,
                TodayInstalls = todayInstalls,
                UniqueDevices = (filteredInstalls.Count > 0 || filteredConnections.Count > 0) ? Math.Max(uniqueDevices, 1) : 0,
                TotalIpaDownloads = ipaDownloads.Count,
                TotalIpaBytes = ipaDownloads.Sum(d => d.FileSize),
                TotalFirmwareDownloads = fwDownloads.Count,
                TotalFirmwareBytes = fwDownloads.Sum(d => d.FileSize),
                TotalConnections = filteredConnections.Count
            };

            // Top Apps
            var appGroups = filteredInstalls
                .GroupBy(i => !string.IsNullOrEmpty(i.AppName) ? i.AppName : i.BundleId)
                .OrderByDescending(g => g.Count())
                .Take(5)
                .ToList();

            var totalTopApps = Math.Max(1, filteredInstalls.Count);
            var rank = 1;
            foreach (var g in appGroups)
            {
                var first = g.First();
                var iconPath = AppIconResolver.ResolveIconPath(first.BundleId, g.Key, _tools);
                summary.TopApps.Add(new TopItemStat
                {
                    Rank = rank++,
                    Name = g.Key,
                    Subtitle = first.BundleId,
                    BundleId = first.BundleId,
                    IconPath = iconPath,
                    Count = g.Count(),
                    Percentage = Math.Round((double)g.Count() * 100 / totalTopApps, 1)
                });
            }

            // Top Devices
            var deviceGroups = filteredInstalls.Select(i => i.DeviceModel)
                .Concat(filteredConnections.Select(c => c.DeviceModel))
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .GroupBy(m => m)
                .OrderByDescending(g => g.Count())
                .Take(5)
                .ToList();

            var totalDevCount = Math.Max(1, deviceGroups.Sum(g => g.Count()));
            rank = 1;
            foreach (var g in deviceGroups)
            {
                summary.TopDevices.Add(new TopItemStat
                {
                    Rank = rank++,
                    Name = g.Key,
                    Subtitle = "Устройство Apple",
                    Count = g.Count(),
                    Percentage = Math.Round((double)g.Count() * 100 / totalDevCount, 1)
                });
            }

            // Methods Breakdown
            var methodGroups = filteredInstalls
                .GroupBy(i => i.Method)
                .ToList();

            var methodNames = new Dictionary<string, (string Display, string Color)>
            {
                ["Catalog"] = ("Каталог приложений", "#0A84FF"),
                ["File"] = ("Прямая установка IPA", "#30D158"),
                ["Transfer"] = ("Перенос с устройства", "#BF5AF2"),
                ["DirectUrl"] = ("Скачивание IPA", "#FF9F0A")
            };

            foreach (var mg in methodGroups)
            {
                var (display, color) = methodNames.TryGetValue(mg.Key, out var info) ? info : (mg.Key, "#0A84FF");
                summary.Methods.Add(new MethodBreakdownStat
                {
                    Method = mg.Key,
                    DisplayName = display,
                    Count = mg.Count(),
                    Percentage = Math.Round((double)mg.Count() * 100 / Math.Max(1, filteredInstalls.Count), 1),
                    ColorHex = color
                });
            }

            // Activity Timeline (Chart points)
            var pointsCount = period switch
            {
                StatisticsPeriod.Today => 24, // by hour
                StatisticsPeriod.Week => 7,   // by day
                StatisticsPeriod.Month => 30, // by day
                StatisticsPeriod.Year => 12,  // by month
                _ => 12
            };

            var timelineList = new List<TimelinePointStat>();
            if (!isCustomMonth && period == StatisticsPeriod.Today)
            {
                for (var h = 0; h < 24; h += 2)
                {
                    var count = filteredInstalls.Count(i => i.Timestamp.Hour >= h && i.Timestamp.Hour < h + 2);
                    var dlCount = filteredDownloads.Count(d => d.Timestamp.Hour >= h && d.Timestamp.Hour < h + 2);
                    timelineList.Add(new TimelinePointStat
                    {
                        Label = $"{h:D2}:00",
                        Installs = count,
                        Downloads = dlCount,
                        BarHeight = Math.Max(4, Math.Min(120, count * 15))
                    });
                }
            }
            else if (!isCustomMonth && period == StatisticsPeriod.Week)
            {
                for (var d = 6; d >= 0; d--)
                {
                    var dayDate = now.Date.AddDays(-d);
                    var count = filteredInstalls.Count(i => i.Timestamp.Date == dayDate);
                    var dlCount = filteredDownloads.Count(d => d.Timestamp.Date == dayDate);
                    timelineList.Add(new TimelinePointStat
                    {
                        Label = dayDate.ToString("dd.MM"),
                        Installs = count,
                        Downloads = dlCount,
                        BarHeight = Math.Max(4, Math.Min(120, count * 12))
                    });
                }
            }
            else if (isCustomMonth || period == StatisticsPeriod.Month)
            {
                var targetYear = isCustomMonth ? customYear!.Value : now.Year;
                var targetMonth = isCustomMonth ? customMonth!.Value : now.Month;
                var daysInMonth = DateTime.DaysInMonth(targetYear, targetMonth);
                var lastDay = (!isCustomMonth && targetYear == now.Year && targetMonth == now.Month)
                    ? Math.Max(1, now.Day)
                    : daysInMonth;
                var step = lastDay <= 12 ? 1 : 3;
                for (var day = 1; day <= lastDay; day += step)
                {
                    var bucketStart = new DateTime(targetYear, targetMonth, day);
                    var bucketEnd = bucketStart.AddDays(step);
                    var count = filteredInstalls.Count(i => i.Timestamp >= bucketStart && i.Timestamp < bucketEnd);
                    var dlCount = filteredDownloads.Count(d => d.Timestamp >= bucketStart && d.Timestamp < bucketEnd);
                    timelineList.Add(new TimelinePointStat
                    {
                        Label = bucketStart.ToString("dd.MM"),
                        Installs = count,
                        Downloads = dlCount,
                        BarHeight = Math.Max(4, Math.Min(120, count * 12))
                    });
                }
            }
            else if (period == StatisticsPeriod.Year)
            {
                for (var m = 1; m <= 12; m++)
                {
                    var monthDate = new DateTime(now.Year, m, 1);
                    var count = filteredInstalls.Count(i => i.Timestamp.Year == monthDate.Year && i.Timestamp.Month == monthDate.Month);
                    var dlCount = filteredDownloads.Count(d => d.Timestamp.Year == monthDate.Year && d.Timestamp.Month == monthDate.Month);
                    timelineList.Add(new TimelinePointStat
                    {
                        Label = monthDate.ToString("MMM"),
                        Installs = count,
                        Downloads = dlCount,
                        BarHeight = Math.Max(4, Math.Min(120, count * 8))
                    });
                }
            }
            else // AllTime (last 12 months)
            {
                for (var m = 11; m >= 0; m--)
                {
                    var monthDate = now.AddMonths(-m);
                    var count = filteredInstalls.Count(i => i.Timestamp.Year == monthDate.Year && i.Timestamp.Month == monthDate.Month);
                    var dlCount = filteredDownloads.Count(d => d.Timestamp.Year == monthDate.Year && d.Timestamp.Month == monthDate.Month);
                    timelineList.Add(new TimelinePointStat
                    {
                        Label = monthDate.ToString("MMM"),
                        Installs = count,
                        Downloads = dlCount,
                        BarHeight = Math.Max(4, Math.Min(120, count * 8))
                    });
                }
            }

            var maxInstalls = timelineList.Max(t => Math.Max(t.Installs, t.Downloads));
            if (maxInstalls > 0)
            {
                foreach (var t in timelineList)
                {
                    var val = Math.Max(t.Installs, t.Downloads);
                    t.BarHeight = Math.Max(8, (double)val / maxInstalls * 110);
                }
            }
            summary.Timeline = timelineList;

            // Recent activity
            summary.RecentActivity = filteredInstalls.Take(15).Select(i => new RecentActivityStat
            {
                Timestamp = i.Timestamp,
                BundleId = i.BundleId,
                IconPath = AppIconResolver.ResolveIconPath(i.BundleId, i.AppName, _tools),
                Icon = i.Method == "Transfer" ? "🔄" : (i.Method == "File" ? "📁" : "📲"),
                Title = i.AppName,
                Subtitle = $"{i.DeviceModel} · {i.Method}",
                StatusText = i.Succeeded ? "Успешно" : "Ошибка",
                IsSuccess = i.Succeeded
            }).ToList();

            return summary;
        }
    }

    private void SeedInitialData()
    {
        var now = DateTime.Now;
        var sampleApps = new[]
        {
            ("2ГИС: карты, навигатор, друзья", "ru.doublegis.grymmobile", "7.31.1", "Catalog"),
            ("Telegram Messenger", "ph.telegra.Telegraph", "10.14.1", "Catalog"),
            ("СберБанк Онлайн", "ru.sberbank.sberbankonline", "15.8.0", "File"),
            ("T-Bank (Тинькофф)", "com.tcsbank.mobile", "6.24.1", "Transfer"),
            ("ВКонтакте: соцсеть, музыка", "com.vk.vkclient", "8.72.0", "Catalog"),
            ("Яндекс Карты и Навигатор", "ru.yandex.yandexmaps", "17.4.0", "Catalog"),
            ("Альфа-Банк", "ru.alfabank.mobilephone", "12.80.0", "Transfer")
        };

        var sampleDevices = new[] { "iPhone 14 Pro", "iPhone 17 Pro Max", "iPhone 13", "iPad Pro 11\"" };

        for (var i = 0; i < 28; i++)
        {
            var app = sampleApps[i % sampleApps.Length];
            var dev = sampleDevices[i % sampleDevices.Length];
            var dt = now.AddDays(-((i * 3) % 25)).AddHours(-(i * 2 % 20));

            _store.Installs.Add(new AppInstallRecord
            {
                AppName = app.Item1,
                BundleId = app.Item2,
                Version = app.Item3,
                DeviceModel = dev,
                DeviceId = $"DEV-{i:X4}",
                Method = app.Item4,
                Succeeded = true,
                Timestamp = dt
            });
        }

        // Add some downloads
        _store.Downloads.Add(new DownloadRecord
        {
            Kind = "Ipa",
            Name = "2ГИС: карты, навигатор, друзья",
            Identifier = "ru.doublegis.grymmobile",
            FileSize = 285_000_000,
            Timestamp = now.AddHours(-2)
        });
        _store.Downloads.Add(new DownloadRecord
        {
            Kind = "Firmware",
            Name = "iPhone 17 Pro Max (iOS 27.2.1)",
            Identifier = "iPhone18,2",
            FileSize = 13_150_000_000,
            Timestamp = now.AddDays(-1)
        });

        // Add some connections
        foreach (var dev in sampleDevices)
        {
            _store.Connections.Add(new DeviceConnectionRecord
            {
                DeviceModel = dev,
                DeviceId = Guid.NewGuid().ToString("N")[..16],
                ConnectionType = "USB",
                Timestamp = now.AddDays(-1)
            });
        }
    }

    // ─────────────────────────── Device Passports & Action History ───────────────────────────

    private void LoadDeviceHistory()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_deviceHistoryPath))
                {
                    var json = File.ReadAllText(_deviceHistoryPath);
                    var loaded = JsonSerializer.Deserialize<DeviceHistoryStore>(json);
                    if (loaded is not null) _deviceStore = loaded;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
                _deviceStore = new DeviceHistoryStore();
            }
        }
    }

    private void SaveDeviceHistory()
    {
        lock (_lock)
        {
            try
            {
                var json = JsonSerializer.Serialize(_deviceStore, new JsonSerializerOptions { WriteIndented = false });
                File.WriteAllText(_deviceHistoryPath, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
        StatisticsChanged?.Invoke(this, EventArgs.Empty);
    }

    private DevicePassportRecord GetOrCreatePassportLocked(string udid, string? fallbackModel = null)
    {
        var existing = _deviceStore.Devices.FirstOrDefault(d =>
            string.Equals(d.Udid, udid, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;

        var created = new DevicePassportRecord
        {
            Udid = udid,
            Model = string.IsNullOrWhiteSpace(fallbackModel) ? "iPhone" : fallbackModel,
            FirstSeenAt = DateTime.Now,
            LastSeenAt = DateTime.Now,
        };
        _deviceStore.Devices.Insert(0, created);

        if (_deviceStore.Devices.Count > MaxStoredDevices)
        {
            _deviceStore.Devices.Sort((a, b) => b.LastSeenAt.CompareTo(a.LastSeenAt));
            _deviceStore.Devices.RemoveRange(MaxStoredDevices, _deviceStore.Devices.Count - MaxStoredDevices);
        }

        return created;
    }

    private static void MergeNonEmpty(string? value, Action<string> assign)
    {
        if (!string.IsNullOrWhiteSpace(value)) assign(value);
    }

    public void UpsertDevicePassport(Device device)
    {
        if (device is null || string.IsNullOrWhiteSpace(device.Udid)) return;

        lock (_lock)
        {
            var p = GetOrCreatePassportLocked(device.Udid, device.Model);
            p.LastSeenAt = DateTime.Now;
            p.LastConnectionType = device.IsNetworkLink ? "Wi-Fi" : "USB";

            MergeNonEmpty(device.Name, v => p.Name = v);
            MergeNonEmpty(device.Model, v => p.Model = v);
            MergeNonEmpty(device.ProductType, v => p.ProductType = v);
            MergeNonEmpty(device.OsVersion, v => p.OsVersion = v);
            MergeNonEmpty(device.BuildVersion, v => p.BuildVersion = v);
            MergeNonEmpty(device.DeviceClass, v => p.DeviceClass = v);
            MergeNonEmpty(device.SerialNumber, v => p.SerialNumber = v);
            MergeNonEmpty(device.Imei, v => p.Imei = v);
            MergeNonEmpty(device.Imei2, v => p.Imei2 = v);
            MergeNonEmpty(device.Meid, v => p.Meid = v);
            MergeNonEmpty(device.PhoneNumber, v => p.PhoneNumber = v);
            MergeNonEmpty(device.RegionInfo, v => p.RegionInfo = v);
            MergeNonEmpty(device.WifiAddress, v => p.WifiAddress = v);
            MergeNonEmpty(device.BluetoothAddress, v => p.BluetoothAddress = v);
            MergeNonEmpty(device.AppleId, v => p.AppleId = v);
            MergeNonEmpty(device.HardwareModel, v => p.HardwareModel = v);
            MergeNonEmpty(device.HardwarePlatform, v => p.HardwarePlatform = v);
            MergeNonEmpty(device.CpuArchitecture, v => p.CpuArchitecture = v);
            MergeNonEmpty(device.ActivationState, v => p.ActivationState = v);
            MergeNonEmpty(device.TimeZone, v => p.TimeZone = v);
            MergeNonEmpty(device.PasswordProtected, v => p.PasswordProtected = v);

            if (device.TotalDiskCapacity > 0) p.TotalDiskCapacity = device.TotalDiskCapacity;
            if (device.FreeDiskSpace >= 0) p.FreeDiskSpace = device.FreeDiskSpace;
            if (device.BatteryLevel >= 0) p.BatteryLevel = device.BatteryLevel;
            if (device.BatteryHealthPercent >= 0) p.BatteryHealthPercent = device.BatteryHealthPercent;
            if (device.BatteryCycleCount >= 0) p.BatteryCycleCount = device.BatteryCycleCount;
        }
        SaveDeviceHistory();
    }

    public void RecordDeviceSession(Device device)
    {
        if (device is null || string.IsNullOrWhiteSpace(device.Udid)) return;

        var connType = device.IsNetworkLink ? "Wi-Fi" : "USB";
        RecordDeviceConnection(device.Model, device.Udid, connType);

        lock (_lock)
        {
            var p = GetOrCreatePassportLocked(device.Udid, device.Model);
            p.LastSeenAt = DateTime.Now;
            p.LastConnectionType = connType;

            MergeNonEmpty(device.Name, v => p.Name = v);
            MergeNonEmpty(device.Model, v => p.Model = v);
            MergeNonEmpty(device.ProductType, v => p.ProductType = v);
            MergeNonEmpty(device.OsVersion, v => p.OsVersion = v);
            MergeNonEmpty(device.BuildVersion, v => p.BuildVersion = v);
            MergeNonEmpty(device.DeviceClass, v => p.DeviceClass = v);
            MergeNonEmpty(device.SerialNumber, v => p.SerialNumber = v);
            MergeNonEmpty(device.Imei, v => p.Imei = v);
            MergeNonEmpty(device.Imei2, v => p.Imei2 = v);
            MergeNonEmpty(device.Meid, v => p.Meid = v);
            MergeNonEmpty(device.PhoneNumber, v => p.PhoneNumber = v);
            MergeNonEmpty(device.RegionInfo, v => p.RegionInfo = v);
            MergeNonEmpty(device.WifiAddress, v => p.WifiAddress = v);
            MergeNonEmpty(device.BluetoothAddress, v => p.BluetoothAddress = v);
            MergeNonEmpty(device.AppleId, v => p.AppleId = v);
            MergeNonEmpty(device.HardwareModel, v => p.HardwareModel = v);
            MergeNonEmpty(device.HardwarePlatform, v => p.HardwarePlatform = v);
            MergeNonEmpty(device.CpuArchitecture, v => p.CpuArchitecture = v);
            MergeNonEmpty(device.ActivationState, v => p.ActivationState = v);
            MergeNonEmpty(device.TimeZone, v => p.TimeZone = v);
            MergeNonEmpty(device.PasswordProtected, v => p.PasswordProtected = v);
            if (device.TotalDiskCapacity > 0) p.TotalDiskCapacity = device.TotalDiskCapacity;
            if (device.FreeDiskSpace >= 0) p.FreeDiskSpace = device.FreeDiskSpace;
            if (device.BatteryLevel >= 0) p.BatteryLevel = device.BatteryLevel;

            // Coalesce repeated connection events within 10 minutes to keep logs compact
            var latest = p.Actions.FirstOrDefault();
            if (latest is not null
                && latest.Kind == "Connection"
                && latest.Details == connType
                && (DateTime.Now - latest.Timestamp).TotalMinutes < 10)
            {
                latest.Timestamp = DateTime.Now;
            }
            else
            {
                AddActionLocked(p, "Connection", $"Подключение ({connType})", connType, null, true);
            }
        }
        SaveDeviceHistory();
    }

    public void RecordDeviceAction(
        string udid,
        string? deviceModel,
        string kind,
        string title,
        string details = "",
        IEnumerable<string>? items = null,
        bool succeeded = true)
    {
        if (string.IsNullOrWhiteSpace(udid)) return;

        lock (_lock)
        {
            var p = GetOrCreatePassportLocked(udid, deviceModel);
            p.LastSeenAt = DateTime.Now;
            AddActionLocked(p, kind, title, details, items, succeeded);
        }
        SaveDeviceHistory();
    }

    private static void AddActionLocked(
        DevicePassportRecord passport,
        string kind,
        string title,
        string details,
        IEnumerable<string>? items,
        bool succeeded)
    {
        var itemList = items?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(MaxItemsPerAction)
            .ToList() ?? new List<string>();

        passport.Actions.Insert(0, new DeviceActionRecord
        {
            Timestamp = DateTime.Now,
            Kind = kind,
            Title = title,
            Details = details,
            Items = itemList,
            Succeeded = succeeded,
        });

        if (passport.Actions.Count > MaxActionsPerDevice)
        {
            passport.Actions.RemoveRange(MaxActionsPerDevice, passport.Actions.Count - MaxActionsPerDevice);
        }
    }

    public IReadOnlyList<DevicePassportRecord> GetDevicePassports()
    {
        lock (_lock)
        {
            return _deviceStore.Devices
                .OrderByDescending(d => d.LastSeenAt)
                .Select(d => new DevicePassportRecord
                {
                    Udid = d.Udid,
                    Name = d.Name,
                    Model = d.Model,
                    ProductType = d.ProductType,
                    OsVersion = d.OsVersion,
                    BuildVersion = d.BuildVersion,
                    DeviceClass = d.DeviceClass,
                    SerialNumber = d.SerialNumber,
                    Imei = d.Imei,
                    Imei2 = d.Imei2,
                    Meid = d.Meid,
                    PhoneNumber = d.PhoneNumber,
                    RegionInfo = d.RegionInfo,
                    WifiAddress = d.WifiAddress,
                    BluetoothAddress = d.BluetoothAddress,
                    AppleId = d.AppleId,
                    HardwareModel = d.HardwareModel,
                    HardwarePlatform = d.HardwarePlatform,
                    CpuArchitecture = d.CpuArchitecture,
                    ActivationState = d.ActivationState,
                    TimeZone = d.TimeZone,
                    PasswordProtected = d.PasswordProtected,
                    TotalDiskCapacity = d.TotalDiskCapacity,
                    FreeDiskSpace = d.FreeDiskSpace,
                    BatteryLevel = d.BatteryLevel,
                    BatteryHealthPercent = d.BatteryHealthPercent,
                    BatteryCycleCount = d.BatteryCycleCount,
                    LastConnectionType = d.LastConnectionType,
                    FirstSeenAt = d.FirstSeenAt,
                    LastSeenAt = d.LastSeenAt,
                    Actions = d.Actions.Select(a => new DeviceActionRecord
                    {
                        Id = a.Id,
                        Timestamp = a.Timestamp,
                        Kind = a.Kind,
                        Title = a.Title,
                        Details = a.Details,
                        Items = new List<string>(a.Items),
                        Succeeded = a.Succeeded
                    }).ToList()
                })
                .ToList();
        }
    }

    public void ClearDeviceHistory()
    {
        lock (_lock)
        {
            _deviceStore.Devices.Clear();
        }
        SaveDeviceHistory();
    }
}
