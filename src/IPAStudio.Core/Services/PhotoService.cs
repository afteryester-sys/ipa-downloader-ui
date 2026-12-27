using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;
using Microsoft.Data.Sqlite;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.DiagnosticsRelay;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.NotificationProxy;
using iMobileDevice.Plist;
using iMobileDevice.PropertyListService;

namespace IPAStudio.Core.Services;

/// <summary>
/// Provides access to the device Camera Roll (the DCIM folder) over the AFC
/// protocol using the managed libimobiledevice bindings. Supports listing,
/// exporting (device -> PC) and importing (PC -> device) of photos and videos.
///
/// Note: AFC only exposes the Camera Roll (DCIM). Synced albums and the Photos
/// library database are not reachable this way, so items are grouped by their
/// DCIM sub-folder (e.g. "100APPLE"), which is the closest album-like grouping
/// available without a full device backup.
/// </summary>
public sealed class PhotoService
{
    private readonly ToolLocator _tools;
    private readonly AirTrafficPhotoSyncService? _airTrafficSync;
    private readonly MediaConverterService _mediaConverter;

    public PhotoService(
        ToolLocator tools,
        AirTrafficPhotoSyncService? airTrafficSync = null,
        MediaConverterService? mediaConverter = null)
    {
        _tools = tools;
        _airTrafficSync = airTrafficSync;
        _mediaConverter = mediaConverter ?? new MediaConverterService();
    }

    private static readonly string[] VideoExtensions = { ".mov", ".mp4", ".m4v", ".avi" };

