using System.Text.Json;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>What to do with the bytes already on disk when a download breaks off.</summary>
public enum ResumeMode
{
    /// <summary>
    /// Classic behaviour: throw the partial archive away and start the app from zero on
    /// every attempt. Predictable, and always ends up with a freshly built file.
    /// </summary>
    RestartFromScratch = 0,

    /// <summary>
    /// Keep what has already been fetched. A partial archive survives between attempts
    /// and between runs of the program, and an archive that turns out to be complete and
    /// correctly licensed is reused instead of being fetched again.
    ///
    /// On the limits of this, so the setting is not mistaken for more than it is: the byte
    /// transfer is performed by ipatool, which cannot continue a broken one. The App Store
    /// issues a single-use download URL together with the FairPlay <c>.sinf</c> licence
    /// that has to be packed into the archive, and ipatool exposes neither, so a
    /// half-written file cannot be topped up mid-stream by us or by it. What this mode
    /// does buy is that finished work is never thrown away: closing the program during a
    /// batch, or failing at the install step after the archive was already written, no
    /// longer costs a full re-download.
    /// </summary>
    KeepPartialFiles = 1,
}

/// <summary>What the queue should do after downloading an IPA.</summary>
public enum InstallMode
{
    /// <summary>Download the IPA to disk and then install it on the device (default).</summary>
    DownloadAndInstall = 0,

    /// <summary>Download only; do not install. The IPA stays in the Apps folder.</summary>
    DownloadOnly = 1,

    /// <summary>Skip downloading; install a locally existing IPA file that is already cached.</summary>
    InstallExistingOnly = 2,
}

/// <summary>How a list on a page lets several items be picked out for a batch action.</summary>
public enum TileSelectionMode
{
    /// <summary>
    /// Pick items by clicking them, the way a file manager or a photo gallery does, with
    /// Ctrl to add one and Shift to add a run. Uncluttered, and it matches the lists the
    /// user meets elsewhere on the machine — but a stray click can drop a batch that took
    /// a while to assemble, which is why it is offered rather than imposed.
    /// </summary>
    Click = 0,

    /// <summary>
    /// Pick items with a tick box drawn on each one. Slower per item, but it states plainly
    /// what is selected and cannot be undone by a stray click.
    ///
    /// The default. It is the mode that shows the user, without being told, that a list can
    /// be selected at all: the box is on the tile whether or not anyone knows to try
    /// dragging or Ctrl-clicking.
    /// </summary>
    Checkbox = 1,
}

/// <summary>Persisted user settings.</summary>
public sealed class AppSettings
{

    /// <summary>UI language: "ru" or "en".</summary>
    public string Language { get; set; } = "ru";

    /// <summary>Color theme: "dark" (default) or "light".</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>Visual skin identifier (e.g. "default", "midnight", "sakura", "emerald", "sunset", "nord", "crimson", "graphite").</summary>
    public string Skin { get; set; } = "default";

    /// <summary>Whether the interactive snowfall animation overlay is enabled across the application.</summary>
    public bool SnowfallEnabled { get; set; } = true;

    /// <summary>ipatool major version: 2 (default, no iCloud needed) or 3.</summary>
    public int IpatoolVersion { get; set; } = 2;

    /// <summary>
    /// Uses the SAP-signed Apple authentication backend (ipatool-rs).
    ///
    /// On by default since Apple began requiring a signed sign-in handshake: the Go
    /// ipatool build cannot produce that signature, so its "auth login" is refused by
    /// Apple before a 2FA code is ever pushed to the trusted device.
    /// </summary>
    public bool UseBetaAppleAuthentication { get; set; } = true;

    /// <summary>
    /// Tracks which authentication-backend migrations have already been applied to this
    /// settings file. A stored "false" for <see cref="UseBetaAppleAuthentication"/>
    /// outranks the new default, so without this an existing install keeps using the
    /// backend Apple no longer accepts - and reinstalling or downgrading the app does not
    /// help, because the file lives in LocalAppData.
    /// </summary>
    public int AppleAuthBackendRevision { get; set; }

    /// <summary>Remote support is strictly opt-in and can be revoked locally at any time.</summary>
    public bool RemoteSupportEnabled { get; set; }

