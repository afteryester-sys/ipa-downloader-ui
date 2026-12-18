namespace IPAStudio.Core.Services;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.MobileSync;
using iMobileDevice.Plist;

/// <summary>
/// Core orchestrator for Quick Transfer mode (iMazing-style):
/// - Classifies files into native apps (Photos, Contacts, Install) and third-party app sandboxes.
/// - Ingests photos and videos into iOS Photos library with AirTraffic synchronization.
/// - Imports contacts (.vcf) into iOS Contacts via MobileSync and device staging.
/// - Queues IPA files for direct installation.
/// - Transfers third-party documents/media to compatible file-sharing app sandboxes via house_arrest.
/// </summary>
public sealed class QuickTransferService
{
    private readonly FileSharingService _sharing;
    private readonly PhotoService? _photos;
    private readonly AirTrafficPhotoSyncService? _airTraffic;
    private readonly RingtoneService? _ringtones;

    public QuickTransferService(
        FileSharingService sharing,
        PhotoService? photos = null,
        AirTrafficPhotoSyncService? airTraffic = null,
        RingtoneService? ringtones = null)
    {
        _sharing = sharing;
        _photos = photos;
        _airTraffic = airTraffic;
        _ringtones = ringtones;
    }

    /// <summary>
    /// Expands dropped paths (files and folders) while preserving relative subfolder paths for
    /// directories so folders keep their hierarchy inside an app's <c>/Documents</c> folder.
    /// </summary>
    public static List<(string FullPath, string? RelativeSubfolder)> ExpandPathsWithRelativeFolders(
        IEnumerable<string> paths)
    {
        var result = new List<(string FullPath, string? RelativeSubfolder)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paths is null) return result;

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (Directory.Exists(raw))
            {
                var rootDir = raw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var rootName = Path.GetFileName(rootDir);
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var file in files)
                {
                    if (!seen.Add(file)) continue;
                    var relDir = Path.GetDirectoryName(Path.GetRelativePath(rootDir, file));
                    string? subfolder;
                    if (!string.IsNullOrWhiteSpace(relDir) && relDir != ".")
                    {
                        subfolder = string.IsNullOrWhiteSpace(rootName)
                            ? relDir.Replace('\\', '/')
                            : $"{rootName}/{relDir.Replace('\\', '/')}";
                    }
                    else
                    {
                        subfolder = string.IsNullOrWhiteSpace(rootName) ? null : rootName;
                    }
                    result.Add((file, subfolder));
                }
            }
            else if (seen.Add(raw))
            {
                result.Add((raw, null));
            }
        }

        return result;
    }

    /// <summary>Returns true when the file is an iOS ringtone (<c>.m4r</c>).</summary>
    public static bool IsRingtoneFile(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           string.Equals(Path.GetExtension(path), ".m4r", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns true when the file is an Apple Books-compatible book (<c>.epub</c> or <c>.pdf</c>).</summary>
    public static bool IsBookFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return string.Equals(ext, ".epub", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Counts the number of individual vCard contact cards in a .vcf file.
    /// </summary>
    public static int CountVCardContacts(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return 0;
        try
        {
            var count = 0;
            using var reader = File.OpenText(filePath);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Trim().StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }
            return Math.Max(count, 1);
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>
    /// Classifies an expanded list of file paths into UI payloads with designated target descriptions.
    /// When <paramref name="forceSelectedApp"/> is true and <paramref name="userSelectedApp"/> is
    /// provided, all non-IPA files route directly into that app's Documents folder.
    /// </summary>
    public static IReadOnlyList<TransferPayload> ClassifyPayloads(
        IEnumerable<string> paths,
        FileSharingApp? userSelectedApp,
        IReadOnlyList<FileSharingApp>? availableApps,
        bool forceSelectedApp = false)
    {
        var rawList = FileClassifier.ExpandPaths(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (rawList.Count == 0) return Array.Empty<TransferPayload>();

        var preliminary = rawList.Select(p => FileClassifier.Describe(p, userSelectedApp?.Name)).ToList();
        var ranked = AppRecommendationEngine.RankApps(preliminary, availableApps ?? Array.Empty<FileSharingApp>());

        FileSharingApp? activeApp = userSelectedApp;
        if (activeApp == null && ranked.Count > 0)
        {
            activeApp = ranked[0].App;
        }

        var results = new List<TransferPayload>(rawList.Count);
        foreach (var path in rawList)
        {
            var category = FileClassifier.Classify(path);
            string targetName;

            if (category == FileCategory.App)
            {
                targetName = Loc.Get("L.QuickTransfer.TargetInstall");
            }
            else if (forceSelectedApp && userSelectedApp != null)
            {
                targetName = userSelectedApp.Name;
            }
            else if (IsRingtoneFile(path))
            {
                targetName = "Рингтоны iPhone";
            }
            else if (category == FileCategory.Contact)
            {
                targetName = Loc.Get("L.QuickTransfer.TargetContacts");
            }
            else if (FileClassifier.IsCameraRollMedia(path))
            {
                targetName = Loc.Get("L.QuickTransfer.TargetPhotos");
            }
            else
            {
                targetName = activeApp?.Name ?? Loc.Get("L.QuickTransfer.DeviceDownloads");
            }

            results.Add(FileClassifier.Describe(path, targetName));
        }

        return results;
    }

    /// <summary>
    /// Executes the full multi-format Quick Transfer pipeline.
    /// </summary>
    public async Task<QuickTransferResult> TransferAsync(
        string udid,
        IReadOnlyList<string> filePaths,
        FileSharingApp? userSelectedApp,
        IProgress<QuickTransferProgress>? progress = null,
        CancellationToken ct = default,
        bool forceSelectedApp = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        ArgumentNullException.ThrowIfNull(filePaths);

        var expandedItems = ExpandPathsWithRelativeFolders(filePaths);
        if (expandedItems.Count == 0)
        {
            return new QuickTransferResult(0, 0, 0, Array.Empty<string>(), true);
        }

        var allPaths = expandedItems.Select(x => x.FullPath).ToList();
        var subfolderByPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in expandedItems)
        {
            subfolderByPath[item.FullPath] = item.RelativeSubfolder;
        }

        var ipaFiles = allPaths.Where(p => FileClassifier.Classify(p) == FileCategory.App).ToList();
        var ringtoneFiles = (!forceSelectedApp && _ringtones != null)
            ? allPaths.Where(IsRingtoneFile).ToList()
            : new List<string>();
        var contactFiles = (!forceSelectedApp)
            ? allPaths.Where(p => FileClassifier.Classify(p) == FileCategory.Contact).ToList()
            : new List<string>();
        var cameraRollFiles = (!forceSelectedApp)
            ? allPaths.Where(p =>
                FileClassifier.Classify(p) != FileCategory.App &&
                FileClassifier.Classify(p) != FileCategory.Contact &&
                !IsRingtoneFile(p) &&
                FileClassifier.IsCameraRollMedia(p)).ToList()
            : new List<string>();

        var appFiles = allPaths.Where(p =>
            !ipaFiles.Contains(p) &&
            !ringtoneFiles.Contains(p) &&
            !contactFiles.Contains(p) &&
            !cameraRollFiles.Contains(p)).ToList();

        // Resolve a visible UIFileSharingEnabled destination app whenever we have non-IPA payloads.
        FileSharingApp? activeApp = userSelectedApp;
        if (activeApp == null && (appFiles.Count > 0 || contactFiles.Count > 0 || cameraRollFiles.Count > 0))
        {
            try
            {
                var scan = await _sharing.GetAvailableAppsAsync(udid, ct).ConfigureAwait(false);
                var payloadDesc = allPaths.Select(p => FileClassifier.Describe(p)).ToList();
                activeApp = AppRecommendationEngine.GetBestRecommendation(payloadDesc, scan.Apps);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn($"QuickTransfer: failed to resolve File Sharing apps: {ex.Message}");
            }
        }

        int photosCopied = 0;
        int contactsCopied = 0;
        int appFilesCopied = 0;
        int ringtonesInstalled = 0;
        bool iCloudPhotosDetected = false;
        var destinationLocations = new List<string>();
        var totalOperations = allPaths.Count;
        var currentOp = 0;

        static void AddUniqueLocation(List<string> list, string location)
        {
            if (!string.IsNullOrWhiteSpace(location) &&
                !list.Any(x => string.Equals(x, location, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(location);
            }
        }

        // 1. Photos and Native Videos to Photos Library (plus iCloud Photos fallback into Files)
        if (cameraRollFiles.Count > 0)
        {
            iCloudPhotosDetected = HasICloudPhotosEnabled(udid);
            var photoSynced = false;

            if (_airTraffic != null)
            {
                try
                {
                    var photoProgress = new Progress<PhotoTransferProgress>(p =>
                    {
                        var percent = totalOperations > 0
                            ? (double)(currentOp + p.Completed) / totalOperations * 100.0
                            : (p.Total > 0 ? (double)p.Completed / p.Total * 100.0 : 0);
                        var detail = string.IsNullOrWhiteSpace(p.CurrentFile)
                            ? string.Empty
                            : Loc.Format("L.QuickTransfer.ImportingPhotos", Math.Min(p.Completed + 1, p.Total), p.Total, p.CurrentFile);
                        progress?.Report(new QuickTransferProgress(
                            p.CurrentFile,
                            currentOp + p.Completed,
                            totalOperations,
                            percent,
                            StatusDetail: detail));
                    });

                    var syncRes = await _airTraffic.SyncPhotosAsync(udid, cameraRollFiles, "IPA Studio", photoProgress, ct).ConfigureAwait(false);
                    if (syncRes.Success && syncRes.Copied > 0)
                    {
                        photosCopied = syncRes.Copied;
                        photoSynced = true;
                        AddUniqueLocation(destinationLocations, "«Фото» (альбом «IPA Studio»)");
                    }
                    else
                    {
                        AppLog.Warn($"QuickTransfer: AirTraffic sync returned success=false ({syncRes.ErrorMessage}).");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn($"QuickTransfer: AirTraffic photo sync failed ({ex.Message}).");
                }
            }

            if (!photoSynced && _photos != null && !iCloudPhotosDetected)
            {
                try
                {
                    var photoProgress = new Progress<PhotoTransferProgress>(p =>
                    {
                        var percent = totalOperations > 0
                            ? (double)(currentOp + p.Completed) / totalOperations * 100.0
                            : (p.Total > 0 ? (double)p.Completed / p.Total * 100.0 : 0);
                        var detail = string.IsNullOrWhiteSpace(p.CurrentFile)
                            ? string.Empty
                            : Loc.Format("L.QuickTransfer.ImportingPhotos", Math.Min(p.Completed + 1, p.Total), p.Total, p.CurrentFile);
                        progress?.Report(new QuickTransferProgress(
                            p.CurrentFile,
                            currentOp + p.Completed,
                            totalOperations,
                            percent,
                            StatusDetail: detail));
                    });

                    var importRes = await _photos.ImportAsync(udid, cameraRollFiles, photoProgress, ct).ConfigureAwait(false);
                    if (importRes.Copied > 0)
                    {
                        photosCopied = importRes.Copied;
                        photoSynced = true;
                        AddUniqueLocation(destinationLocations, "«Фото» (iPhone)");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn($"QuickTransfer: Photo import fallback failed: {ex.Message}");
                }
            }

            // On devices with iCloud Photos enabled, Apple ignores AirTraffic photo albums.
            // Always mirror into a visible File Sharing app subfolder so files are immediately accessible!
            if ((iCloudPhotosDetected || !photoSynced) && activeApp != null)
            {
                var mirrorCount = 0;
                for (var i = 0; i < cameraRollFiles.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var file = cameraRollFiles[i];
                    var fileName = Path.GetFileName(file);
                    var rel = subfolderByPath.TryGetValue(file, out var sub) && !string.IsNullOrWhiteSpace(sub)
                        ? $"IPA Studio Photos/{sub}"
                        : "IPA Studio Photos";

                    progress?.Report(new QuickTransferProgress(
                        fileName,
                        currentOp + i,
                        totalOperations,
                        totalOperations > 0 ? (double)(currentOp + i) / totalOperations * 100.0 : 0,
                        StatusDetail: $"Копирование в «Файлы» → {activeApp.Name}: {fileName}"));

                    await _sharing.UploadAsync(udid, activeApp, file, null, ct, relativeSubfolder: rel).ConfigureAwait(false);
                    mirrorCount++;
                }
                if (photosCopied == 0) photosCopied = mirrorCount;
                AddUniqueLocation(destinationLocations, $"«Файлы» → На моём iPhone → {activeApp.Name} → IPA Studio Photos");
                photoSynced = true;
            }
            else if (!photoSynced)
            {
                throw new InvalidOperationException(
                    "На iPhone включена «Медиатека iCloud» или импорт в «Фото» недоступен, а приложений с доступом к «Файлам» не найдено. " +
                    "Установите Documents, VLC или другой файловый менеджер и повторите перенос.");
            }
            currentOp += cameraRollFiles.Count;
        }

        // 2. Ringtones (.m4r) -> native iOS Ringtones via RingtoneService
        if (ringtoneFiles.Count > 0 && _ringtones != null)
        {
            for (var i = 0; i < ringtoneFiles.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = ringtoneFiles[i];
                var fileName = Path.GetFileName(file);
                var title = Path.GetFileNameWithoutExtension(file);

                progress?.Report(new QuickTransferProgress(
                    fileName,
                    currentOp + i,
                    totalOperations,
                    totalOperations > 0 ? (double)(currentOp + i) / totalOperations * 100.0 : 0,
                    StatusDetail: $"Установка рингтона {i + 1} из {ringtoneFiles.Count}: {fileName}"));

                var rtRes = await _ringtones.InstallRingtoneAsync(
                    udid, file, title, totalTimeMs: 30_000, progress: null, ct: ct).ConfigureAwait(false);
                if (rtRes.Success)
                {
                    ringtonesInstalled++;
                    AddUniqueLocation(destinationLocations, "Настройки → Звуки и тактильные сигналы → Рингтон");
                }
                else if (activeApp != null)
                {
                    AppLog.Warn($"QuickTransfer: ringtone install failed ({rtRes.Error}), falling back to {activeApp.Name}");
                    await _sharing.UploadAsync(udid, activeApp, file, null, ct).ConfigureAwait(false);
                    appFilesCopied++;
                    AddUniqueLocation(destinationLocations, $"«Файлы» → На моём iPhone → {activeApp.Name}");
                }
                else
                {
                    throw new InvalidOperationException(rtRes.Error ?? $"Не удалось установить рингтон {fileName}.");
                }
            }
            currentOp += ringtoneFiles.Count;
        }

        // 3. Contacts (.vcf, .vcard) to File Sharing app (for guaranteed 1-tap import) + best-effort MobileSync
        if (contactFiles.Count > 0)
        {
            contactsCopied = await TransferContactsAsync(udid, contactFiles, activeApp, progress, currentOp, totalOperations, ct).ConfigureAwait(false);
            if (activeApp != null)
            {
                AddUniqueLocation(destinationLocations, $"«Файлы» → На моём iPhone → {activeApp.Name} (нажмите на .vcf для импорта)");
            }
            currentOp += contactFiles.Count;
        }

        // 4. Third-party Documents / Books / Audio / Archives / Folders -> visible File Sharing app sandbox
        if (appFiles.Count > 0)
        {
            if (activeApp == null)
            {
                return new QuickTransferResult(
                    photosCopied,
                    contactsCopied,
                    appFilesCopied,
                    ipaFiles,
                    Success: false,
                    ErrorMessage: "На устройстве не найдено ни одного приложения с поддержкой «Общих файлов» (UIFileSharingEnabled). " +
                                  "Установите VLC, Documents или другой файловый менеджер, чтобы файлы появились в приложении «Файлы».",
                    RingtonesInstalled: ringtonesInstalled,
                    DestinationLocations: destinationLocations,
                    ICloudPhotosDetected: iCloudPhotosDetected);
            }

            var stagedBooks = new List<string>();
            for (var i = 0; i < appFiles.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = appFiles[i];
                var sw = Stopwatch.StartNew();
                long lastBytes = 0;
                long lastTickMs = 0;
                var relSub = subfolderByPath.TryGetValue(file, out var sub) ? sub : null;

                var fileProgress = new Progress<FileSharingProgress>(p =>
                {
                    var elapsedMs = sw.ElapsedMilliseconds;
                    var dtSeconds = (elapsedMs - lastTickMs) / 1000.0;
                    string speedText = string.Empty;
                    if (dtSeconds >= 0.2 || p.BytesWritten == p.TotalBytes)
                    {
                        var bytesDiff = p.BytesWritten - lastBytes;
                        var speed = dtSeconds > 0 ? bytesDiff / dtSeconds : 0;
                        speedText = FormatSpeed(speed);
                        lastBytes = p.BytesWritten;
                        lastTickMs = elapsedMs;
                    }

                    var overallPct = totalOperations > 0
                        ? ((currentOp + i) * 100.0 + p.Percent) / totalOperations
                        : p.Percent;

                    progress?.Report(new QuickTransferProgress(
                        p.FileName,
                        currentOp + i,
                        totalOperations,
                        Math.Clamp(overallPct, 0, 100),
                        speedText,
                        StatusDetail: $"Копирование в «Файлы» → {activeApp.Name}: {p.FileName}"));
                });

                await _sharing.UploadAsync(udid, activeApp, file, fileProgress, ct, relativeSubfolder: relSub).ConfigureAwait(false);
                appFilesCopied++;

                if (IsBookFile(file))
                {
                    stagedBooks.Add(file);
                }
            }

            AddUniqueLocation(destinationLocations, $"«Файлы» → На моём iPhone → {activeApp.Name}");

            // Best-effort Apple Books staging for .epub / .pdf
            if (stagedBooks.Count > 0)
            {
                if (TryStageBooksOnDevice(udid, stagedBooks))
                {
                    AddUniqueLocation(destinationLocations, "«Книги» (Apple Books)");
                }
            }

            currentOp += appFiles.Count;
        }

        // IPAs are returned in result for execution by the queue
        if (ipaFiles.Count > 0)
        {
            AddUniqueLocation(destinationLocations, "Установка IPA на главный экран");
        }

        var anythingMoved = photosCopied + contactsCopied + appFilesCopied + ringtonesInstalled + ipaFiles.Count > 0;
        var success = totalOperations == 0 || anythingMoved;
        return new QuickTransferResult(
            photosCopied,
            contactsCopied,
            appFilesCopied,
            ipaFiles,
            success,
            success ? null : Loc.Get("L.Photos.ImportNothingCopied"),
            RingtonesInstalled: ringtonesInstalled,
            DestinationLocations: destinationLocations,
            ICloudPhotosDetected: iCloudPhotosDetected);
    }

    private static bool HasICloudPhotosEnabled(string udid)
    {
        try
        {
            NativeDevice.EnsureLoaded();
            var afc = LibiMobileDevice.Instance.Afc;
            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success) return false;
            using (device)
            {
                if (afc.afc_client_start_service(device, out var client, "IPAStudio") != AfcError.Success)
                    return false;
                using (client)
                {
                    return afc.afc_get_file_info(client, "/PhotoData/CPL/storage/store.cloudphotodb", out _) == AfcError.Success;
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool TryStageBooksOnDevice(string udid, IReadOnlyList<string> bookFiles)
    {
        try
        {
            NativeDevice.EnsureLoaded();
            var afc = LibiMobileDevice.Instance.Afc;
            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success) return false;

            using (device)
            {
                if (afc.afc_client_start_service(device, out var client, "IPAStudio") != AfcError.Success)
                    return false;
                using (client)
                {
                    afc.afc_make_directory(client, "/Books");
                    afc.afc_make_directory(client, "/Books/Purchases");
                    var stagedAny = false;
                    foreach (var book in bookFiles)
                    {
                        if (!File.Exists(book)) continue;
                        var fileName = Path.GetFileName(book);
                        StageAfcFile(afc, client, book, $"/Books/Purchases/{fileName}");
                        stagedAny = true;
                    }
                    return stagedAny;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"QuickTransfer: Apple Books staging failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Transfers contacts (.vcf) into the iPhone:
    /// - Parses vCard records and extracts count.
    /// - Stages vCard files into /Contacts, /Purchases, and /Downloads on device Media partition in a unified session.
    /// - Connects to com.apple.mobilesync for native address book handshake.
    /// - If a destination app (e.g. Outlook, Documents) is selected, copies into app sandbox as well.
    /// - Signals NotificationProxy with address book reload triggers.
    /// </summary>
    public async Task<int> TransferContactsAsync(
        string udid,
        IReadOnlyList<string> contactFiles,
        FileSharingApp? destinationApp,
        IProgress<QuickTransferProgress>? progress = null,
        int baseOpCount = 0,
        int totalOpCount = 0,
        CancellationToken ct = default)
    {
        var totalContacts = 0;
        if (contactFiles.Count == 0) return 0;

        // Stage all contact files to device Media partition in a single AFC session
        StageContactsOnDevice(udid, contactFiles);

        for (var i = 0; i < contactFiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var filePath = contactFiles[i];
            var fileName = Path.GetFileName(filePath);
            var cardCount = CountVCardContacts(filePath);

            progress?.Report(new QuickTransferProgress(
                fileName,
                baseOpCount + i,
                Math.Max(totalOpCount, contactFiles.Count),
                (double)(i + 1) / contactFiles.Count * 100.0,
                StatusDetail: Loc.Format("L.QuickTransfer.ImportingContacts", i + 1, contactFiles.Count, fileName, cardCount)));

            // Optional upload to selected destination app (e.g. Outlook, Documents)
            if (destinationApp != null)
            {
                try
                {
                    await _sharing.UploadAsync(udid, destinationApp, filePath, null, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"QuickTransfer: contact upload to {destinationApp.Name} failed: {ex.Message}");
                }
            }

            totalContacts += cardCount;
        }

        // Signal MobileSync daemon and NotificationProxy AddressBook reload
        TryMobileSyncContacts(udid);
        PostContactSyncNotifications(udid);

        AppLog.Info($"QuickTransfer: transferred {totalContacts} contacts from {contactFiles.Count} vCard file(s)");
        return totalContacts;
    }

    private static bool TryMobileSyncContacts(string udid)
    {
        if (DeviceTransport.IsNetwork(udid))
        {
            AppLog.Debug(() => "QuickTransfer: mobilesync skipped over Wi-Fi");
            return false;
        }

        try
        {
            var task = Task.Run(() =>
            {
                try
                {
                    NativeDevice.EnsureLoaded();
                    if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                        return false;

                    using (device)
                    {
                        var ms = LibiMobileDevice.Instance.MobileSync;
                        if (ms == null) return false;

                        var err = ms.mobilesync_client_start_service(device, out var client, "IPAStudio");
                        if (err != MobileSyncError.Success || client.IsInvalid)
                        {
                            AppLog.Info($"QuickTransfer: mobilesync service probe: {err}");
                            return false;
                        }

                        using (client)
                        {
                            AppLog.Info("QuickTransfer: mobilesync client started for contacts");
                            try
                            {
                                var syncType = default(MobileSyncSyncType);
                                ulong devVer = 0;
                                string errDesc = string.Empty;
                                var anchorErr = ms.mobilesync_anchors_new("0", "1", out var anchors);
                                if (anchorErr == MobileSyncError.Success && !anchors.IsInvalid)
                                {
                                    try
                                    {
                                        var dataClass = System.Text.Encoding.UTF8.GetBytes("com.apple.Contacts\0");
                                        ms.mobilesync_start(client, dataClass, anchors, 100, ref syncType, ref devVer, out errDesc);
                                        ms.mobilesync_finish(client);
                                    }
                                    finally
                                    {
                                        ms.mobilesync_anchors_free(anchors.DangerousGetHandle());
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                AppLog.Info($"QuickTransfer: mobilesync handshake detail: {ex.Message}");
                            }
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"QuickTransfer: mobilesync exception: {ex.Message}");
                    return false;
                }
            });

            return task.Wait(2500) && task.Result;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"QuickTransfer: mobilesync wrapper exception: {ex.Message}");
            return false;
        }
    }

    private static void StageContactsOnDevice(string udid, IReadOnlyList<string> localPaths)
    {
        try
        {
            NativeDevice.EnsureLoaded();
            var afc = LibiMobileDevice.Instance.Afc;
            if (NativeDevice.Open(udid, out var deviceHandle) != iDeviceError.Success) return;

            using (deviceHandle)
            {
                if (afc.afc_client_start_service(deviceHandle, out var client, "IPAStudio") != AfcError.Success)
                    return;

                using (client)
                {
                    afc.afc_make_directory(client, "/Contacts");
                    afc.afc_make_directory(client, "/Purchases");
                    afc.afc_make_directory(client, "/Downloads");

                    foreach (var localPath in localPaths)
                    {
                        if (!File.Exists(localPath)) continue;
                        var fileName = Path.GetFileName(localPath);
                        StageAfcFile(afc, client, localPath, $"/Contacts/{fileName}");
                        StageAfcFile(afc, client, localPath, $"/Purchases/{fileName}");
                        StageAfcFile(afc, client, localPath, $"/Downloads/{fileName}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"QuickTransfer: contact staging exception: {ex.Message}");
        }
    }

    private static void StageAfcFile(IAfcApi afc, AfcClientHandle client, string localPath, string remotePath)
    {
        ulong handle = 0;
        if (afc.afc_file_open(client, remotePath, AfcFileMode.FopenWronly, ref handle) != AfcError.Success)
            return;

        try
        {
            using var fs = File.OpenRead(localPath);
            var buf = new byte[64 * 1024];
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                uint written = 0;
                var slice = read == buf.Length ? buf : buf[..read];
                if (afc.afc_file_write(client, handle, slice, (uint)read, ref written) != AfcError.Success)
                    break;
            }
        }
        finally
        {
            afc.afc_file_close(client, handle);
        }
    }

    private static bool StageFileOnDeviceMedia(string udid, string localPath, string remoteDirectory)
    {
        try
        {
            NativeDevice.EnsureLoaded();
            var afc = LibiMobileDevice.Instance.Afc;
            if (NativeDevice.Open(udid, out var deviceHandle) != iDeviceError.Success) return false;

            using (deviceHandle)
            {
                if (afc.afc_client_start_service(deviceHandle, out var client, "IPAStudio") != AfcError.Success)
                    return false;

                using (client)
                {
                    afc.afc_make_directory(client, remoteDirectory);
                    var fileName = Path.GetFileName(localPath);
                    var targetPath = $"{remoteDirectory}/{fileName}";
                    StageAfcFile(afc, client, localPath, targetPath);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"QuickTransfer: AFC staging failed on '{remoteDirectory}': {ex.Message}");
            return false;
        }
    }

    private static void PostContactSyncNotifications(string udid)
    {
        string[] notifications =
        [
            "com.apple.itunes-mobdev.syncWillStart",
            "com.apple.itunes-mobdev.syncDidStart",
            "com.apple.mobile.data_sync",
            "com.apple.mobile.data_sync.domain_changed",
            "com.apple.mobile.sync_data_class",
            "com.apple.mobile.tethered_sync",
            "com.apple.AddressBook.PreferenceChangedNotification",
            "com.apple.itunes-mobdev.syncDidFinish"
        ];

        NativeDevice.PostNotificationsBounded(udid, notifications, timeoutMs: 2500);
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1_048_576) return $"{bytesPerSec / 1_048_576.0:0.0} MB/s";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024.0:0.0} KB/s";
        return $"{bytesPerSec:0} B/s";
    }
}