    /// <summary>
    /// Extensions we treat as Camera Roll media. Recognising media by extension lets the
    /// listing skip a per-file AFC stat: it decides what to show from the directory entry
    /// alone. It also filters out the non-media files iOS leaves in DCIM (.AAE edit
    /// sidecars, Thumbs.db, .MISC) which the old size-based pass happily listed as 0-byte
    /// entries.
    /// </summary>
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Stills
        ".heic", ".heif", ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp",
        ".tif", ".tiff", ".dng", ".cr2", ".nef", ".arw",
        // Video
        ".mov", ".mp4", ".m4v", ".avi",
    };

    /// <summary>
    /// Whether a local file is something the Camera Roll can hold. Exposed so a drop onto the
    /// photos page can sort media out of whatever else was dragged along with it, using the
    /// same list the listing recognises rather than a second copy that could drift from it.
    /// </summary>
    public static bool IsMediaFile(string path) =>
        MediaExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// How many files to stat before reporting progress. Batching keeps a 5 000 photo
    /// roll from marshalling 5 000 separate UI updates, which cost far more than the
    /// stats themselves.
    /// </summary>
    private const int MetadataBatchSize = 64;

    private const uint ChunkSize = 1024 * 256; // 256 KiB per AFC read/write.

    private static void EnsureNativeLoaded() => NativeDevice.EnsureLoaded();

    /// <summary>Opens an AFC session to the device; caller must dispose the result.</summary>
    private static AfcSession OpenSession(string udid)
    {
        EnsureNativeLoaded();

        var idevice = LibiMobileDevice.Instance.iDevice;
        var afc = LibiMobileDevice.Instance.Afc;

        NativeDevice.Open(udid, out var deviceHandle).ThrowOnError();
        try
        {
            afc.afc_client_start_service(deviceHandle, out var afcHandle, "IPAStudio").ThrowOnError();
            return new AfcSession(afc, deviceHandle, afcHandle);
        }
        catch
        {
            deviceHandle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Lists every photo and video in the Camera Roll.
    ///
    /// Deliberately does NOT read per-file size or date: that needs one AFC round-trip
    /// per file, and on a large roll those thousands of sequential round-trips were the
    /// entire reason the screen sat empty for many seconds. Here the cost is one
    /// directory read per album, so the grid can be populated almost immediately.
    /// Call <see cref="FillMetadataAsync"/> afterwards to fill in sizes and dates.
    ///
    /// Because no stat is performed, items are ordered by file name descending. iOS
    /// assigns DCIM names sequentially (IMG_0001, IMG_0002, …), so this closely matches
    /// newest-first and avoids the list visibly reshuffling once real dates arrive.
    /// </summary>
    public Task<IReadOnlyList<PhotoItem>> ListCameraRollAsync(string udid, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<PhotoItem>>(() =>
        {
            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            var items = new List<PhotoItem>();

            // DCIM holds one or more sub-folders (100APPLE, 101APPLE, ...).
            if (afc.afc_read_directory(client, "/DCIM", out var albums) != AfcError.Success || albums is null)
                return items;

            foreach (var album in albums)
            {
                ct.ThrowIfCancellationRequested();
                if (album is "." or "..") continue;

                var albumPath = $"/DCIM/{album}";
                if (afc.afc_read_directory(client, albumPath, out var files) != AfcError.Success || files is null)
                    continue;

                foreach (var name in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (name is "." or "..") continue;

                    // Extension check replaces the old stat-based directory test: a
                    // nested folder never carries a media extension, so it drops out
                    // here without costing a round-trip.
                    var ext = Path.GetExtension(name);
                    if (string.IsNullOrEmpty(ext) || !MediaExtensions.Contains(ext)) continue;

                    items.Add(new PhotoItem
                    {
                        RemotePath = $"{albumPath}/{name}",
                        FileName = name,
                        Album = album,
                        IsVideo = VideoExtensions.Contains(ext.ToLowerInvariant()),
                    });
                }
            }

            items.Sort(static (a, b) => string.Compare(b.FileName, a.FileName, StringComparison.OrdinalIgnoreCase));
            return items;
        }, ct);

    /// <summary>
    /// Fetches size and last-modified date for the given items and reports them in
    /// batches, so the caller can fill the UI in progressively while this runs.
    ///
    /// Each batch contains only newly-stated items. Values are handed back through the
    /// progress callback rather than written into the items here: <see cref="PhotoItem"/>
    /// is read by the UI thread, and <c>DateTimeOffset?</c> is too wide to assign
    /// atomically, so a background write could be observed half-updated. Letting the
    /// caller apply them on its own thread keeps that safe.
    /// </summary>
    public Task FillMetadataAsync(
        string udid,
        IReadOnlyList<PhotoItem> items,
        IProgress<IReadOnlyList<PhotoMetadata>> progress,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            if (items.Count == 0) return;

            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            var batch = new List<PhotoMetadata>(MetadataBatchSize);

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();

                var info = ReadFileInfo(afc, client, item.RemotePath);
                batch.Add(new PhotoMetadata(item, info.Size, info.Modified));

                if (batch.Count >= MetadataBatchSize)
                {
                    progress.Report(batch);
                    batch = new List<PhotoMetadata>(MetadataBatchSize);
                }
            }

            if (batch.Count > 0) progress.Report(batch);
        }, ct);

    /// <summary>
    /// Deletes the given items from the device, returning how many were actually removed.
    /// </summary>
    /// <remarks>
    /// The file is removed over AFC, which is all this app can reach. Photos keeps its own
    /// database, so a deleted shot can linger as an empty entry in the Camera Roll until iOS
    /// notices, and the removal does not pass through "Recently Deleted" - it is immediate
    /// and cannot be undone from the phone. Callers must confirm with the user first.
    /// </remarks>
    public Task<int> DeleteAsync(
        string udid,
        IReadOnlyList<PhotoItem> items,
        IProgress<PhotoTransferProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            var done = 0;
            var lastError = AfcError.Success;
            string? lastFailed = null;

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new PhotoTransferProgress(done, items.Count, item.FileName));

                var error = afc.afc_remove_path(client, item.RemotePath);
                if (error == AfcError.Success)
                {
                    done++;
                }
                else
                {
                    lastError = error;
                    lastFailed = item.FileName;
                }
            }

            progress?.Report(new PhotoTransferProgress(done, items.Count, ""));

            // Reported rather than swallowed: AFC refuses to touch DCIM while the device is
            // locked, and a silent no-op would look like the app ignored the request.
            if (done == 0 && lastError != AfcError.Success)
                throw new IOException($"AFC refused to delete '{lastFailed}' ({lastError}). Unlock the device and confirm \"Trust this computer\".");

            return done;
        }, ct);

    /// <summary>
    /// Computes the final destination file name for an exported item, accounting for
    /// on-the-fly HEIC-to-JPEG conversion during transfer.
    /// </summary>
    public static string ResolveTargetFileName(PhotoItem item, HeicExportConversionMode conversionMode)
    {
        if (MediaConverterService.IsHeic(item.FileName) && conversionMode == HeicExportConversionMode.DuringTransfer)
            return $"{Path.GetFileNameWithoutExtension(item.FileName)}.jpg";
        return item.FileName;
    }

    /// <summary>
    /// Applies a duplicate-file conflict decision to a desired destination path.
    /// Returns null when the file should be skipped.
    /// </summary>
    public static string? ResolveDestinationConflictPath(string desiredPath, PhotoConflictAction action) => action switch
    {
        PhotoConflictAction.Skip => null,
        PhotoConflictAction.Replace => desiredPath,
        _ => MakeUniquePath(desiredPath),
    };

    /// <summary>
    /// Determines whether an existing local <c>.part</c> file can be safely resumed mid-stream.
    /// Falls back to byte 0 if the part file is missing, empty, larger than the remote file,
    /// or inconsistent with the remote size.
    /// </summary>
    public static long ComputeSafeResumeOffset(string? tempPartPath, long remoteTotalBytes, long persistedOffset)
    {
        if (string.IsNullOrWhiteSpace(tempPartPath) || !File.Exists(tempPartPath))
            return 0;

        long localLen;
        try { localLen = new FileInfo(tempPartPath).Length; }
        catch { return 0; }

        if (localLen <= 0) return 0;

        if (remoteTotalBytes > 0 && localLen > remoteTotalBytes)
            return 0; // Local .part is larger than remote file — remote file changed or part is corrupt.

        var offset = persistedOffset > 0 ? Math.Min(localLen, persistedOffset) : localLen;
        if (remoteTotalBytes > 0)
        {
            if (offset > remoteTotalBytes) return 0;
            if (offset == remoteTotalBytes) return offset; // Complete temp file already on disk.
        }
        return offset;
    }

    /// <summary>
    /// Classifies AFC errors that indicate a disconnect, timeout, or transport drop where the
    /// partial <c>.part</c> file and current queue index must be preserved for safe resume.
    /// </summary>
    internal static bool IsTransportAfcError(AfcError error) => error is
        AfcError.MuxError or
        AfcError.ServiceNotConnected or
        AfcError.ServiceClientFailed or
        AfcError.OpTimeout or
        AfcError.IoError or
        AfcError.OpInterrupted or
        AfcError.EmptyResponse or
        AfcError.IncompleteHeader or
        AfcError.OpHeaderInvalid;

    /// <summary>Copies the selected items from the device to a local folder, with optional HEIC conversion.</summary>
    public async Task<int> ExportAsync(
        string udid,
        IReadOnlyList<PhotoItem> items,
        string destinationFolder,
        IProgress<PhotoTransferProgress>? progress = null,
        HeicExportConversionMode conversionMode = HeicExportConversionMode.Disabled,
        bool deleteOriginalHeic = true,
        int jpegQuality = 92,
        Action? onDeviceTransferCompleted = null,
        CancellationToken ct = default)
    {
        var result = await ExportWithResumeAsync(
            udid,
            items,
            destinationFolder,
            new PhotoExportOptions
            {
                ConversionMode = conversionMode,
                DeleteOriginalHeic = deleteOriginalHeic,
                JpegQuality = jpegQuality,
                OnDeviceTransferCompleted = onDeviceTransferCompleted,
            },
            progress,
            ct).ConfigureAwait(false);
        return result.DoneCount;
    }

    /// <summary>
    /// Copies items from the device to a local folder with full support for:
    /// - `.part` temp files and mid-file byte-offset resume via `afc_file_seek`
    /// - cooperative pause/resume checkpoints
    /// - duplicate-file conflict prompt (with Apply-to-all) checking the actual target filename
    /// - zero-RAM streaming for DuringTransfer HEIC→JPEG conversion
    /// - scoped PostTransfer conversion of only the files exported in this batch
    /// - strict truncation &amp; open error checking (never silently increments done count)
    /// </summary>
    public Task<PhotoExportResult> ExportWithResumeAsync(
        string udid,
        IReadOnlyList<PhotoItem> items,
        string destinationFolder,
        PhotoExportOptions options,
        IProgress<PhotoTransferProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(async () =>
        {
            Directory.CreateDirectory(destinationFolder);

            var startIndex = Math.Clamp(options.StartIndex, 0, items.Count);
            var done = Math.Max(0, options.InitialDoneCount);
            var skipped = Math.Max(0, options.InitialSkippedCount);
            var failed = Math.Max(0, options.InitialFailedCount);
            var exportedHeicPaths = options.InitialExportedHeicPaths is not null
                ? new List<string>(options.InitialExportedHeicPaths)
                : new List<string>();
            var conversionMode = options.ConversionMode;
            var deleteOriginalHeic = options.DeleteOriginalHeic;
            var jpegQuality = Math.Clamp(options.JpegQuality, 1, 100);
            var currentIndex = startIndex;
            string? lastError = null;

            PhotoConflictAction? applyToAllAction = null;

            void EmitCheckpoint(int index, long fileOffset, long fileTotal, string? tempPath, bool paused, string? destPath = null)
            {
                options.OnCheckpoint?.Invoke(new PhotoExportCheckpoint(
                    CurrentIndex: index,
                    DoneCount: done,
                    SkippedCount: skipped,
                    FailedCount: failed,
                    CurrentFileOffset: fileOffset,
                    CurrentFileTotalBytes: fileTotal,
                    CurrentFileTempPath: tempPath,
                    IsPaused: paused,
                    ExportedHeicPaths: exportedHeicPaths.ToList(),
                    CurrentFileDestPath: destPath));
            }

            bool CheckPauseRequested() => options.IsPauseRequested?.Invoke() == true;

            // 1. Device Transfer Phase
            if (startIndex < items.Count)
            {
                using var session = OpenSession(udid);
                var afc = session.Afc;
                var client = session.Client;

                for (var i = startIndex; i < items.Count; i++)
                {
                    currentIndex = i;
                    var item = items[i];

                    if (CheckPauseRequested())
                    {
                        var pausedTemp = i == startIndex ? options.InitialCurrentFileTempPath : null;
                        var pausedDest = i == startIndex ? options.InitialCurrentFileDestPath : null;
                        var pausedOffset = i == startIndex ? options.InitialCurrentFileOffset : 0;
                        var pausedTotal = i == startIndex ? options.InitialCurrentFileTotalBytes : item.SizeBytes;
                        EmitCheckpoint(i, pausedOffset, pausedTotal, pausedTemp, paused: true, destPath: pausedDest);
                        return new PhotoExportResult(done, skipped, failed, items.Count, IsPaused: true, LastError: lastError);
                    }

                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new PhotoTransferProgress(done + skipped + failed, items.Count, item.FileName));

                    bool isHeic = MediaConverterService.IsHeic(item.FileName);
                    bool convertDuring = isHeic && conversionMode == HeicExportConversionMode.DuringTransfer;
                    var targetFileName = ResolveTargetFileName(item, conversionMode);
                    var desiredDestPath = Path.Combine(destinationFolder, targetFileName);

                    // Resume state applies only to the exact item we stopped on.
                    var resumeOffset = 0L;
                    string? resumeTempPath = null;
                    string? resumeDestPath = null;
                    if (i == startIndex && !string.IsNullOrWhiteSpace(options.InitialCurrentFileTempPath))
                    {
                        resumeTempPath = options.InitialCurrentFileTempPath;
                    }
                    if (i == startIndex && !string.IsNullOrWhiteSpace(options.InitialCurrentFileDestPath))
                    {
                        resumeDestPath = options.InitialCurrentFileDestPath;
                    }

                    // Determine final destination path (preserving any previously resolved KeepBoth/Replace
                    // path across pause/resume so the user is never re-prompted for the same file).
                    string finalDestPath = resumeDestPath ?? desiredDestPath;
                    var conflictAlreadyResolved = resumeDestPath is not null;
                    if (!conflictAlreadyResolved && resumeTempPath is null && File.Exists(desiredDestPath))
                    {
                        if (applyToAllAction is { } remembered)
                        {
                            var resolved = ResolveDestinationConflictPath(desiredDestPath, remembered);
                            if (resolved is null)
                            {
                                skipped++;
                                EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                                continue;
                            }
                            finalDestPath = resolved;
                        }
                        else if (options.PromptOnDuplicate && options.OnConflict is not null)
                        {
                            var response = await options.OnConflict(new PhotoConflictRequest(
                                Item: item,
                                ExistingLocalPath: desiredDestPath,
                                TargetFileName: targetFileName,
                                DeviceUdid: udid)).ConfigureAwait(false);

                            if (response.ApplyToAll)
                                applyToAllAction = response.Action;

                            var resolved = ResolveDestinationConflictPath(desiredDestPath, response.Action);
                            if (resolved is null)
                            {
                                skipped++;
                                EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                                continue;
                            }
                            finalDestPath = resolved;
                        }
                        else
                        {
                            finalDestPath = MakeUniquePath(desiredDestPath);
                        }
                    }

                    // Stat remote file so we can validate resume offset and catch silent truncation.
                    var remoteInfo = ReadFileInfo(afc, client, item.RemotePath);
                    var remoteSize = remoteInfo.Size > 0 ? remoteInfo.Size : item.SizeBytes;

                    // Use a stable .part temp path next to destination (or the persisted one when resuming).
                    var tempBasePath = convertDuring
                        ? Path.Combine(destinationFolder, $"{Path.GetFileNameWithoutExtension(finalDestPath)}.heic.part")
                        : $"{finalDestPath}.part";
                    if (!string.IsNullOrWhiteSpace(resumeTempPath))
                        tempBasePath = resumeTempPath;

                    resumeOffset = i == startIndex
                        ? ComputeSafeResumeOffset(tempBasePath, remoteSize, options.InitialCurrentFileOffset)
                        : 0;

                    // If the resumed file's persisted remote size changed since pause, restart from byte 0.
                    if (i == startIndex
                        && options.InitialCurrentFileTotalBytes > 0
                        && remoteSize > 0
                        && options.InitialCurrentFileTotalBytes != remoteSize)
                    {
                        AppLog.Info($"photos: remote size changed for {item.FileName} ({options.InitialCurrentFileTotalBytes} -> {remoteSize}); restarting from byte 0");
                        resumeOffset = 0;
                    }

                    ulong handle = 0;
                    var openErr = afc.afc_file_open(client, item.RemotePath, AfcFileMode.FopenRdonly, ref handle);
                    if (openErr != AfcError.Success)
                    {
                        lastError = $"AFC open failed for '{item.FileName}' ({openErr})";
                        AppLog.Warn($"photos: {lastError}");
                        if (IsTransportAfcError(openErr))
                        {
                            // Transport drop / cable yank: preserve partial file & exact index so reconnect resumes cleanly.
                            var preservedTemp = i == startIndex && !string.IsNullOrWhiteSpace(options.InitialCurrentFileTempPath)
                                ? options.InitialCurrentFileTempPath
                                : (File.Exists(tempBasePath) ? tempBasePath : null);
                            var preservedOffset = preservedTemp is not null && File.Exists(preservedTemp)
                                ? new FileInfo(preservedTemp).Length
                                : (i == startIndex ? options.InitialCurrentFileOffset : 0);
                            var preservedTotal = remoteSize > 0 ? remoteSize : (i == startIndex ? options.InitialCurrentFileTotalBytes : 0);
                            EmitCheckpoint(i, preservedOffset, preservedTotal, preservedTemp, paused: true, destPath: finalDestPath);
                            return new PhotoExportResult(done, skipped, failed, items.Count, IsPaused: true, LastError: lastError);
                        }
                        failed++;
                        EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                        continue;
                    }

                    var fileComplete = false;
                    var filePaused = false;
                    long totalWritten = 0;
                    AfcError lastReadErr = AfcError.Success;

                    try
                    {
                        bool seekOk = true;
                        if (resumeOffset > 0 && (remoteSize <= 0 || resumeOffset < remoteSize))
                        {
                            var seekErr = afc.afc_file_seek(client, handle, resumeOffset, 0 /* SEEK_SET */);
                            if (seekErr != AfcError.Success)
                            {
                                AppLog.Warn($"photos: afc_file_seek({resumeOffset}) failed for '{item.FileName}' ({seekErr}); restarting from byte 0");
                                seekOk = false;
                                resumeOffset = 0;
                            }
                        }

                        var alreadyCompleteInTemp = resumeOffset > 0 && remoteSize > 0 && resumeOffset == remoteSize;
                        if (alreadyCompleteInTemp)
                        {
                            totalWritten = resumeOffset;
                            fileComplete = true;
                        }
                        else
                        {
                            FileStream? output = null;
                            try
                            {
                                if (seekOk && resumeOffset > 0 && File.Exists(tempBasePath))
                                {
                                    output = new FileStream(tempBasePath, FileMode.Open, FileAccess.Write, FileShare.None, (int)ChunkSize);
                                    if (output.Length != resumeOffset)
                                    {
                                        try { output.SetLength(resumeOffset); }
                                        catch (Exception tex)
                                        {
                                            AppLog.Warn($"photos: truncate to {resumeOffset} failed for '{tempBasePath}' ({tex.Message}); restarting from byte 0");
                                            output.Dispose();
                                            output = new FileStream(tempBasePath, FileMode.Create, FileAccess.Write, FileShare.None, (int)ChunkSize);
                                            resumeOffset = 0;
                                            afc.afc_file_seek(client, handle, 0, 0);
                                        }
                                    }
                                    output.Seek(resumeOffset, SeekOrigin.Begin);
                                }
                                else
                                {
                                    output = new FileStream(tempBasePath, FileMode.Create, FileAccess.Write, FileShare.None, (int)ChunkSize);
                                    resumeOffset = 0;
                                }

                                totalWritten = resumeOffset;
                                var buffer = new byte[ChunkSize];
                                var lastCheckpointBytes = totalWritten;
                                uint read;
                                do
                                {
                                    if (CheckPauseRequested())
                                    {
                                        output.Flush(flushToDisk: true);
                                        filePaused = true;
                                        break;
                                    }

                                    ct.ThrowIfCancellationRequested();
                                    read = 0;
                                    var err = afc.afc_file_read(client, handle, buffer, ChunkSize, ref read);
                                    if (err != AfcError.Success)
                                    {
                                        lastReadErr = err;
                                        break;
                                    }
                                    if (read > 0)
                                    {
                                        output.Write(buffer, 0, (int)read);
                                        totalWritten += read;
                                        // Persist offset every ~4 MiB so an unexpected disconnect resumes near the exact spot.
                                        if (totalWritten - lastCheckpointBytes >= 4 * 1024 * 1024)
                                        {
                                            output.Flush();
                                            lastCheckpointBytes = totalWritten;
                                            EmitCheckpoint(i, totalWritten, remoteSize, tempBasePath, paused: false, destPath: finalDestPath);
                                        }
                                    }
                                }
                                while (read > 0);

                                if (filePaused)
                                {
                                    EmitCheckpoint(i, totalWritten, remoteSize, tempBasePath, paused: true, destPath: finalDestPath);
                                    return new PhotoExportResult(done, skipped, failed, items.Count, IsPaused: true, LastError: lastError);
                                }

                                output.Flush(flushToDisk: true);
                            }
                            finally
                            {
                                output?.Dispose();
                            }

                            if (lastReadErr == AfcError.Success && (remoteSize <= 0 || totalWritten == remoteSize))
                            {
                                fileComplete = true;
                            }
                            else
                            {
                                lastError = lastReadErr != AfcError.Success
                                    ? $"AFC read error for '{item.FileName}' ({lastReadErr})"
                                    : $"Truncated transfer for '{item.FileName}': got {totalWritten} of {remoteSize} bytes";
                                AppLog.Warn($"photos: {lastError}");
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Leave .part file intact and persist offset so reconnect/reopen can resume cleanly.
                        var safeOffset = File.Exists(tempBasePath) ? new FileInfo(tempBasePath).Length : totalWritten;
                        EmitCheckpoint(i, safeOffset, remoteSize, tempBasePath, paused: true, destPath: finalDestPath);
                        throw;
                    }
                    finally
                    {
                        try { afc.afc_file_close(client, handle); } catch { /* best effort */ }
                    }

                    if (!fileComplete)
                    {
                        if (IsTransportAfcError(lastReadErr))
                        {
                            // Connection dropped / timed out mid-file: preserve .part file and checkpoint
                            // at this exact index so reconnect resumes instead of wiping the whole queue.
                            var safeOffset = File.Exists(tempBasePath) ? new FileInfo(tempBasePath).Length : totalWritten;
                            EmitCheckpoint(i, safeOffset, remoteSize, tempBasePath, paused: true, destPath: finalDestPath);
                            return new PhotoExportResult(done, skipped, failed, items.Count, IsPaused: true, LastError: lastError);
                        }
                        failed++;
                        TryDeleteFile(tempBasePath);
                        EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                        continue;
                    }

                    // If we resumed a temp file without a previously saved finalDestPath and it already exists, check conflict now.
                    if (!conflictAlreadyResolved && resumeTempPath is not null && File.Exists(finalDestPath))
                    {
                        if (applyToAllAction is { } remembered)
                        {
                            var resolved = ResolveDestinationConflictPath(finalDestPath, remembered);
                            if (resolved is null)
                            {
                                TryDeleteFile(tempBasePath);
                                skipped++;
                                EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                                continue;
                            }
                            finalDestPath = resolved;
                        }
                        else if (options.PromptOnDuplicate && options.OnConflict is not null)
                        {
                            var response = await options.OnConflict(new PhotoConflictRequest(
                                Item: item,
                                ExistingLocalPath: finalDestPath,
                                TargetFileName: Path.GetFileName(finalDestPath),
                                DeviceUdid: udid)).ConfigureAwait(false);

                            if (response.ApplyToAll)
                                applyToAllAction = response.Action;

                            var resolved = ResolveDestinationConflictPath(finalDestPath, response.Action);
                            if (resolved is null)
                            {
                                TryDeleteFile(tempBasePath);
                                skipped++;
                                EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                                continue;
                            }
                            finalDestPath = resolved;
                        }
                        else
                        {
                            finalDestPath = MakeUniquePath(finalDestPath);
                        }
                    }

                    // Finalize the file on disk (converting HEIC -> JPEG via disk temp file if requested).
                    try
                    {
                        var writtenPath = finalDestPath;
                        if (convertDuring)
                        {
                            var convertedOk = MediaConverterService.ConvertImageToJpeg(
                                tempBasePath, finalDestPath, jpegQuality, preserveTimestamps: true);
                            if (convertedOk)
                            {
                                TryDeleteFile(tempBasePath);
                            }
                            else
                            {
                                // Fallback: keep original HEIC if conversion fails.
                                var fallbackHeic = MakeUniquePath(Path.Combine(destinationFolder, item.FileName));
                                File.Move(tempBasePath, fallbackHeic, overwrite: true);
                                writtenPath = fallbackHeic;
                                AppLog.Warn($"photos: HEIC conversion failed for '{item.FileName}', saved original as '{Path.GetFileName(fallbackHeic)}'");
                            }
                        }
                        else
                        {
                            File.Move(tempBasePath, finalDestPath, overwrite: true);
                            if (isHeic)
                                exportedHeicPaths.Add(finalDestPath);
                        }

                        if (remoteInfo.Modified is { } modUtc)
                        {
                            try { File.SetLastWriteTimeUtc(writtenPath, modUtc.UtcDateTime); } catch { /* best effort */ }
                        }

                        done++;
                        EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                    }
                    catch (Exception ex)
                    {
                        lastError = $"Failed to finalize '{item.FileName}': {ex.Message}";
                        AppLog.Warn($"photos: {lastError}");
                        TryDeleteFile(tempBasePath);
                        failed++;
                        EmitCheckpoint(i + 1, 0, 0, null, paused: false);
                    }
                }
            } // Session is closed here! iPhone connection is released.

            // 2. Post-Transfer Phase (ONLY convert HEIC files exported by THIS batch)
            if (conversionMode == HeicExportConversionMode.PostTransfer && exportedHeicPaths.Count > 0)
            {
                // Signal that device copy is completely finished and device may be disconnected before conversion begins
                options.OnDeviceTransferCompleted?.Invoke();

                progress?.Report(new PhotoTransferProgress(done + skipped + failed, items.Count, "Конвертация HEIC в JPEG..."));
                await _mediaConverter.ConvertPostExportFilesAsync(
                    exportedHeicPaths,
                    deleteOriginalHeic,
                    jpegQuality,
                    null,
                    ct).ConfigureAwait(false);
            }

            progress?.Report(new PhotoTransferProgress(done + skipped + failed, items.Count, ""));
            return new PhotoExportResult(done, skipped, failed, items.Count, IsPaused: false, LastError: lastError);
        }, ct);

    /// <summary>
    /// Copies local files onto the device Camera Roll (DCIM) and then tries to get Photos to
    /// ingest them.
    ///
    /// The copy alone is not enough: iOS scans DCIM only when its own importer runs, so files
    /// written here can sit on the device without ever appearing in the Camera Roll. The
    /// result reports each step so the caller can tell a real import from files merely
    /// parked on disk.
    /// </summary>
    public Task<PhotoImportResult> ImportAsync(
        string udid,
        IReadOnlyList<string> localFiles,
        IProgress<PhotoTransferProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(async () =>
        {
            // Names of the files actually written, used to confirm ingestion afterwards.
            var written = new List<string>();
            var done = 0;
            {
            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            var targetDir = ResolveImportFolder(afc, client);

            AfcError lastError = AfcError.Success;
            string? lastFailedFile = null;

            foreach (var local in localFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(local)) continue;

                var name = Path.GetFileName(local);
                progress?.Report(new PhotoTransferProgress(done, localFiles.Count, name));

                // iOS only ingests names that match its own camera pattern; anything else is
                // left sitting in DCIM and never appears in Photos, which is what made import
                // look like it silently did nothing.
                var remotePath = NextImportPath(afc, client, targetDir, name);

                ulong handle = 0;
                var openResult = afc.afc_file_open(client, remotePath, AfcFileMode.FopenWronly, ref handle);
                if (openResult != AfcError.Success)
                {
                    lastError = openResult;
                    lastFailedFile = name;
                    continue;
                }

                var wroteWholeFile = true;
                try
                {
                    using var input = File.OpenRead(local);
                    var buffer = new byte[ChunkSize];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        uint wroteBytes = 0;
                        var chunk = read == buffer.Length ? buffer : buffer[..read];
                        var writeResult = afc.afc_file_write(client, handle, chunk, (uint)read, ref wroteBytes);
                        // A short write is as much a failure as an error code: the file would
                        // land truncated and Photos would reject it.
                        if (writeResult != AfcError.Success || wroteBytes != (uint)read)
                        {
                            lastError = writeResult == AfcError.Success ? AfcError.UnknownError : writeResult;
                            lastFailedFile = name;
                            wroteWholeFile = false;
                            break;
                        }
                    }
                }
                finally
                {
                    afc.afc_file_close(client, handle);
                }

                // Read the size back rather than trusting the write calls: AFC reports success
                // for a write the device later drops, and a short file is one Photos refuses
                // without saying why.
                if (wroteWholeFile)
                {
                    var expected = new FileInfo(local).Length;
                    var actual = ReadFileInfo(afc, client, remotePath).Size;
                    if (actual != expected)
                    {
                        AppLog.Warn($"photos: {remotePath} is {actual} bytes on the device, expected {expected}");
                        wroteWholeFile = false;
                        lastError = AfcError.UnknownError;
                        lastFailedFile = name;
                    }
                }

                // Only a complete file counts. The previous version incremented regardless,
                // so a failed transfer was still reported to the user as imported.
                if (wroteWholeFile)
                {
                    done++;
                    written.Add(Path.GetFileName(remotePath));
                }
                else
                {
                    afc.afc_remove_path(client, remotePath); // do not leave a truncated file behind
                }
            }

            progress?.Report(new PhotoTransferProgress(done, localFiles.Count, ""));

            // Failing silently is what hid this bug, so a total failure is raised. AFC denies
            // writes to DCIM when the device is locked, which is the usual cause.
            if (done == 0 && lastError != AfcError.Success)
                throw new IOException($"AFC refused the transfer of '{lastFailedFile}' ({lastError}). Unlock the device and confirm \"Trust this computer\".");

            } // the AFC session is closed here: indexing and the library check open their own

            if (done == 0)
                return new PhotoImportResult { Copied = 0, Total = localFiles.Count };

            // Probed before nudging the importer, so the log shows what the device offers even
            // when the notification route works.
            var photoSync = ProbePhotoSyncService(udid);
            var indexingRequested = RequestPhotoIndexing(udid);

            var appeared = await WaitForLibraryAsync(udid, written, ct).ConfigureAwait(false);
            AppLog.Info($"photos: imported {done} file(s); indexing requested: {indexingRequested}; " +
                        $"in the library: {appeared}");

            return new PhotoImportResult
            {
                Copied = done,
                Total = localFiles.Count,
                IndexingRequested = indexingRequested,
                AppearedInLibrary = appeared,
                PhotoSyncAvailable = photoSync,
            };
        }, ct);

    /// <summary>
    /// Asks the device to re-scan DCIM by posting the notifications its own importer listens
    /// for. Returns true when the device accepted them.
    ///
    /// There is no public "rescan the Camera Roll" call, so these are the notifications iTunes
    /// posts around a sync. They work on some firmware and are ignored on others, which is why
    /// the result is checked against the library rather than assumed.
    /// </summary>
    private static bool RequestPhotoIndexing(string udid)
    {
        // Posted in order: the sync-ended pair is what makes the importer run on firmware that
        // reacts at all; the others put the device into and out of the same state as a sync.
        string[] notifications =
        [
            "com.apple.itunes-mobdev.syncWillStart",
            "com.apple.itunes-mobdev.syncDidStart",
            "com.apple.mobile.data_sync",
            "com.apple.mobile.data_sync.domain_changed",
            "com.apple.mobile.sync_data_class",
            "com.apple.mobile.tethered_sync",
            "com.apple.mobile.lockdown.device_name_changed",
            "com.apple.itunes-mobdev.syncDidFinish",
        ];

        var accepted = NativeDevice.PostNotificationsBounded(udid, notifications, timeoutMs: 2500);
        if (!accepted && !DeviceTransport.IsNetwork(udid))
        {
            AppLog.Info("photos: the device did not open or accept the notification service");
        }
        return accepted;
    }

    /// <summary>
    /// Waits, briefly, for the imported names to turn up in the library database.
    ///
    /// This is what tells "Photos ingested the files" apart from "the files are sitting in
    /// DCIM": ingestion is asynchronous, so the database is re-read a few times before giving
    /// up. A null map means the database is unreadable (Apple restricts it on current iOS), in
    /// which case there is nothing to confirm and the caller is told so rather than misled.
    /// </summary>
    private async Task<bool> WaitForLibraryAsync(string udid, List<string> names, CancellationToken ct)
    {
        if (names.Count == 0) return false;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            // The importer needs a moment; the first pass is deliberately not immediate.
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

            var known = await TryReadLibraryFileNamesAsync(udid, ct).ConfigureAwait(false);
            if (known is null)
            {
                AppLog.Info("photos: the library database is unreadable, cannot confirm the import");
                return false;
            }

            if (names.All(known.Contains)) return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the file names the library database knows about, or null when it cannot be read.
    /// </summary>
    private async Task<HashSet<string>?> TryReadLibraryFileNamesAsync(string udid, CancellationToken ct)
    {
        // Freshly pulled every time: this is asked precisely because the caller is waiting
        // for the library to catch up with files just written, and a cached copy predates them.
        var localDb = await GetLibraryDatabaseAsync(udid, forceRefresh: true, progress: null, ct)
            .ConfigureAwait(false);
        if (localDb is null) return null;

        try
        {
            using var conn = new SqliteConnection($"Data Source={localDb};Mode=ReadOnly;Cache=Private;Pooling=False;");
            conn.Open();

            using var command = conn.CreateCommand();
            command.CommandText = "SELECT ZFILENAME FROM ZASSET WHERE ZFILENAME IS NOT NULL";

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                names.Add(reader.GetString(0));
            }

            return names;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Info($"photos: could not read the library database ({ex.Message})");
            return null;
        }
    }

    /// <summary>
    /// Reboots the device, with the user's consent, so Photos re-scans DCIM on the way up.
    ///
    /// On firmware that ignores the sync notifications this is the only way imported files
    /// reach the Camera Roll, so it is offered rather than left as folklore for the user to
    /// discover.
    /// </summary>
    public Task<bool> RestartDeviceAsync(string udid, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var idevice = LibiMobileDevice.Instance.iDevice;
            var relay = LibiMobileDevice.Instance.DiagnosticsRelay;

            try
            {
                if (NativeDevice.Open(udid, out var device) != iDeviceError.Success) return false;
                using (device)
                {
                    var started = relay.diagnostics_relay_client_start_service(device, out var client, "IPAStudio");
                    if (started != DiagnosticsRelayError.Success)
                    {
                        AppLog.Warn($"photos: the device did not open the diagnostics service ({started})");
                        return false;
                    }

                    using (client)
                    {
                        // Wait for the disconnect: the device otherwise cuts the connection
                        // mid-request and the reboot is reported as a failure.
                        var error = relay.diagnostics_relay_restart(
                            client, DiagnosticsRelayAction.ActionFlagWaitForDisconnect);

                        if (error != DiagnosticsRelayError.Success)
                            AppLog.Warn($"photos: the device refused to restart ({error})");

                        return error == DiagnosticsRelayError.Success;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"photos: could not restart the device ({ex.Message})");
                return false;
            }
        }, ct);

    /// <summary>
    /// Checks whether the device offers Apple's private photo-sync service and answers a first
    /// plist exchange.
    ///
    /// This is a probe, not an implementation: the protocol is undocumented, so what it can
    /// honestly do is record whether the service exists on this firmware. The DCIM copy above
    /// is what imports the files either way; this only makes the log useful if the service
    /// turns out to be reachable.
    /// </summary>
    private static bool ProbePhotoSyncService(string udid)
    {
        var idevice = LibiMobileDevice.Instance.iDevice;
        var lockdown = LibiMobileDevice.Instance.Lockdown;
        var plistService = LibiMobileDevice.Instance.PropertyListService;
        var plist = LibiMobileDevice.Instance.Plist;

        try
        {
            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success) return false;
            using (device)
            {
                if (lockdown.lockdownd_client_new_with_handshake(device, out var lockdownClient, "IPAStudio")
                    != LockdownError.Success)
                    return false;

                using (lockdownClient)
                {
                    var started = lockdown.lockdownd_start_service(
                        lockdownClient, "com.apple.mobile.photosync", out var descriptor);

                    if (started != LockdownError.Success)
                    {
                        AppLog.Info($"photos: the device does not offer photosync ({started})");
                        return false;
                    }

                    using (descriptor)
                    {
                        if (plistService.property_list_service_client_new(device, descriptor, out var service)
                            != PropertyListServiceError.Success)
                            return false;

                        using (service)
                        {
                            // The service speaks plists; a version request is the least it can
                            // be asked without pretending to know the rest of the protocol.
                            using var request = plist.plist_new_dict();
                            plist.plist_dict_set_item(request, "MessageName", plist.plist_new_string("Version"));

                            if (plistService.property_list_service_send_xml_plist(service, request)
                                != PropertyListServiceError.Success)
                                return false;

                            var received = plistService.property_list_service_receive_plist_with_timeout(
                                service, out var reply, 5000);

                            if (received != PropertyListServiceError.Success)
                            {
                                AppLog.Info($"photos: photosync opened but did not answer ({received})");
                                return false;
                            }

                            using (reply)
                            {
                                uint length = 0;
                                plist.plist_to_xml(reply, out var xml, ref length);
                                AppLog.Info("photos: photosync answered: " +
                                            (xml?.Replace("\n", " ") ?? "(empty)"));
                                return true;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"photos: could not probe photosync ({ex.Message})");
            return false;
        }
    }

    /// <summary>
    /// Picks the DCIM folder to import into: the highest existing NNNAPPLE folder, or a new
    /// 100APPLE when the device has none.
    ///
    /// The name matters. Files used to go to a made-up "900IPAST" folder, and iOS ignores
    /// folders outside its own naming scheme, so imported photos never showed up in Photos.
    /// </summary>
    private static string ResolveImportFolder(IAfcApi afc, AfcClientHandle client)
    {
        var best = string.Empty;

        if (afc.afc_read_directory(client, "/DCIM", out var albums) == AfcError.Success && albums is not null)
        {
            foreach (var album in albums)
            {
                if (album is "." or "..") continue;
                // NNNAPPLE: three digits followed by APPLE.
                if (album.Length != 8 || !album.EndsWith("APPLE", StringComparison.OrdinalIgnoreCase)) continue;
                if (!album[..3].All(char.IsAsciiDigit)) continue;
                if (string.Compare(album, best, StringComparison.OrdinalIgnoreCase) > 0) best = album;
            }
        }

        if (best.Length > 0) return $"/DCIM/{best}";

        const string fallback = "/DCIM/100APPLE";
        afc.afc_make_directory(client, fallback); // ignored if it already exists
        return fallback;
    }

    /// <summary>
    /// Builds a free "IMG_NNNN" path in the target folder, keeping the original extension.
    ///
    /// The camera naming pattern is used because iOS skips files that do not follow it, and
    /// a fresh number avoids overwriting a photo already on the device.
    /// </summary>
    private static string NextImportPath(IAfcApi afc, AfcClientHandle client, string targetDir, string localName)
    {
        var ext = Path.GetExtension(localName);
        if (string.IsNullOrEmpty(ext)) ext = ".JPG";

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (afc.afc_read_directory(client, targetDir, out var existing) == AfcError.Success && existing is not null)
        {
            foreach (var name in existing) taken.Add(name);
        }

        // Start high enough not to collide with the camera's own numbering straight away.
        for (var n = 9000; n < 9999; n++)
        {
            var candidate = $"IMG_{n}{ext.ToUpperInvariant()}";
            if (taken.Add(candidate)) return $"{targetDir}/{candidate}";
        }

        return $"{targetDir}/IMG_{DateTime.Now:HHmmss}{ext.ToUpperInvariant()}";
    }

    /// <summary>
    /// Reads multiple files in a single AFC session, returning their raw bytes up to
    /// <paramref name="maxBytesEach"/> each. Much faster than opening a new session per
    /// file, because the USB/lockdown handshake happens only once.
    /// </summary>
    public Task<Dictionary<string, byte[]>> ReadFilesAsync(
        string udid,
        IReadOnlyList<string> remotePaths,
        long maxBytesEach,
        CancellationToken ct = default)
        => Task.Run<Dictionary<string, byte[]>>(() =>
        {
            var results = new Dictionary<string, byte[]>(remotePaths.Count);
            if (remotePaths.Count == 0) return results;

            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            foreach (var remotePath in remotePaths)
            {
                ct.ThrowIfCancellationRequested();

                ulong handle = 0;
                if (afc.afc_file_open(client, remotePath, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
                    continue;

                try
                {
                    using var ms = new MemoryStream();
                    var buffer = new byte[ChunkSize];
                    uint read;
                    do
                    {
                        ct.ThrowIfCancellationRequested();
                        read = 0;
                        if (afc.afc_file_read(client, handle, buffer, ChunkSize, ref read) != AfcError.Success) break;
                        if (read > 0) ms.Write(buffer, 0, (int)read);
                        if (maxBytesEach > 0 && ms.Length >= maxBytesEach) break;
                    }
                    while (read > 0);
                    results[remotePath] = ms.ToArray();
                }
                finally
                {
                    afc.afc_file_close(client, handle);
                }
            }

            return results;
        }, ct);

    /// <summary>
    /// Tries to read the real album names from the Photos library database.
    ///
    /// The DCIM folders (100APPLE, 101APPLE, …) are not albums: iOS starts a new one every
    /// 999 files, so presenting them as albums produced the meaningless "Camera (101)",
    /// "Camera (102)" list. The actual album names, and which assets belong to them, live
    /// in /PhotoData/Photos.sqlite.
    ///
    /// Returns null when the database cannot be read — Apple restricts this path on
    /// current iOS, so a refusal is the expected outcome rather than an error, and the
    /// caller must have a fallback. The file is copied locally first because SQLite needs
    /// random access, which AFC streaming does not provide.
    /// </summary>
    public async Task<Dictionary<string, string>?> TryReadAlbumNamesAsync(
        string udid,
        CancellationToken ct = default,
        IProgress<PhotoTransferProgress>? progress = null,
        bool forceRefresh = false)
    {
        var localDb = await GetLibraryDatabaseAsync(udid, forceRefresh, progress, ct).ConfigureAwait(false);
        if (localDb is null) return null;

        return await Task.Run<Dictionary<string, string>?>(() =>
        {
            try
            {
                return ReadAlbumMap(localDb, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Unreadable or unexpected schema: fall back rather than fail the screen.
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Guards the pull so two callers never copy the same database at once.</summary>
    private readonly SemaphoreSlim _libraryDbLock = new(1, 1);

    /// <summary>The local copy of the library database, and when it was taken.</summary>
    private (string Udid, string Path, DateTime TakenUtc)? _libraryDb;

    /// <summary>
    /// How long a copy is reused. Long enough to cover a screen open (album names, then the
    /// covers, then a re-scan), short enough that a photo taken meanwhile is picked up.
    /// </summary>
    private static readonly TimeSpan LibraryDbLifetime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Returns a local copy of /PhotoData/Photos.sqlite, reusing a recent one.
    ///
    /// The file is hundreds of megabytes on a full device and every caller needs random
    /// access to it, so it has to be copied off first. It used to be pulled again for each
    /// question asked of it - once for the album names, again to confirm an import - which
    /// is what made opening the screen take so long. One copy now serves them all.
    ///
    /// Returns null when the path is restricted, which is the expected outcome on current
    /// iOS rather than an error; callers fall back to folder-derived names.
    /// </summary>
    private async Task<string?> GetLibraryDatabaseAsync(
        string udid,
        bool forceRefresh,
        IProgress<PhotoTransferProgress>? progress,
        CancellationToken ct)
    {
        await _libraryDbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh
                && _libraryDb is { } cached
                && string.Equals(cached.Udid, udid, StringComparison.OrdinalIgnoreCase)
                && DateTime.UtcNow - cached.TakenUtc < LibraryDbLifetime
                && File.Exists(cached.Path))
            {
                AppLog.Info("photos: reusing the library database copy");
                return cached.Path;
            }

            // A copy kept by an earlier run of the app. Reused on sight, without asking the
            // device how old it is: finding that out costs an AFC stat, and the answer would
            // not change what happens next — album names are stable enough that showing them
            // instantly and refreshing in the background beats a minutes-long wait. The
            // caller triggers that refresh through forceRefresh.
            var persisted = PersistentLibraryDbPath(udid);
            if (!forceRefresh && File.Exists(persisted))
            {
                AppLog.Info("photos: using the stored library database copy");
                _libraryDb = (udid, persisted, DateTime.UtcNow);
                return persisted;
            }

            var folder = Path.GetDirectoryName(persisted)!;
            Directory.CreateDirectory(folder);

            // Written under a temporary name and moved into place once whole, so a transfer
            // cut short by an unplugged cable cannot leave a half-copied database behind for
            // the next run to read as if it were complete.
            var staging = persisted + ".part";
            var pulled = await Task.Run(() =>
            {
                if (!TryPullFile(udid, "/PhotoData/Photos.sqlite", staging, ct, progress)) return false;

                // Best-effort: absence is fine, the main file is still usable.
                TryPullFile(udid, "/PhotoData/Photos.sqlite-wal", persisted + "-wal", ct);
                TryPullFile(udid, "/PhotoData/Photos.sqlite-shm", persisted + "-shm", ct);
                return true;
            }, ct).ConfigureAwait(false);

            if (!pulled)
            {
                TryDeleteFile(staging);
                return null;
            }

            try
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(persisted))
                {
                    try { File.Delete(persisted); } catch { /* best effort */ }
                }
                File.Move(staging, persisted, overwrite: true);
            }
            catch (Exception ex)
            {
                // The bytes are on disk but not where the next run will look. Usable now,
                // so the screen still gets its names; only the caching is lost.
                AppLog.Warn($"photos: could not store the library database copy ({ex.Message})");
                _libraryDb = (udid, staging, DateTime.UtcNow);
                return staging;
            }

            _libraryDb = (udid, persisted, DateTime.UtcNow);
            return persisted;
        }
        finally
        {
            _libraryDbLock.Release();
        }
    }

    /// <summary>
    /// Where this device's library database copy is kept between runs.
    ///
    /// Keyed by UDID so two phones never overwrite each other's copy — the device path is
    /// identical on every iPhone, so the name alone would collide.
    /// </summary>
    private string PersistentLibraryDbPath(string udid)
    {
        var safe = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(udid)))[..16];
        return Path.Combine(_tools.PhotoLibraryDbCacheFolder, safe, "Photos.sqlite");
    }

    /// <summary>Removes one file, ignoring the usual "still in use" failures.</summary>
    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* cache cleanup */ }
    }

    /// <summary>Copies one device file to a local path. Returns false if unavailable.</summary>
    private static bool TryPullFile(
        string udid,
        string remotePath,
        string localPath,
        CancellationToken ct,
        IProgress<PhotoTransferProgress>? progress = null)
    {
        try
        {
            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            // Read up front so the progress report has a total to divide by. One stat against
            // a transfer of hundreds of megabytes is not worth optimising away, and without it
            // the wait can only be reported as a spinner with no idea how far along it is.
            var totalBytes = progress is null ? 0 : ReadFileInfo(afc, client, remotePath).Size;

            ulong handle = 0;
            if (afc.afc_file_open(client, remotePath, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
                return false;

            try
            {
                // A larger chunk than the grid uses: the library database runs to hundreds of
                // megabytes, and at 256 KiB per round-trip the read alone accounted for most
                // of the wait before album names appeared.
                const uint bulkChunk = 1024 * 1024 * 4;

                using var fs = new FileStream(
                    localPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: (int)bulkChunk, useAsync: false);
                var buffer = new byte[bulkChunk];
                uint read;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    read = 0;
                    if (afc.afc_file_read(client, handle, buffer, bulkChunk, ref read) != AfcError.Success) break;
                    if (read > 0) fs.Write(buffer, 0, (int)read);

                    // Reported per chunk, which at 4 MiB a time is a manageable number of UI
                    // updates even for a database of several hundred megabytes.
                    if (progress is not null && totalBytes > 0)
                    {
                        progress.Report(new PhotoTransferProgress(
                            (int)(fs.Length / 1024), (int)(totalBytes / 1024), ""));
                    }
                }
                while (read > 0);
                return fs.Length > 0;
            }
            finally
            {
                afc.afc_file_close(client, handle);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>
    /// Maps "DCIM sub-folder + file name" to the album containing that asset.
    ///
    /// Keyed by file name rather than by asset id so the caller can match rows it built
    /// from a directory listing, without a second pass over the database.
    ///
    /// Opened read-only and immutable: the copy may have been taken mid-write, and
    /// immutable stops SQLite from trying to recover the journal (which would fail on a
    /// partial copy and throw away the names we can still read).
    /// </summary>
    private static Dictionary<string, string>? ReadAlbumMap(string dbPath, CancellationToken ct)
    {
        // Immutable, not just ReadOnly: the copy was taken while iOS may have been writing,
        // so the journal can look dirty. ReadOnly alone makes SQLite try to recover it and
        // fail the open outright, discarding names we could still have read.
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Private;Pooling=False;");
        conn.DefaultTimeout = 5;
        conn.Open();

        // Applied after opening because it is a URI-level flag the builder won't emit.
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA query_only = 1;";
            pragma.ExecuteNonQuery();
        }

        // Table and column names moved between iOS versions (ZGENERICALBUM/ZALBUMLIST,
        // Z_26ASSETS/Z_27ASSETS and so on). Rather than hard-code one schema, find the
        // join table by shape: whichever Z_*ASSETS table exists on this device.
        var joinTable = QueryScalarString(conn,
            "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'Z\\_%ASSETS' ESCAPE '\\' LIMIT 1");
        if (string.IsNullOrEmpty(joinTable)) return null;

        // The join table has two foreign-key columns, named per iOS version, e.g.
        // Z_26ALBUMS / Z_34ASSETS. Match on the ALBUM/ASSET suffix and require the two to
        // be different columns: matching loosely once picked the same column twice, which
        // produced a self-join that silently returned nothing.
        var albumColumn = QueryScalarString(conn,
            $"SELECT name FROM pragma_table_info('{joinTable}') WHERE name LIKE '%ALBUMS' LIMIT 1");
        var assetColumn = QueryScalarString(conn,
            $"SELECT name FROM pragma_table_info('{joinTable}') WHERE name LIKE '%ASSETS' LIMIT 1");
        if (string.IsNullOrEmpty(albumColumn) || string.IsNullOrEmpty(assetColumn)
            || string.Equals(albumColumn, assetColumn, StringComparison.OrdinalIgnoreCase))
            return null;

        // ZTITLE is the user-visible album name; ZFILENAME/ZDIRECTORY locate the asset.
        // ZKIND separates user albums from system containers (Hidden, Recently Deleted and
        // the smart albums); it is read so those can be named rather than dropped, which is
        // why they were missing from the album list even though their photos were listed.
        var kindColumn = ColumnExists(conn, "ZGENERICALBUM", "ZKIND") ? "g.ZKIND" : "NULL";

        // A trashed album is one the user deleted; its photos are still in the Camera Roll,
        // so they are grouped under the Camera Roll rather than a name that no longer exists.
        var notTrashed = ColumnExists(conn, "ZGENERICALBUM", "ZTRASHEDSTATE")
            ? "AND (g.ZTRASHEDSTATE IS NULL OR g.ZTRASHEDSTATE = 0)"
            : "";

        var sql = $"""
            SELECT a.ZFILENAME, g.ZTITLE, {kindColumn}
            FROM {joinTable} j
            JOIN ZGENERICALBUM g ON g.Z_PK = j.{albumColumn}
            JOIN ZASSET a        ON a.Z_PK = j.{assetColumn}
            WHERE 1 = 1 {notTrashed}
            """;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Album kinds seen on this device, logged afterwards: when a group is missing from
        // the screen this is what shows whether the album was read and under which kind.
        var kinds = new HashSet<(string Title, long Kind)>();

        // Hidden assets first, so a photo that is both hidden and in an album is filed
        // under Hidden — that matches how iOS presents it. ZHIDDEN is not present on
        // every schema version, so its absence must not fail the whole read.
        if (ColumnExists(conn, "ZASSET", "ZHIDDEN"))
        {
            try
            {
                using var hiddenCmd = conn.CreateCommand();
                hiddenCmd.CommandText = "SELECT ZFILENAME FROM ZASSET WHERE ZHIDDEN = 1";
                using var hiddenReader = hiddenCmd.ExecuteReader();
                var hiddenLabel = Loc.Get("L.Photos.Hidden");
                while (hiddenReader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (hiddenReader.IsDBNull(0)) continue;
                    var hiddenName = hiddenReader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(hiddenName)) map[hiddenName] = hiddenLabel;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (SqliteException)
            {
                // Hidden is a bonus; carry on with the regular albums.
            }
        }

        // Then the trash. A deleted asset keeps its file in DCIM until iOS purges it, so the
        // directory scan still lists it; without this pass it stayed grouped under the album
        // it used to belong to, and "Recently Deleted" appeared only on devices that also
        // expose the trash as an album row. Written after Hidden and before the albums so the
        // trash wins, which is how iOS presents an asset that is both deleted and filed.
        if (ColumnExists(conn, "ZASSET", "ZTRASHEDSTATE"))
        {
            try
            {
                using var trashedCmd = conn.CreateCommand();
                trashedCmd.CommandText = "SELECT ZFILENAME FROM ZASSET WHERE ZTRASHEDSTATE = 1";
                using var trashedReader = trashedCmd.ExecuteReader();
                var trashedLabel = Loc.Get("L.Photos.Albums.RecentlyDeleted");
                var trashedCount = 0;
                while (trashedReader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (trashedReader.IsDBNull(0)) continue;
                    var trashedName = trashedReader.GetString(0);
                    if (string.IsNullOrWhiteSpace(trashedName)) continue;
                    map[trashedName] = trashedLabel;
                    trashedCount++;
                }

                if (trashedCount > 0)
                    AppLog.Info($"photos: {trashedCount} deleted items are still on the device");
            }
            catch (OperationCanceledException) { throw; }
            catch (SqliteException)
            {
                // The trash is a bonus group; carry on with the regular albums.
            }
        }

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.IsDBNull(0)) continue;
                var fileName = reader.GetString(0);
                if (string.IsNullOrWhiteSpace(fileName)) continue;

                var kind = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2);
                var title = reader.IsDBNull(1) ? null : reader.GetString(1);

                // System containers carry no title, so untitled albums used to be skipped
                // outright - which hid the Hidden and Recently Deleted groups. Name them
                // from ZKIND instead, and only drop a container we cannot name at all.
                if (string.IsNullOrWhiteSpace(title)) title = SystemAlbumName(kind);
                if (title is null) continue;

                if (kind is { } k) kinds.Add((title, k));

                // An asset can sit in several albums; keep the first so grouping is stable.
                map.TryAdd(fileName, title);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (SqliteException)
        {
            // ZGENERICALBUM/ZASSET/ZTITLE are not guaranteed across iOS versions. A schema
            // we don't recognise means "no names available", not a broken screen — return
            // whatever was already read and let the caller fall back.
            return map.Count > 0 ? map : null;
        }

        if (kinds.Count > 0)
            AppLog.Info("photos: albums " + string.Join(", ",
                kinds.OrderBy(k => k.Kind).Select(k => $"{k.Title} (kind {k.Kind})")));

        return map.Count > 0 ? map : null;
    }

    /// <summary>
    /// Names a titleless system album from its ZKIND, or null when the kind is unknown.
    ///
    /// iOS keeps these as albums with no title, so they cannot be told apart any other way.
    /// The values are stable across the releases this was checked against, but an unknown
    /// kind is skipped rather than guessed: a wrong name is worse than no group.
    /// </summary>
    private static string? SystemAlbumName(long? kind) => kind switch
    {
        1505 => Loc.Get("L.Photos.Hidden"),
        1506 => Loc.Get("L.Photos.Albums.RecentlyDeleted"),
        _ => null,
    };

    /// <summary>True when the table has the given column on this schema version.</summary>
    private static bool ColumnExists(SqliteConnection conn, string table, string column)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = $c LIMIT 1";
            cmd.Parameters.AddWithValue("$c", column);
            return cmd.ExecuteScalar() is not null;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    /// <summary>Runs a query returning a single string, or null if it yields nothing.</summary>
    private static string? QueryScalarString(SqliteConnection conn, string sql)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar() as string;
        }
        catch
        {
            // Older SQLite builds lack pragma_table_info as a table-valued function.
            return null;
        }
    }

    /// <summary>
    /// Reads iOS's own pre-rendered thumbnails for the given items in one AFC session.
    ///
    /// Why this exists: the grid used to fetch the *source* files to build previews. A
    /// DNG is ~25 MB and a HEIC several MB, so filling one screen of tiles meant pulling
    /// hundreds of megabytes over USB and decoding it — the reason tiles trickled in over
    /// many seconds. iOS has already rendered a small JPEG for every item in
    /// /PhotoData/Thumbnails; each is a few KB, so a whole viewport costs less than a
    /// single source photo did.
    ///
    /// Returns only what it finds. The layout is undocumented and varies by iOS version,
    /// so callers must treat a miss as normal and fall back to decoding the source. A
    /// thumbnail here is also authoritative for formats Windows cannot decode at all
    /// (DNG/HEIC without the codec), which is why those tiles were blank.
    /// </summary>
    public Task<Dictionary<string, byte[]>> ReadIosThumbnailsAsync(
        string udid,
        IReadOnlyList<PhotoItem> items,
        CancellationToken ct = default)
        => Task.Run<Dictionary<string, byte[]>>(() =>
        {
            var results = new Dictionary<string, byte[]>(items.Count);
            if (items.Count == 0) return results;

            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();

                foreach (var candidate in ThumbnailCandidates(afc, client, item))
                {
                    ulong handle = 0;
                    if (afc.afc_file_open(client, candidate, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
                        continue;

                    try
                    {
                        using var ms = new MemoryStream();
                        var buffer = new byte[ChunkSize];
                        uint read;
                        do
                        {
                            ct.ThrowIfCancellationRequested();
                            read = 0;
                            if (afc.afc_file_read(client, handle, buffer, ChunkSize, ref read) != AfcError.Success) break;
                            if (read > 0) ms.Write(buffer, 0, (int)read);
                            // Guard against a mis-guessed path pointing at something huge:
                            // a real thumbnail is never anywhere near this size.
                            if (ms.Length >= 512 * 1024) break;
                        }
                        while (read > 0);

                        if (ms.Length > 0)
                        {
                            results[item.RemotePath] = ms.ToArray();
                            break; // found one; skip the remaining candidates
                        }
                    }
                    finally
                    {
                        afc.afc_file_close(client, handle);
                    }
                }
            }

            if (results.Count < items.Count)
                AppLog.Info($"photos: {results.Count} of {items.Count} previews read from the device");

            return results;
        }, ct);

    /// <summary>
    /// Directories where iOS may keep pre-rendered previews for a Camera Roll file, as
    /// format strings taking the file's path relative to the root ("DCIM/100APPLE/IMG_1.HEIC").
    ///
    /// The layout is undocumented and moves between releases, so each is listed rather than
    /// relied on. Metadata matters most for video: it mirrors DCIM with a rendered still, and
    /// a video has no frame this app can decode itself.
    /// </summary>
    private static readonly string[] ThumbnailDirectories =
    [
        "/PhotoData/Thumbnails/V2/{0}",
        "/PhotoData/Metadata/{0}",
        "/PhotoData/Mutations/{0}/Adjustments",
        // Video stills sit beside the movie's metadata rather than under its own name on
        // some releases, which is why video tiles stayed blank while photos worked: the
        // folder above exists for a HEIC but not for the matching MOV.
        "/PhotoData/Thumbnails/{0}",
        "/PhotoData/Metadata/{0}/Metadata",
    ];

    /// <summary>
    /// The directory layout that last produced a preview, so it can be tried first and
    /// logged once. Guessing every layout for every file costs a round-trip per miss.
    /// </summary>
    private string? _thumbnailDirectoryHit;

    /// <summary>Layouts already mentioned in the log, so each is reported once.</summary>
    private readonly HashSet<string> _loggedThumbnailLayouts = new(StringComparer.Ordinal);

    /// <summary>Set once the "no layout worked" diagnostics have been logged, so they appear once.</summary>
    private bool _thumbnailLayoutLogged;

    /// <summary>
    /// Paths where iOS may keep a pre-rendered thumbnail for one Camera Roll file, best
    /// first.
    ///
    /// Each candidate directory is listed rather than probed by name: the size-class file
    /// names (5005.JPG and friends) differ across iOS releases, so guessing them found
    /// nothing on current firmware - which is why video tiles stayed blank and HEIC fell
    /// back to decoding whole originals. Within a directory the largest JPEG wins, since
    /// the smallest are icon-sized and look soft in the grid.
    /// </summary>
    private IEnumerable<string> ThumbnailCandidates(IAfcApi afc, AfcClientHandle client, PhotoItem item)
    {
        // "/DCIM/100APPLE/IMG_0001.HEIC" -> "DCIM/100APPLE/IMG_0001.HEIC"
        var relative = item.RemotePath.TrimStart('/');

        // Start with whatever worked last time: on one device the layout is the same for
        // every file, so this turns several failed listings per photo into one.
        var layouts = _thumbnailDirectoryHit is { } hit
            ? new[] { hit }.Concat(ThumbnailDirectories.Where(d => d != hit))
            : ThumbnailDirectories.AsEnumerable();

        // Some releases key the preview folder on the name without its extension, so both
        // spellings are tried; the plain name first because that is the common case.
        var noExtension = Path.ChangeExtension(relative, null);
        var names = string.Equals(noExtension, relative, StringComparison.Ordinal)
            ? new[] { relative }
            : new[] { relative, noExtension };

        foreach (var layout in layouts)
        {
            foreach (var name in names)
            {
                var folder = string.Format(CultureInfo.InvariantCulture, layout, name);

                // Descends one level: several layouts put the rendered sizes in a
                // sub-folder (".../IMG_0001.MOV/Thumbs/5005.JPG"), and stopping at the top
                // level found nothing there — a video then had no preview at all, since
                // unlike a photo it has no original this app could decode itself.
                var jpegs = LargestJpegsFirst(afc, client, folder, depth: 1);
                if (jpegs.Count == 0) continue;

                // Remembered so the next item starts with the layout that just worked.
                // Logged only for layouts not seen before: stills and movies can live under
                // different ones, and without this the two would trade places in the log
                // once per tile.
                _thumbnailDirectoryHit = layout;
                if (_loggedThumbnailLayouts.Add(layout))
                    AppLog.Info($"photos: previews found under {layout}");

                foreach (var path in jpegs) yield return path;
                yield break;
            }
        }

        LogThumbnailLayoutOnce(afc, client, item.RemotePath);
    }

    /// <summary>
    /// Every JPEG in <paramref name="folder"/> (and, while <paramref name="depth"/> allows,
    /// its sub-folders), largest first.
    ///
    /// Largest first because the smallest rendered size is icon-sized and looks soft in the
    /// grid. Sub-folders are walked because the layout differs per iOS release and per media
    /// type; entries with no extension are taken to be directories, which avoids one stat
    /// round-trip per name.
    /// </summary>
    private static List<string> LargestJpegsFirst(
        IAfcApi afc, AfcClientHandle client, string folder, int depth)
    {
        if (afc.afc_read_directory(client, folder, out var entries) != AfcError.Success
            || entries is null)
            return [];

        var jpegs = new List<string>();
        var subFolders = new List<string>();

        foreach (var name in entries)
        {
            if (name is "." or "..") continue;

            if (name.EndsWith(".JPG", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".JPEG", StringComparison.OrdinalIgnoreCase))
            {
                jpegs.Add($"{folder}/{name}");
            }
            else if (depth > 0 && string.IsNullOrEmpty(Path.GetExtension(name)))
            {
                subFolders.Add($"{folder}/{name}");
            }
        }

        foreach (var sub in subFolders)
            jpegs.AddRange(LargestJpegsFirst(afc, client, sub, depth - 1));

        // A single entry needs no ordering, and ordering is what costs: the sort below stats
        // every candidate, one AFC round trip each, to pick the one file that then gets read.
        // On the common layout — one rendered size per photo — that doubled the protocol
        // traffic behind every tile for no change in the result.
        if (jpegs.Count <= 1) return jpegs;

        // iOS names the rendered sizes by size class (5003.JPG, 5005.JPG, …) and the larger
        // class always sorts later, so descending by name puts the biggest first without
        // asking the device anything. The previous pass sorted by real byte size; that is
        // marginally more accurate on an unrecognised layout, but not worth one round trip
        // per candidate on every layout. Only the sort order is at stake — a mis-ordered
        // guess still yields a usable thumbnail, just occasionally a softer one.
        jpegs.Sort(static (a, b) => string.Compare(b, a, StringComparison.OrdinalIgnoreCase));
        return jpegs;
    }

    /// <summary>
    /// Lists the preview roots once when no known layout held a preview.
    ///
    /// Without this a device with an unrecognised layout just shows empty tiles and there is
    /// nothing to go on; the listing names the directories actually present so the layout can
    /// be added.
    /// </summary>
    private void LogThumbnailLayoutOnce(IAfcApi afc, AfcClientHandle client, string remotePath)
    {
        if (_thumbnailLayoutLogged || _thumbnailDirectoryHit is not null) return;
        _thumbnailLayoutLogged = true;

        AppLog.Warn($"photos: no pre-rendered preview for {remotePath} under any known layout");

        foreach (var root in new[] { "/PhotoData/Thumbnails", "/PhotoData/Metadata", "/PhotoData/Mutations" })
        {
            if (afc.afc_read_directory(client, root, out var entries) != AfcError.Success || entries is null)
            {
                AppLog.Info($"photos: {root} is not readable");
                continue;
            }

            var names = entries.Where(n => n is not ("." or "..")).Take(20).ToList();
            AppLog.Info($"photos: {root} holds [{string.Join(", ", names)}]");
        }
    }

    /// <summary>Reads one media file fully into memory (used for thumbnails/preview).</summary>
    public Task<byte[]?> ReadFileAsync(string udid, string remotePath, long maxBytes, CancellationToken ct = default)
        => Task.Run<byte[]?>(() =>
        {
            using var session = OpenSession(udid);
            var afc = session.Afc;
            var client = session.Client;

            ulong handle = 0;
            if (afc.afc_file_open(client, remotePath, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
                return null;

            try
            {
                using var ms = new MemoryStream();
                var buffer = new byte[ChunkSize];
                uint read;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    read = 0;
                    if (afc.afc_file_read(client, handle, buffer, ChunkSize, ref read) != AfcError.Success) break;
                    if (read > 0) ms.Write(buffer, 0, (int)read);
                    if (maxBytes > 0 && ms.Length >= maxBytes) break;
                }
                while (read > 0);
                return ms.ToArray();
            }
            finally
            {
                afc.afc_file_close(client, handle);
            }
        }, ct);

    /// <summary>
    /// Reads size and modification date for one path. Costs a round-trip to the device,
    /// so callers should avoid it on the path that first populates the grid.
    /// </summary>
    private static (long Size, DateTimeOffset? Modified) ReadFileInfo(
        IAfcApi afc, AfcClientHandle client, string path)
    {
        if (afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> info) != AfcError.Success || info is null)
            return (0, null);

        long size = 0;
        DateTimeOffset? modified = null;

        for (var i = 0; i + 1 < info.Count; i += 2)
        {
            var key = info[i];
            var value = info[i + 1];
            switch (key)
            {
                case "st_size" when long.TryParse(value, out var s): size = s; break;
                case "st_mtime" when long.TryParse(value, out var ns):
                    // libimobiledevice reports nanoseconds since the Unix epoch.
                    modified = DateTimeOffset.FromUnixTimeMilliseconds(ns / 1_000_000);
                    break;
            }
        }

        return (size, modified);
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>Bundles the native handles for one AFC session.</summary>
    private sealed class AfcSession : IDisposable
    {
        public IAfcApi Afc { get; }
        public AfcClientHandle Client { get; }
        private readonly iDeviceHandle _device;

        public AfcSession(IAfcApi afc, iDeviceHandle device, AfcClientHandle client)
        {
            Afc = afc;
            _device = device;
            Client = client;
        }

        public void Dispose()
        {
            // Disposing the safe handles frees the native client/device for us
            // (afc_client_free takes a raw pointer, so we don't call it directly).
            try { Client.Dispose(); } catch { /* best effort */ }
            try { _device.Dispose(); } catch { /* best effort */ }
        }
    }
}

/// <summary>Progress for a photo export/import operation.</summary>
public readonly record struct PhotoTransferProgress(int Completed, int Total, string CurrentFile);

/// <summary>Action chosen when an exported photo's destination filename already exists.</summary>
public enum PhotoConflictAction
{
    KeepBoth = 0,
    Replace = 1,
    Skip = 2,
}

/// <summary>Information passed to the duplicate-photo comparison prompt.</summary>
public sealed record PhotoConflictRequest(
    PhotoItem Item,
    string ExistingLocalPath,
    string TargetFileName,
    string DeviceUdid);

/// <summary>User choice returned by the duplicate-photo comparison prompt.</summary>
public sealed record PhotoConflictResponse(
    PhotoConflictAction Action,
    bool ApplyToAll = false);

/// <summary>Checkpoint snapshot emitted during resumable device photo export.</summary>
public sealed record PhotoExportCheckpoint(
    int CurrentIndex,
    int DoneCount,
    int SkippedCount,
    int FailedCount,
    long CurrentFileOffset,
    long CurrentFileTotalBytes,
    string? CurrentFileTempPath,
    bool IsPaused,
    IReadOnlyList<string> ExportedHeicPaths,
    string? CurrentFileDestPath = null);

/// <summary>Configuration for a resumable, conflict-aware device photo export.</summary>
public sealed class PhotoExportOptions
{
    public HeicExportConversionMode ConversionMode { get; init; } = HeicExportConversionMode.Disabled;
    public bool DeleteOriginalHeic { get; init; } = true;
    public int JpegQuality { get; init; } = 92;
    public Action? OnDeviceTransferCompleted { get; init; }

    public int StartIndex { get; init; }
    public int InitialDoneCount { get; init; }
    public int InitialSkippedCount { get; init; }
    public int InitialFailedCount { get; init; }
    public long InitialCurrentFileOffset { get; init; }
    public long InitialCurrentFileTotalBytes { get; init; }
    public string? InitialCurrentFileTempPath { get; init; }
    public string? InitialCurrentFileDestPath { get; init; }
    public IReadOnlyList<string>? InitialExportedHeicPaths { get; init; }

    public bool PromptOnDuplicate { get; init; }
    public Func<PhotoConflictRequest, Task<PhotoConflictResponse>>? OnConflict { get; init; }
    public Func<bool>? IsPauseRequested { get; init; }
    public Action<PhotoExportCheckpoint>? OnCheckpoint { get; init; }
}

/// <summary>Outcome of a resumable device photo export.</summary>
public sealed record PhotoExportResult(
    int DoneCount,
    int SkippedCount,
    int FailedCount,
    int TotalCount,
    bool IsPaused,
    string? LastError = null);

/// <summary>
/// Size and date fetched for one Camera Roll item, delivered separately from the item
/// itself so the owner of the UI thread decides when to apply it.
/// </summary>
public readonly record struct PhotoMetadata(PhotoItem Item, long SizeBytes, DateTimeOffset? ModifiedUtc);
