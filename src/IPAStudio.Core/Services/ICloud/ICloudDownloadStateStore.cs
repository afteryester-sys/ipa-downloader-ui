using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services.ICloud;

/// <summary>
/// Persisted snapshot of an in-progress or paused iCloud photo download queue,
/// enabling crash/exit recovery when the user re-enters the iCloud menu.
/// </summary>
public sealed class ICloudPendingDownloadState
{
    public string AccountName { get; set; } = "";
    public string Folder { get; set; } = "";
    public string? AlbumName { get; set; }
    public string? AlbumRecordName { get; set; }
    public string? AlbumSmartAlbum { get; set; }
    public string? AlbumIndex { get; set; }
    public bool AlbumIncludesDeleted { get; set; }
    public int TotalCount { get; set; }
    public int DoneCount { get; set; }
    public int FailedCount { get; set; }
    public int CurrentIndex { get; set; }
    public bool IsPaused { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<ICloudAsset> Queue { get; set; } = new();

    /// <summary>Number of assets remaining to process.</summary>
    public int RemainingCount => Math.Max(0, TotalCount - CurrentIndex);

    /// <summary>Reconstructs the album descriptor when the queue came from an album.</summary>
    public ICloudAlbum? ToAlbum()
    {
        if (AlbumName is null && AlbumRecordName is null && AlbumSmartAlbum is null && AlbumIndex is null)
            return null;

        return new ICloudAlbum
        {
            RecordName = AlbumRecordName,
            Name = AlbumName ?? "",
            SmartAlbum = AlbumSmartAlbum,
            Index = AlbumIndex,
            IncludesDeleted = AlbumIncludesDeleted,
            Count = TotalCount,
        };
    }
}

/// <summary>
/// Atomic JSON persistence for interrupted iCloud photo downloads.
/// Stored under <c>{DataFolder}/icloud_downloads/{hash}.json</c>.
/// </summary>
public sealed class ICloudDownloadStateStore
{
    private readonly string _directory;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };

    public ICloudDownloadStateStore(ToolLocator tools)
        : this(Path.Combine(tools.DataFolder, "icloud_downloads"))
    {
    }

    public ICloudDownloadStateStore(string directory)
    {
        _directory = directory;
    }

    public string GetFilePath(string accountName)
        => Path.Combine(_directory, ComputeSafeFileName(accountName));

    public void Save(ICloudPendingDownloadState state)
    {
        if (string.IsNullOrWhiteSpace(state.AccountName)) return;
        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SaveToFile(GetFilePath(state.AccountName), state);
    }

    public ICloudPendingDownloadState? Load(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName)) return null;
        return LoadFromFile(GetFilePath(accountName));
    }

    public void Clear(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName)) return;
        DeleteFile(GetFilePath(accountName));
    }

    /// <summary>Computes a deterministic, path-safe JSON filename for an account identifier.</summary>
    public static string ComputeSafeFileName(string accountName)
    {
        var normalized = (accountName ?? "").Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hex = Convert.ToHexString(hash)[..24].ToLowerInvariant();
        return $"{hex}.json";
    }

    /// <summary>Atomically writes state to disk using a temp file and overwrite move.</summary>
    public static void SaveToFile(string filePath, ICloudPendingDownloadState state)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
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
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud: failed to save download state: {ex.Message}");
        }
    }

    /// <summary>Reads state from disk, returning null if absent, corrupt, or already complete.</summary>
    public static ICloudPendingDownloadState? LoadFromFile(string filePath)
    {
        if (!File.Exists(filePath)) return null;

        try
        {
            var bytes = File.ReadAllBytes(filePath);
            var state = JsonSerializer.Deserialize<ICloudPendingDownloadState>(bytes, JsonOptions);
            if (state is null) return null;
            if (state.Queue is null || state.Queue.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(state.Folder)) return null;
            if (state.CurrentIndex < 0) state.CurrentIndex = 0;
            if (state.TotalCount <= 0) state.TotalCount = state.Queue.Count;
            if (state.CurrentIndex >= state.Queue.Count) return null;
            return state;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud: download state unusable ({ex.Message}); ignoring");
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
            AppLog.Warn($"iCloud: could not delete download state: {ex.Message}");
        }
    }
}
