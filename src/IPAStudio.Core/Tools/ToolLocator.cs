namespace IPAStudio.Core.Tools;

/// <summary>
/// Resolves paths to the bundled command-line tools (ipatool, ideviceinstaller,
/// anisette) and well-known application folders.
///
/// Layout (relative to the application base directory):
///   tools/windows_amd64_v2/ipatool.exe
///   tools/windows_amd64_v3/ipatool.exe, anisette.exe
///   tools/imobiledevice/ideviceinstaller.exe, idevice_id.exe, ideviceinfo.exe
/// </summary>
public sealed class ToolLocator
{
    private readonly string _baseDir;

    /// <summary>
    /// Fixed passphrase used to lock/unlock ipatool's local keychain file. ipatool
    /// requires this in non-interactive mode; using a constant lets every command
    /// (login, info, purchase, download) unlock the same keychain without ever
    /// prompting on a terminal (which deadlocks when stdin is redirected).
    /// </summary>
    public const string KeychainPassphrase = "ipastudio-local-keychain";
    public const string BetaKeychainPassphrase = "ipastudio-sap-beta-keychain";
    public string ActiveKeychainPassphrase =>
        UseBetaAppleAuthentication ? BetaKeychainPassphrase : KeychainPassphrase;

    /// <summary>Selected ipatool major version (2 or 3). Default is 2 (no iCloud requirement).</summary>
    public int IpatoolVersion { get; set; } = 2;

    /// <summary>
    /// Selects the opt-in SAP-signed Windows build. The standard executable remains untouched.
    /// </summary>
    public bool UseBetaAppleAuthentication { get; set; }

    public ToolLocator(string? baseDirectory = null)
    {
        _baseDir = baseDirectory ?? AppContext.BaseDirectory;
    }

    /// <summary>
    /// When set, tools are resolved from this folder instead of the default
    /// install location (used when Program Files is not writable and tools
    /// were auto-downloaded into LocalAppData).
    /// </summary>
    public string? ToolsRootOverride { get; set; }

    public string ToolsRoot => ToolsRootOverride ?? Path.Combine(_baseDir, "tools");

    public string StandardIpatoolPath => Path.Combine(
        ToolsRoot,
        IpatoolVersion == 3 ? "windows_amd64_v3" : "windows_amd64_v2",
        "ipatool.exe");

    public string BetaToolsFolder => Path.Combine(ToolsRoot, "windows_amd64_sap_beta");
    public string BetaIpatoolPath => Path.Combine(BetaToolsFolder, "ipatool.exe");

    /// <summary>The backend snapshot applied by SettingsService for auth and downloads.</summary>
    public string IpatoolPath => UseBetaAppleAuthentication ? BetaIpatoolPath : StandardIpatoolPath;

    public string AnisettePath => Path.Combine(ToolsRoot, "windows_amd64_v3", "anisette.exe");

    public string IdeviceInstallerPath => Path.Combine(ToolsRoot, "imobiledevice", "ideviceinstaller.exe");
    public string IdeviceIdPath => Path.Combine(ToolsRoot, "imobiledevice", "idevice_id.exe");
    public string IdeviceInfoPath => Path.Combine(ToolsRoot, "imobiledevice", "ideviceinfo.exe");

    /// <summary>Reads live IORegistry entries (used for battery health / cycle count).</summary>
    public string IdeviceDiagnosticsPath => Path.Combine(ToolsRoot, "imobiledevice", "idevicediagnostics.exe");

