using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>
/// Persisted snapshot of an in-progress, paused, or interrupted on-device photo export queue,
/// keyed by device UDID so users can resume from the exact file and byte offset after pause,
/// disconnect, or app restart.
/// </summary>
public sealed class DevicePhotoPendingDownloadState
{
    public string Udid { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string DestinationFolder { get; set; } = "";
    public string? AlbumName { get; set; }
    public HeicExportConversionMode ConversionMode { get; set; } = HeicExportConversionMode.Disabled;
    public bool DeleteOriginalHeic { get; set; } = true;
    public int JpegQuality { get; set; } = 92;
    public int TotalCount { get; set; }
    public int DoneCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public int CurrentIndex { get; set; }
    public long CurrentFileOffset { get; set; }
    public long CurrentFileTotalBytes { get; set; }
    public string? CurrentFileTempPath { get; set; }
    public string? CurrentFileDestPath { get; set; }
    public bool IsPaused { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<PhotoItem> Queue { get; set; } = new();
    public List<string> ExportedHeicPaths { get; set; } = new();

    /// <summary>Number of items remaining to process (including the partially downloaded current file).</summary>
    public int RemainingCount => Math.Max(0, TotalCount - CurrentIndex);
}

/// <summary>
/// Atomic JSON persistence for interrupted on-device photo exports.
/// Stored under <c>{DataFolder}/device_photo_downloads/{hash}.json</c>.
/// </summary>
public sealed class DevicePhotoDownloadStateStore
{
    private readonly string _directory;

    private static readonly object SaveGate = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };

    public DevicePhotoDownloadStateStore(ToolLocator tools)
        : this(Path.Combine(tools.DataFolder, "device_photo_downloads"))
    {
    }

    public DevicePhotoDownloadStateStore(string directory)
    {
        _directory = directory;
    }

    public string GetFilePath(string udid)
        => Path.Combine(_directory, ComputeSafeFileName(udid));

    public void Save(DevicePhotoPendingDownloadState state)
    {
        if (string.IsNullOrWhiteSpace(state.Udid)) return;
        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SaveToFile(GetFilePath(state.Udid), state);
    }

    public DevicePhotoPendingDownloadState? Load(string udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return null;
        return LoadFromFile(GetFilePath(udid));
    }

    public void Clear(string udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return;
        DeleteFile(GetFilePath(udid));
    }

    /// <summary>Computes a deterministic, path-safe JSON filename for a device UDID.</summary>
    public static string ComputeSafeFileName(string udid)
    {
        var normalized = (udid ?? "").Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hex = Convert.ToHexString(hash)[..24].ToLowerInvariant();
        return $"{hex}.json";
    }

    /// <summary>Atomically writes state to disk using a temp file and overwrite move.</summary>
    public static void SaveToFile(string filePath, DevicePhotoPendingDownloadState state)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
            lock (SaveGate)
            {
                var temp = $"{filePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(temp, json);
                    File.Move(temp, filePath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"photos: failed to save download state: {ex.Message}");
        }
    }

    /// <summary>Reads state from disk, returning null if absent, corrupt, or already complete.</summary>
    public static DevicePhotoPendingDownloadState? LoadFromFile(string filePath)
    {
        if (!File.Exists(filePath)) return null;

        try
        {
            var bytes = File.ReadAllBytes(filePath);
            var state = JsonSerializer.Deserialize<DevicePhotoPendingDownloadState>(bytes, JsonOptions);
            if (state is null) return null;
            if (string.IsNullOrWhiteSpace(state.Udid)) return null;
            if (state.Queue is null || state.Queue.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(state.DestinationFolder)) return null;
            if (state.CurrentIndex < 0) state.CurrentIndex = 0;
            if (state.CurrentFileOffset < 0) state.CurrentFileOffset = 0;
            if (state.TotalCount <= 0) state.TotalCount = state.Queue.Count;
            if (state.CurrentIndex >= state.Queue.Count) return null;
            return state;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"photos: download state unusable ({ex.Message}); ignoring");
            return null;
        }
    }

    /// <summary>Deletes a state file if it exists.</summary>
    public static void DeleteFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath)) File.Delete(filePath);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"photos: could not delete download state: {ex.Message}");
        }
    }
}
