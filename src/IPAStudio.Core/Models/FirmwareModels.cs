using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace IPAStudio.Core.Models;

public class FirmwareDevice : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("identifier")] public string Identifier { get; set; } = "";
    [JsonPropertyName("boardconfig")] public string? BoardConfig { get; set; }
    [JsonIgnore] public string DisplayName => $"{Name} ({Identifier})";

    private bool _hasActiveDownload;
    private double _downloadProgress;
    private string _downloadSpeedText = "";
    private string _downloadStatusText = "";
    private string _lastCheckText = "";
    private string _lastDownloadText = "";
    private bool _hasDownloadedFirmware;

    [JsonIgnore]
    public bool HasActiveDownload
    {
        get => _hasActiveDownload;
        set { if (_hasActiveDownload != value) { _hasActiveDownload = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public double DownloadProgress
    {
        get => _downloadProgress;
        set { if (Math.Abs(_downloadProgress - value) > 0.01) { _downloadProgress = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        set { if (_downloadSpeedText != value) { _downloadSpeedText = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public string DownloadStatusText
    {
        get => _downloadStatusText;
        set { if (_downloadStatusText != value) { _downloadStatusText = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public string LastCheckText
    {
        get => _lastCheckText;
        set { if (_lastCheckText != value) { _lastCheckText = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public string LastDownloadText
    {
        get => _lastDownloadText;
        set { if (_lastDownloadText != value) { _lastDownloadText = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public bool HasDownloadedFirmware
    {
        get => _hasDownloadedFirmware;
        set { if (_hasDownloadedFirmware != value) { _hasDownloadedFirmware = value; OnPropertyChanged(); } }
    }
}

public sealed class FirmwareDeviceDetails : FirmwareDevice
{
    [JsonPropertyName("firmwares")] public List<FirmwareRelease> Firmwares { get; set; } = new();
}

public sealed class FirmwareRelease
{
    [JsonPropertyName("identifier")] public string Identifier { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("buildid")] public string BuildId { get; set; } = "";
    [JsonPropertyName("sha1sum")] public string? Sha1 { get; set; }
    [JsonPropertyName("md5sum")] public string? Md5 { get; set; }
    [JsonPropertyName("filesize")] public long FileSize { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("releasedate")] public DateTimeOffset? ReleaseDate { get; set; }
    [JsonPropertyName("uploaddate")] public DateTimeOffset? UploadDate { get; set; }
    [JsonPropertyName("signed")] public bool Signed { get; set; }
    [JsonIgnore] public string SizeText => FileSize <= 0 ? "—" : $"{FileSize / 1024d / 1024d / 1024d:F2} GB";
    [JsonIgnore] public string StatusText => Signed ? "Signed" : "Unsigned";
    [JsonIgnore] public string ReleaseDateText => ReleaseDate?.LocalDateTime.ToString("dd.MM.yyyy") ?? UploadDate?.LocalDateTime.ToString("dd.MM.yyyy") ?? "—";
}

public sealed class FirmwareSubscription
{
    public string Identifier { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string? LastBuildId { get; set; }
    public string? LastFilePath { get; set; }
    /// <summary>When the auto-updater last asked Apple about this model.</summary>
    public DateTimeOffset? LastCheckUtc { get; set; }
    /// <summary>When a firmware for this model was last downloaded to the end.</summary>
    public DateTimeOffset? LastDownloadUtc { get; set; }
}

/// <summary>An interrupted download found on disk, described purely by its manifest.</summary>
public sealed record FirmwarePendingDownload(
    string ManifestPath,
    string DestinationPath,
    string FileName,
    string Url,
    string? Sha1,
    long Total,
    long Downloaded)
{
    public double Percent => Total <= 0 ? 0 : Math.Clamp(Downloaded * 100d / Total, 0, 100);
}

public sealed class FirmwareDownloadManifest
{
    public string Url { get; set; } = "";
    public string DestinationPath { get; set; } = "";
    public long ExpectedLength { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public string? Sha1 { get; set; }
    public List<FirmwareSegment> Segments { get; set; } = new();
}

public sealed class FirmwareSegment
{
    public long Start { get; set; }
    public long End { get; set; }
    public long Downloaded { get; set; }
    public string PartPath { get; set; } = "";
}

public sealed record FirmwareDownloadProgress(long Downloaded, long Total, double BytesPerSecond, string? Phase = null, double? PhasePercent = null)
{
    public double Percent => Total > 0 ? Downloaded * 100d / Total : 0;
}

public sealed class PersistedFirmwareJob
{
    public string DeviceName { get; set; } = "";
    public string DeviceIdentifier { get; set; } = "";
    public string FirmwareVersion { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public string DestinationPath { get; set; } = "";
    public bool IsSingleDownload { get; set; }
    public long Downloaded { get; set; }
    public long Total { get; set; }
    public int State { get; set; }
    /// <summary>True when the user explicitly paused this job so auto-resume and schedules leave it paused.</summary>
    public bool IsUserPaused { get; set; }
}

public enum DiskSpaceLevel
{
    Ok = 0,
    Warning = 1,
    Critical = 2,
}

public sealed record DiskSpaceMetrics(
    string DriveName,
    long TotalBytes,
    long AvailableBytes,
    long FirmwaresFolderBytes,
    long RemainingDownloadBytes,
    long ProjectedFreeBytes,
    double UsedPercent,
    DiskSpaceLevel Level)
{
    public bool IsAvailable => TotalBytes > 0 && AvailableBytes >= 0;
}

public sealed class InsufficientDiskSpaceException : IOException
{
    public string DriveName { get; }
    public long AvailableBytes { get; }
    public long RequiredBytes { get; }

    public InsufficientDiskSpaceException(string message, string driveName = "", long availableBytes = -1, long requiredBytes = 0, Exception? inner = null)
        : base(message, inner)
    {
        DriveName = driveName;
        AvailableBytes = availableBytes;
        RequiredBytes = requiredBytes;
    }
}

public sealed class FirmwareLogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Message { get; set; } = "";
    public string TimeText => Timestamp.ToString("HH:mm:ss");
    public string Icon { get; set; } = "ℹ️";
    public string Category { get; set; } = "All"; // "All", "Error", "Download"
    public bool IsError => Category == "Error" || Icon == "❌" || Icon == "⚠️" || Icon == "🛑";
}