    /// <summary>HTTPS control-plane URL. Kept configurable for self-hosting and staging.</summary>
    public string SupportServerUrl { get; set; } = "https://itunes-installer.vercel.app";

    /// <summary>Stable local peer identifier used to remember trusted PCs for in-app remote control.</summary>
    public string PeerDeviceId { get; set; } = string.Empty;

    /// <summary>Persisted 8-digit pairing code for Data Transfer so it stays the same across restarts.</summary>
    public string OwnPeerCode { get; set; } = string.Empty;

    /// <summary>Previously paired PCs for one-click reconnection inside Data Transfer → Internet.</summary>
    public List<SavedRemotePeer> SavedRemotePeers { get; set; } = new();

    /// <summary>Whether incoming remote-control requests from paired PCs are accepted (always prompts unless remembered).</summary>
    public bool RemoteControlAllowIncoming { get; set; } = true;

    /// <summary>Preferred quality/bandwidth preset for in-app remote control (Auto adapts up to 60 FPS).</summary>
    public RemoteControlQuality RemoteControlQuality { get; set; } = RemoteControlQuality.Auto;

    /// <summary>Last selected monitor index for remote control.</summary>
    public int RemoteControlLastMonitorIndex { get; set; }

    /// <summary>Peers for which the user ticked "Remember for this PC" in the consent prompt.</summary>
    public List<TrustedRemoteControlPeer> TrustedRemoteControlPeers { get; set; } = new();

    /// <summary>Folder where IPA files are stored.</summary>
    public string? AppsFolder { get; set; }

    /// <summary>
    /// Stable local folder offered to Apple Devices/iTunes for supported photo synchronization.
    /// Kept between runs because changing the source makes Apple's client remove the old album.
    /// </summary>
    public string? ApplePhotoSyncFolder { get; set; }

    /// <summary>
    /// Number of parallel downloads (1-6). Default 3.
    ///
    /// Apple shapes each connection individually, so one stream usually cannot
    /// saturate the line. Several concurrent transfers raise total throughput for a
    /// queue; a single app is unaffected. Safe to raise because the authentication
    /// handshakes are serialized separately from the byte transfers.
    /// </summary>
    public int MaxParallelDownloads { get; set; } = 3;

    /// <summary>
    /// Multitasking mode. When enabled, each action becomes a separate operation that can
    /// be minimised to the background and returned to, and several operations run at once.
    ///
    /// Off by default: with it off the app keeps the single-queue path it has always used,
    /// so an existing install behaves exactly as before an update and switching the mode
    /// off is a real escape hatch rather than the new path capped at one.
    /// </summary>
    public bool MultitaskingEnabled { get; set; }

    /// <summary>
    /// How many apps install at once on one device (1-4). Default 2.
    ///
    /// Different devices always install in parallel; this only caps a single device. Above
    /// 2 rarely helps, because the limit is the USB link rather than the phone.
    /// </summary>
    public int MaxParallelInstallsPerDevice { get; set; } = 1;

    /// <summary>
    /// Opt-in accelerated install format (Stage 1 + Stage 2 optimizations):
    /// single-pass ZIP inspection, offloaded client options &amp; cleanup outside installd lock,
    /// AFC session reuse, double-buffered async reads, byte-based staging budget, adaptive
    /// installd concurrency on newer USB devices, Johnson's rule batch ordering, batch
    /// instproxy_lookup verification, and parallel direct downloads.
    ///
    /// Off by default so the classic install pipeline remains completely unchanged unless enabled.
    /// </summary>
    public bool FastInstallFormat { get; set; } = false;

    /// <summary>
    /// When true, the app checks on startup for local conditions that throttle
    /// downloads (Defender scanning the download folder, staging on a different
    /// volume, NTFS compression) and surfaces them. Diagnostics only; nothing is
    /// changed without explicit consent.
    /// </summary>
    public bool CheckThroughputIssues { get; set; } = true;

    /// <summary>
    /// Findings the user chose to dismiss, by <c>Kind</c>, so the same advice is not
    /// repeated on every launch.
    /// </summary>
    public List<string> DismissedThroughputFindings { get; set; } = new();

    /// <summary>
    /// Folders an elevated run confirmed as excluded from Defender. Remembered because
    /// Defender does not disclose its exclusion list to an unelevated process, so
    /// without this the app cannot tell a fix it already applied from one still needed.
    /// </summary>
    public List<string> VerifiedDefenderExclusions { get; set; } = new();