    /// <summary>Folder where downloaded IPA files are stored.</summary>
    public string AppsFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "IPAStudio", "Apps");

    /// <summary>Optional override for <see cref="DataFolder"/> (used by tests to avoid touching user profile).</summary>
    public string? DataFolderOverride { get; set; }

    /// <summary>Local application data folder (icon cache, catalog cache, settings).</summary>
    public string DataFolder => DataFolderOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IPAStudio");

    public string IconCacheFolder => Path.Combine(DataFolder, "icons");
    public string CatalogCacheFile => Path.Combine(DataFolder, "catalog-cache.json");

    /// <summary>
    /// ipatool-rs resolves its profile through HOME even on Windows. Give the BETA
    /// backend a writable, private profile instead of letting it fall back to the
    /// executable directory under Program Files or share the legacy keychain.
    /// </summary>
    public string BetaHomeFolder => Path.Combine(DataFolder, "ipatool-rs");
    public IReadOnlyDictionary<string, string>? IpatoolEnvironment =>
        UseBetaAppleAuthentication
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HOME"] = BetaHomeFolder,
                ["USERPROFILE"] = BetaHomeFolder,
            }
            : null;

    /// <summary>
    /// Artwork lifted out of local .ipa files, for the folders the user added on the
    /// install-from-file screen.
    ///
    /// Kept apart from <see cref="IconCacheFolder"/>, which holds store artwork fetched by URL
    /// and keyed by App Store id. These are keyed by archive path and timestamp instead, and
    /// go stale for an entirely different reason — the file on disk being replaced.
    /// </summary>
    public string LocalIpaIconCacheFolder => Path.Combine(DataFolder, "ipa-icons");

    /// <summary>
    /// Home-screen artwork already read from a device over SpringBoard, keyed by device and
    /// bundle identifier.
    ///
    /// Icons were previously fetched again for every app on every visit to the device list.
    /// Each one is a separate SpringBoard round trip, so a full phone paid a few hundred of
    /// them each time — the reason the list filled in slowly for apps that had been on screen
    /// a minute earlier. On disk the artwork survives both navigation and a restart.
    ///
    /// Kept apart from the other icon caches: those are store artwork keyed by App Store id
    /// and .ipa artwork keyed by archive path, and they go stale for different reasons.
    /// </summary>
    public string DeviceIconCacheFolder => Path.Combine(DataFolder, "device-icons");

    /// <summary>
    /// Folders the user named and added as IPA libraries ("Денис", "Рабочие"), so the
    /// install-from-file screen can offer them instead of a bare file picker.
    ///
    /// User data, not a cache: it holds names that exist nowhere else and must survive a
    /// cache clear, which is why it does not live beside the disposable files above.
    /// </summary>
    public string IpaCatalogsFile => Path.Combine(DataFolder, "ipa-catalogs.json");

    /// <summary>
    /// Photo thumbnails already fetched from a device, so returning to the library does not
    /// re-read them.
    ///
    /// Thumbnails were previously held in memory only, which meant every visit to an album
    /// paid the full cost again: each tile is a separate round trip over AFC, and that is
    /// what made the grid fill slowly even for photos seen a minute earlier. On disk they
    /// survive both navigation and a restart.
    ///
    /// Kept apart from the icon cache so "clear cache" can report and drop the two
    /// independently — a photo library produces far more files than the app icons do.
    /// </summary>
    public string PhotoThumbCacheFolder => Path.Combine(DataFolder, "photo-thumbs");

    /// <summary>
    /// Copies of the device Photos library database, one per device.
    ///
    /// The real album names come from /PhotoData/Photos.sqlite, which runs to hundreds of
    /// megabytes on a full library and has to be copied off the device before SQLite can
    /// read it. That copy used to be staged in the system temp folder under a random name,
    /// so a later run could not find it and every visit to the screen paid for the whole
    /// transfer again — minutes of waiting for names the app had already read once.
    ///
    /// Keeping it here means a later visit reads a local file instead. It stays a cache and
    /// never user data: dropping it only costs one more transfer, so "clear cache" reports
    /// and clears it like the rest.
    /// </summary>
    public string PhotoLibraryDbCacheFolder => Path.Combine(DataFolder, "photo-library-db");

    /// <summary>
    /// Apps the user added by hand from the download screen. Kept separate from the
    /// bundled list, which is an embedded resource and therefore not writable, and from
    /// the metadata cache, which is disposable — this file is user data and must survive
    /// a cache rebuild.
    /// </summary>
    public string UserCatalogFile => Path.Combine(DataFolder, "user-apps.json");
    public string SettingsFile => Path.Combine(DataFolder, "settings.json");

    /// <summary>
    /// Exact sizes measured from finished downloads, keyed by App Store id.
    ///
    /// Apple's public catalog has no entry at all for delisted apps (VK's, for example),
    /// and for those downloads Apple also omits Content-Length, so ipatool prints no total
    /// either — leaving the transfer with no size and a bar that cannot fill. Once such an
    /// app has been fetched once its exact size is known, so every later download of it
    /// shows a real total. Kept out of catalog-cache.json because a metadata refresh
    /// rewrites that file wholesale.
    /// </summary>
    public string LearnedSizesFile => Path.Combine(DataFolder, "learned-sizes.json");

    /// <summary>
    /// Scratch area under the system temp folder. Photo-library database copies are
    /// staged here (a few hundred MB each on a large library). They are deleted after
    /// use, but a crash — or SQLite still holding the file — leaves them behind, so
    /// "clear cache" sweeps this directory as well.
    /// </summary>
    public string TempFolder => SharedTempFolder;

    /// <summary>
    /// The same scratch folder, reachable without a ToolLocator instance. Exists so code that
    /// is not handed one — the updater, which only gets an HttpClient — can still write into
    /// the swept directory instead of the temp root, where its files would never be cleaned.
    /// </summary>
    public static string SharedTempFolder => Path.Combine(Path.GetTempPath(), "IPAStudio");

    public void EnsureFolders()
    {
        Directory.CreateDirectory(AppsFolder);
        Directory.CreateDirectory(DataFolder);
        Directory.CreateDirectory(IconCacheFolder);
        if (UseBetaAppleAuthentication)
            Directory.CreateDirectory(BetaHomeFolder);
    }

    /// <summary>Verifies that the required tool binaries exist; returns missing paths.</summary>
    public IReadOnlyList<string> ValidateTools()
    {
        var required = GetRequiredToolPaths(ToolsRoot);
        return required.Where(p => !File.Exists(p)).ToList();
    }

    /// <summary>
    /// Verifies that the required tool binaries exist and are non-empty; returns missing/empty paths.
    /// Used by setup/repair checks to catch truncated 0-byte files.
    /// </summary>
    public IReadOnlyList<string> ValidateToolsNonEmpty()
        => GetRequiredToolPaths(ToolsRoot).Where(p => !IsNonEmptyFile(p)).ToList();

    /// <summary>
    /// Automatically switches <see cref="ToolsRootOverride"/> to <c>DataFolder\tools</c>
    /// when the bundled <c>baseDir\tools</c> folder is incomplete and the writable fallback
    /// folder has strictly fewer missing/empty binaries. Never shadows a complete bundled folder.
    /// </summary>
    public void TryUseFallbackToolsRoot()
    {
        var bundledRoot = Path.Combine(_baseDir, "tools");
        var fallbackRoot = Path.Combine(DataFolder, "tools");

        // Do not override a custom caller-supplied root.
        if (ToolsRootOverride is not null
            && !string.Equals(Path.GetFullPath(ToolsRootOverride), Path.GetFullPath(fallbackRoot), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var bundledMissing = GetRequiredToolPaths(bundledRoot).Count(p => !IsNonEmptyFile(p));
        if (bundledMissing == 0)
        {
            ToolsRootOverride = null;
            return;
        }

        if (!Directory.Exists(fallbackRoot)
            || string.Equals(Path.GetFullPath(bundledRoot), Path.GetFullPath(fallbackRoot), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var fallbackMissing = GetRequiredToolPaths(fallbackRoot).Count(p => !IsNonEmptyFile(p));
        if (fallbackMissing < bundledMissing)
            ToolsRootOverride = fallbackRoot;
    }

    private List<string> GetRequiredToolPaths(string root)
    {
        var ipatoolPath = UseBetaAppleAuthentication
            ? Path.Combine(root, "windows_amd64_sap_beta", "ipatool.exe")
            : Path.Combine(root, IpatoolVersion == 3 ? "windows_amd64_v3" : "windows_amd64_v2", "ipatool.exe");

        var required = new List<string>
        {
            ipatoolPath,
            Path.Combine(root, "imobiledevice", "ideviceinstaller.exe"),
            Path.Combine(root, "imobiledevice", "idevice_id.exe"),
            Path.Combine(root, "imobiledevice", "ideviceinfo.exe"),
            // Reads battery capacity and cycle count. Its absence used to go unnoticed
            // here, which reported the tool set as complete — so the repair step that
            // re-extracts it never ran, and the battery row stayed "unavailable" forever
            // on installs that predate it being shipped.
            Path.Combine(root, "imobiledevice", "idevicediagnostics.exe"),
        };
        // ipatool v3 spawns anisette.exe from the same directory; it is mandatory.
        if (!UseBetaAppleAuthentication && IpatoolVersion == 3)
            required.Add(Path.Combine(root, "windows_amd64_v3", "anisette.exe"));
        return required;
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the directory that ipatool expects to find its side-by-side helpers
    /// (e.g. anisette.exe) in — always the folder that contains ipatool.exe.
    /// Pass this as the working directory when launching ipatool.
    /// </summary>
    public string IpatoolWorkingDirectory =>
        Path.GetDirectoryName(IpatoolPath) ?? AppContext.BaseDirectory;
}