    /// <summary>Last Apple ID used to sign in; pre-filled on the login screen.</summary>
    public string? LastAppleId { get; set; }

    /// <summary>Determines what happens after a download: install, download-only, or install-only.</summary>
    public InstallMode InstallMode { get; set; } = InstallMode.DownloadAndInstall;

    /// <summary>
    /// What happens to a partially downloaded archive when a transfer is interrupted.
    /// Defaults to keeping it, which is the friendlier behaviour on an unreliable link and
    /// cannot produce a bad install: a kept archive is only reused after its size and
    /// FairPlay licence have been verified, and is re-downloaded otherwise.
    /// </summary>
    public ResumeMode ResumeMode { get; set; } = ResumeMode.KeepPartialFiles;

    /// <summary>
    /// Folder last chosen on the direct download screen, so grabbing several apps in a
    /// row only requires picking a destination once. Independent of
    /// <see cref="AppsFolder"/>, which stays the managed location for queue downloads.
    /// </summary>
    public string? LastDirectDownloadFolder { get; set; }

    /// <summary>
    /// Where iTunes keeps its "Mobile Applications" folder, when it is not in the default
    /// place under Music. Only needed for the iTunes 12.6.5.3 download route, and only when
    /// the user has moved their iTunes library — the defaults are probed first either way.
    /// </summary>
    public string? ItunesLibraryFolder { get; set; }

    /// <summary>
    /// Folder last chosen on the "on the device" screen. Kept apart from
    /// <see cref="LastDirectDownloadFolder"/> because saving copies of installed apps and
    /// grabbing a fresh IPA are different errands that usually target different folders.
    /// </summary>
    public string? LastOnDeviceFolder { get; set; }

    /// <summary>
    /// Whether the "on the device" app list is shown as tiles rather than rows. Remembered
    /// because it is a preference about how the user likes to look at their apps, and having to
    /// set it again on every visit would make the tile mode not worth switching to.
    /// </summary>
    public bool OnDeviceTileView { get; set; }

    /// <summary>
    /// Tile edge, in device-independent pixels, for that tile mode. Clamped on load rather than
    /// trusted, so a hand-edited settings file cannot produce a grid of invisible or absurd tiles.
    /// </summary>
    public double OnDeviceTileSize { get; set; } = 132;

    /// <summary>
    /// The same tile-or-rows preference for the .ipa catalog page ("install from file").
    /// Stored separately from the on-device one: the two lists show different things — files
    /// on disk versus apps on a phone — and wanting icons for one does not mean wanting to
    /// lose the file names the other mode shows.
    /// </summary>
    public bool CatalogTileView { get; set; }

    /// <summary>Tile edge for the catalog page, with the same clamp-on-load contract.</summary>
    public double CatalogTileSize { get; set; } = 132;

    /// <summary>
    /// Thumbnail tile edge on the photos page, with the same clamp-on-load contract. Kept
    /// apart from the app-tile sizes: a camera roll is scanned by eye, so the size that
    /// suits picking one shot out of hundreds has nothing to do with the size that suits
    /// reading app names.
    /// </summary>
    public double PhotoTileSize { get; set; } = 130;

    /// <summary>
    /// Whether the photos page shows thumbnails as a grid rather than as rows. Remembered for
    /// the same reason the app pages remember theirs: which of the two views someone reads their
    /// camera roll in is a standing preference, and re-picking the grid on every visit made the
    /// grid not worth switching to.
    /// </summary>
    public bool PhotosGridView { get; set; }

    /// <summary>
    /// Whether the photo grid is broken into date bands.
    ///
    /// With bands on, tiles are also shaped like the pictures they show and rows are justified,
    /// the way a phone gallery lays out a roll. With them off the grid becomes a plain contact
    /// sheet of equal square tiles: no bands to break the flow, and every tile on the same
    /// column grid. The two go together because they answer one question — whether the grid is
    /// being read as a timeline or scanned as a sheet.
    /// </summary>
    public bool PhotosShowDates { get; set; } = true;

    /// <summary>
    /// How items are picked on the photos page. Stored per page rather than once for the
    /// whole app because the pages are used differently: a camera roll is skimmed and
    /// clicked through, whereas a list of apps to download is assembled deliberately and
    /// benefits from tick boxes that a misplaced click cannot clear.
    /// </summary>
    public TileSelectionMode PhotosSelectionMode { get; set; } = TileSelectionMode.Checkbox;

    /// <summary>How items are picked on the "on the device" page.</summary>
    public TileSelectionMode OnDeviceSelectionMode { get; set; } = TileSelectionMode.Checkbox;

    /// <summary>How items are picked on the .ipa catalog page.</summary>
    public TileSelectionMode CatalogSelectionMode { get; set; } = TileSelectionMode.Checkbox;

    /// <summary>
    /// Whether Ctrl-click selects on the photos page while the toolbar's select mode is off.
    ///
    /// Only meaningful in <see cref="TileSelectionMode.Click"/>. In that mode a click is two
    /// things at once — "show me this one" and "add this one to the batch" — and the toolbar's
    /// select button is what tells them apart. This is the escape hatch for the user who would
    /// rather hold a key than press a button first: with it on, Ctrl-click selects without
    /// entering select mode; with it off, the button is the only way, so no combination of
    /// modifiers can disturb a batch by accident.
    /// </summary>
    public bool PhotosCtrlSelects { get; set; } = true;

    /// <summary>The same for the "on the device" page.</summary>
    public bool OnDeviceCtrlSelects { get; set; } = true;

    /// <summary>The same for the .ipa catalog page.</summary>
    public bool CatalogCtrlSelects { get; set; } = true;

    /// <summary>Last folder scanned by "Export photos and videos from media" (drive, folder,
    /// or a mounted Android phone), reused so re-running the tool does not start from scratch.</summary>
    public string? LastMediaExportSource { get; set; }

    /// <summary>Last destination folder the media export tool copied into.</summary>
    public string? LastMediaExportDestination { get; set; }

    /// <summary>True lays copies out one sub-folder per source folder (DCIM, Download, ...);
    /// false drops everything found into a single destination folder.</summary>
    public bool MediaExportByFolder { get; set; } = true;

    /// <summary>Media export filter type: 0 = All, 1 = PhotosOnly, 2 = VideosOnly.</summary>
    public int MediaExportFilter { get; set; } = 0;

    /// <summary>Media export destination organization: 0 = ByCategory, 1 = ByFolder, 2 = ByDate, 3 = SingleFolder.</summary>
    public int MediaExportOrganization { get; set; } = 0;

    /// <summary>
    /// Files smaller than this (in KB) are treated as junk — app icons and thumbnail sidecars
    /// rather than real photos or videos — and left out of both the count and the copy.
    /// </summary>
    public int MediaExportJunkThresholdKb { get; set; } = 20;

    /// <summary>
    /// Preferred HEIC to JPEG conversion mode during photo export:
    /// 0 = Prompt, 1 = PostTransfer (recommended, phone can be disconnected), 2 = DuringTransfer, 3 = Disabled.
    /// </summary>
    public int HeicExportConversionMode { get; set; } = 0;

    /// <summary>
    /// Whether to delete original HEIC files after successful conversion during export.
    /// </summary>
    public bool HeicExportDeleteOriginals { get; set; } = true;

    /// <summary>
    /// JPEG quality for HEIC conversion (1-100, default 92).
    /// </summary>
    public int HeicConversionQuality { get; set; } = 92;

    /// <summary>
    /// Blur flagged photos inside the Photos gallery &amp; preview until explicitly revealed.
    /// Exporting to PC still copies the untouched original files.
    /// </summary>
    public bool BlurFlaggedPhotos { get; set; } = true;

    /// <summary>
    /// When true, copying photos from device to PC shows a side-by-side thumbnail comparison
    /// dialog when a destination file with the same name already exists.
    /// When false, duplicates are silently saved side by side with a numbered suffix.
    /// </summary>
    public bool PromptOnDuplicatePhoto { get; set; } = true;

    /// <summary>Display name chosen by the user for PC-to-PC data transfer.</summary>
    public string TransferDeviceName { get; set; } = string.Empty;

    /// <summary>Destination folder for files received via the Data Transfer tool.</summary>
    public string TransferDownloadFolder { get; set; } = string.Empty;

    /// <summary>When true, temporary relayed client-to-client files are deleted after recipient download.</summary>
    public bool AutoCleanupRelayedTransferFiles { get; set; } = true;

    /// <summary>
    /// Visual style of the quick radial tool switcher:
    /// "liquid" (default, compact wheel flowing out of the top-right tools button)
    /// or "gta" (fullscreen centered radial wheel).
    /// </summary>
    public string ToolWheelStyle { get; set; } = "liquid";

    /// <summary>
    /// Standalone Media Converter: last selected source folder or path.
    /// </summary>
    public string? LastMediaConverterSource { get; set; }

    /// <summary>
    /// Standalone Media Converter: last selected destination folder.
    /// </summary>
    public string? LastMediaConverterDestination { get; set; }

    /// <summary>
    /// Standalone Media Converter: active tab/mode index (0 = Photos, 1 = Video, 2 = LivePhotos, 3 = BatchFolder).
    /// </summary>
    public int MediaConverterTab { get; set; } = 0;

    /// <summary>
    /// App Store ids the signed-in Apple ID is known to own, learned from successful
    /// downloads. Persisted so the app picker can show ownership immediately on the
    /// next launch instead of paying an Apple round-trip per app.
    /// </summary>
    public List<long> OwnedAppIds { get; set; } = new();

    /// <summary>
    /// Apple ID the <see cref="OwnedAppIds"/> list belongs to. The cache is dropped
    /// when a different account signs in, so one account's licenses are never shown
    /// for another.
    /// </summary>
    public string? OwnedAppIdsAccount { get; set; }

    /// <summary>
    /// When true, routine background detail (device-poll tool invocations, thumbnail
    /// pipeline timings) is written to the log. Off by default: those lines repeat every
    /// few seconds and make the log unreadable when looking for a real problem.
    /// Turn on only when diagnosing an issue.
    /// </summary>
    public bool VerboseLogging { get; set; }

    /// <summary>
    /// Keeps routine device and battery polling out of the log. Enabled by default and
    /// stored separately from verbose diagnostics so the user's intent is explicit.
    /// Actual polling continues; only repetitive successful RUN/EXIT detail is hidden.
    /// </summary>
    public bool HideDevicePollingLogs { get; set; } = true;

    /// <summary>
    /// When true, devices are also looked for on the local network, so an iPhone that is
    /// not plugged in can be used over Wi-Fi.
    ///
    /// Off by default, and deliberately a setting rather than always-on. Looking on the
    /// network costs an extra discovery query every few seconds, and a device reached over
    /// Wi-Fi is markedly slower and less reliable for the bulk transfers this app does
    /// (installing an IPA, reading the camera roll) than the same device on a cable. It is
    /// also easy to be surprised by: with this on, a phone in another room can appear and
    /// be acted on. So it stays something the user turns on knowingly.
    /// </summary>
    public bool WifiDeviceConnection { get; set; }

    /// <summary>Destination used by the resumable IPSW downloader.</summary>
    public string? FirmwareFolder { get; set; }

    /// <summary>Parallel HTTP Range segments used for one IPSW (1-8).</summary>
    public int FirmwareDownloadThreads { get; set; } = 4;

    /// <summary>How often subscribed devices are checked for a new signed IPSW in hours.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int FirmwareCheckIntervalHours
    {
        get => Math.Max(1, (int)Math.Round(FirmwareCheckIntervalMinutes / 60.0));
        set
        {
            if (!FirmwareCheckIntervalIsMinutes)
            {
                FirmwareCheckIntervalMinutes = Math.Max(1, value) * 60;
            }
        }
    }

    /// <summary>Total minutes for the TSS check interval (supports sub-hour intervals, e.g. 15, 30 min).</summary>
    public int FirmwareCheckIntervalMinutes { get; set; } = 360;

    /// <summary>Whether the TSS check interval is set in minutes (true) or hours (false).</summary>
    public bool FirmwareCheckIntervalIsMinutes { get; set; } = false;

    /// <summary>Whether automatic background checking for new IPSW releases is enabled.</summary>
    public bool FirmwareAutoCheckEnabled { get; set; } = true;

    /// <summary>Whether downloaded IPSW hash is verified after download.</summary>
    public bool FirmwareVerifyHash { get; set; } = true;

    /// <summary>Whether firmware downloads are restricted to a scheduled time range (e.g. 00:00 - 06:00).</summary>
    public bool FirmwareScheduleEnabled { get; set; }

    /// <summary>Scheduled download window start hour (0..23).</summary>
    public int FirmwareScheduleStartHour { get; set; } = 0;

    /// <summary>Scheduled download window end hour (0..23).</summary>
    public int FirmwareScheduleEndHour { get; set; } = 6;

    /// <summary>Devices monitored for automatic firmware downloads.</summary>
    public List<IPAStudio.Core.Models.FirmwareSubscription> FirmwareSubscriptions { get; set; } = new();

    /// <summary>Whether firmware downloads should execute sequentially (one by one) rather than in parallel.</summary>
    public bool FirmwareDownloadSequential { get; set; } = false;

    /// <summary>Whether the firmware service automatically runs checks and downloads on app launch.</summary>
    public bool FirmwareAutoStartOnLaunch { get; set; } = false;

    /// <summary>Whether obsolete unsigned firmware versions are automatically pruned from the download folder.</summary>
    public bool FirmwareAutoDeleteObsolete { get; set; } = false;

    /// <summary>Whether the firmware history and errors popup automatically dismisses after a timeout.</summary>
    public bool FirmwareAutoDismissHistory { get; set; } = false;

    /// <summary>Whether unfinished (.part) firmware downloads are automatically resumed on app launch.</summary>
    public bool FirmwareAutoResumePending { get; set; } = true;

    /// <summary>Cache of known Apple IDs / iCloud accounts mapped by device UDID.</summary>
    public Dictionary<string, string> DeviceAppleIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When true, displays an animated push/toast notification whenever a task completes (install, download, export).
    /// Enabled by default.
    /// </summary>
    public bool TaskCompletionNotificationsEnabled { get; set; } = true;

    /// <summary>
    /// Automatically downloads new app updates in the background when found (installation still requires user click).
    /// </summary>
    public bool AutoDownloadUpdates { get; set; } = false;

    /// <summary>
    /// Automatically downloads and silently installs new app updates (restarting the app once
    /// no active operations are running). Enabled by default so future releases self-update.
    /// </summary>
    public bool AutoInstallUpdates { get; set; } = true;

    /// <summary>
    /// Continuous app inactivity window (in minutes) required before an auto-downloaded update
    /// is silently installed. Clamped to 1..240 minutes when evaluated.
    /// </summary>
    public int AutoUpdateIdleMinutes { get; set; } = 30;

    /// <summary>Last selected .p12 certificate path in the custom IPA signer.</summary>
    public string? LastSignerCertPath { get; set; }

    /// <summary>Last selected .mobileprovision profile path in the custom IPA signer.</summary>
    public string? LastSignerProvisionPath { get; set; }

    /// <summary>
    /// Color mode for the Windows taskbar progress indicator: "green" (default Windows system progress) or "amber" (warm accent progress).
    /// </summary>
    public string TaskbarProgressColorMode { get; set; } = "green";

    /// <summary>
    /// Last application version for which the "What's New" release notes modal was displayed.
    /// When the running version is newer than this value (or if this is empty on an update),
    /// the release notes popup is presented once at startup with a smooth entrance animation.
    /// </summary>
    public string? LastSeenReleaseNotesVersion { get; set; }

    /// <summary>
    /// Ordered list of 5 tool IDs pinned to the primary Home toolbar and Layer 1 of the Tool Wheel.
    /// Null/empty uses the default primary set (DirectDownload, Firmware, ICloud, MediaExport, DataTransfer).
    /// </summary>
    public List<string>? PinnedHomeTools { get; set; }
}

/// <summary>Loads and saves settings as JSON in the local app data folder.</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };
    private readonly ToolLocator _tools;
    private readonly object _ownedLock = new();
    private readonly object _fileLock = new();

    public AppSettings Current { get; private set; } = new();

    /// <summary>
    /// Raised after settings are saved, so an open page can pick up a change instead of
    /// showing the old behaviour until it is next opened. Added for the selection mode:
    /// changing it and returning to a page that still selected the old way would read as
    /// the setting not working.
    /// </summary>
    public event EventHandler? Changed;

    public SettingsService(ToolLocator tools)
    {
        _tools = tools;
    }

    public void Load()
    {
        AppSettings? loaded = null;
        var backupPath = _tools.SettingsFile + ".bak";
        var recoveredFromBackup = false;

        lock (_fileLock)
        {
            if (File.Exists(_tools.SettingsFile))
            {
                if (TryDeserializeFile(_tools.SettingsFile, out loaded))
                {
                    // Valid settings loaded cleanly.
                }
                else
                {
                    AppLog.Warn($"Settings: '{_tools.SettingsFile}' could not be parsed; attempting backup recovery.");
                    if (TryDeserializeFile(backupPath, out loaded))
                    {
                        recoveredFromBackup = true;
                        AppLog.Info("Settings: successfully recovered from backup file.");
                    }
                    else
                    {
                        try
                        {
                            var corruptPath = _tools.SettingsFile + ".corrupt";
                            File.Copy(_tools.SettingsFile, corruptPath, overwrite: true);
                        }
                        catch { /* best effort */ }
                    }
                }
            }
            else if (TryDeserializeFile(backupPath, out loaded))
            {
                recoveredFromBackup = true;
                AppLog.Info("Settings: primary file missing; recovered from backup file.");
            }

            Current = loaded ?? new AppSettings();
            Current.PeerDeviceId ??= string.Empty;
            Current.OwnPeerCode ??= string.Empty;
            Current.SavedRemotePeers ??= new List<SavedRemotePeer>();
            Current.TrustedRemoteControlPeers ??= new List<TrustedRemoteControlPeer>();
            if (recoveredFromBackup)
            {
                WriteFileAtomicLocked(JsonSerializer.Serialize(Current, JsonOptions), updateBackup: false);
            }
        }

        if (loaded is not null)
        {
            MigrateAppleAuthBackend();
        }
        Apply();
    }

    private static bool TryDeserializeFile(string path, out AppSettings? settings)
    {
        settings = null;
        try
        {
            if (!File.Exists(path)) return false;
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return false;
            settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return settings is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Moves installs that predate the SAP requirement onto the signed backend, once.
    /// Users can still turn it off afterwards; the revision marker means that choice is
    /// then respected instead of being overwritten on every start.
    /// </summary>
    private void MigrateAppleAuthBackend()
    {
        if (Current.AppleAuthBackendRevision >= AppleAuthBackendRevisionCurrent) return;

        Current.AppleAuthBackendRevision = AppleAuthBackendRevisionCurrent;
        if (!Current.UseBetaAppleAuthentication)
        {
            Current.UseBetaAppleAuthentication = true;
            AppLog.Info("Settings: switched Apple authentication to the SAP-signed backend "
                        + "(the previous one is no longer accepted by Apple).");
        }

        try { Save(); } catch { /* the in-memory switch still applies for this session */ }
    }

    /// <summary>Bump when a future change has to re-evaluate the auth backend again.</summary>
    private const int AppleAuthBackendRevisionCurrent = 1;

    public void Save()
    {
        lock (_fileLock)
        {
            _tools.EnsureFolders();
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            WriteFileAtomicLocked(json, updateBackup: true);
        }
        Apply();
    }

    private void WriteFileAtomicLocked(string json, bool updateBackup)
    {
        var targetPath = _tools.SettingsFile;
        var tempPath = targetPath + ".tmp";
        var backupPath = targetPath + ".bak";
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var bytes = new System.Text.UTF8Encoding(false).GetBytes(json);
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        if (updateBackup && File.Exists(targetPath))
        {
            try
            {
                // Only rotate a valid, non-empty primary file into .bak so we never overwrite
                // a good backup with a corrupt/empty primary.
                if (TryDeserializeFile(targetPath, out _))
                {
                    File.Copy(targetPath, backupPath, overwrite: true);
                }
            }
            catch { /* keep going with atomic replace */ }
        }

        File.Move(tempPath, targetPath, overwrite: true);
    }

    /// <summary>
    /// Exposes the current <see cref="InstallMode"/> so callers (e.g. QueueService)
    /// can read it without depending on the full settings file.
    /// </summary>
    public InstallMode InstallMode => Current.InstallMode;

    /// <summary>
    /// Exposes the current <see cref="ResumeMode"/> for the download pipeline, which
    /// consults it before deleting or reusing a partial archive.
    /// </summary>
    public ResumeMode ResumeMode => Current.ResumeMode;

    /// <summary>
    /// Exposes whether the opt-in accelerated install format is enabled.
    /// </summary>
    public bool FastInstallFormat => Current.FastInstallFormat;

    /// <summary>
    /// Binds the license cache to an account. Called after a successful sign-in;
    /// clears the cache when the account changed.
    /// </summary>
    public void BindOwnedCacheToAccount(string? accountEmail)
    {
        lock (_ownedLock)
        {
            if (string.Equals(Current.OwnedAppIdsAccount, accountEmail, StringComparison.OrdinalIgnoreCase))
                return;

            Current.OwnedAppIdsAccount = accountEmail;
            Current.OwnedAppIds.Clear();
        }
        TrySave();
    }

    /// <summary>True when a previous successful download proved this Apple ID owns the app.</summary>
    public bool IsKnownOwned(long appStoreId)
    {
        if (appStoreId <= 0) return false;
        lock (_ownedLock) return Current.OwnedAppIds.Contains(appStoreId);
    }

    /// <summary>
    /// Records that the signed-in Apple ID owns the app. Called after a successful
    /// download or purchase, so subsequent sessions skip the ownership round-trip.
    /// </summary>
    public void MarkOwned(long appStoreId)
    {
        if (appStoreId <= 0) return;

        lock (_ownedLock)
        {
            if (Current.OwnedAppIds.Contains(appStoreId)) return;
            Current.OwnedAppIds.Add(appStoreId);
        }
        TrySave();
    }

    /// <summary>True when the user has hidden this throughput finding.</summary>
    public bool IsThroughputFindingDismissed(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return false;
        lock (_ownedLock)
            return Current.DismissedThroughputFindings.Contains(kind, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Hides a throughput finding permanently.</summary>
    public void DismissThroughputFinding(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return;

        lock (_ownedLock)
        {
            if (Current.DismissedThroughputFindings.Contains(kind, StringComparer.OrdinalIgnoreCase))
                return;
            Current.DismissedThroughputFindings.Add(kind);
        }
        TrySave();
    }

    /// <summary>Folders a previous elevated run confirmed as excluded from Defender.</summary>
    public IReadOnlyCollection<string> GetVerifiedDefenderExclusions()
    {
        lock (_ownedLock)
            return Current.VerifiedDefenderExclusions.ToList();
    }

    /// <summary>Records folders whose Defender exclusion was confirmed while elevated.</summary>
    public void RememberDefenderExclusions(IEnumerable<string> folders)
    {
        var added = false;

        lock (_ownedLock)
        {
            foreach (var folder in folders.Where(f => !string.IsNullOrWhiteSpace(f)))
            {
                if (Current.VerifiedDefenderExclusions.Contains(folder, StringComparer.OrdinalIgnoreCase))
                    continue;
                Current.VerifiedDefenderExclusions.Add(folder);
                added = true;
            }
        }

        if (added) TrySave();
    }

    /// <summary>
    /// Saves without letting a settings-file problem break a download that already
    /// succeeded — the cache is an optimisation, not critical state.
    /// </summary>
    private void TrySave()
    {
        try { Save(); } catch { /* non-fatal */ }
    }

    /// <summary>Pushes settings into dependent services.</summary>
    private void Apply()
    {
        _tools.IpatoolVersion = Current.IpatoolVersion;
        _tools.UseBetaAppleAuthentication = Current.UseBetaAppleAuthentication;
        if (!string.IsNullOrWhiteSpace(Current.AppsFolder))
            _tools.AppsFolder = Current.AppsFolder;

        // Mirrored into DeviceTransport here, on both load and save, so device discovery
        // never has to read settings itself. Doing it in one place means the flag cannot
        // drift out of step with what was saved.
        DeviceTransport.WifiEnabled = Current.WifiDeviceConnection;

        // Successful background polls are logged at Debug. This gate is applied on startup
        // as well as Save so the checkbox keeps working after the app is restarted.
        AppLog.Verbose = Current.VerboseLogging && !Current.HideDevicePollingLogs;

        // Last, so a handler sees the mirrored values above already in place.
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
