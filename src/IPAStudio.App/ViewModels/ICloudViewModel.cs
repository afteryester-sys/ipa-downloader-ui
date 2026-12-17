using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Services.ICloud;
using IPAStudio.Core.Tools;
using Microsoft.Win32;

namespace IPAStudio.App.ViewModels;

/// <summary>Selectable wrapper around an iCloud photo.</summary>
public sealed partial class ICloudAssetViewModel : ObservableObject
{
    public ICloudAssetViewModel(ICloudAsset asset) => Item = asset;

    public ICloudAsset Item { get; }

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>
    /// The grid preview. Fetched through the signed-in http client rather than bound
    /// straight to the CloudKit url: that url is only served to a caller carrying the
    /// session cookies, so letting the image control fetch it yields a 401 and an empty
    /// tile.
    /// </summary>
    [ObservableProperty]
    private BitmapImage? _preview;

    /// <summary>
    /// Set once a preview has been requested, successfully or not, so a photo iCloud will
    /// not serve a preview for is not retried on every pass.
    /// </summary>
    public bool PreviewAttempted { get; set; }
}

/// <summary>
/// Single isolated iCloud account tab: owns its own <see cref="ICloudService"/>, auth state,
/// library lists, and an independent pause/resume/offline-resilient photo download queue.
/// </summary>
public sealed partial class ICloudAccountTabViewModel : ObservableObject, IDisposable
{
    private readonly ICloudService _icloud;
    private readonly bool _ownsService;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _downloadCts;

    private List<ICloudAsset> _downloadQueue = new();
    private string _downloadFolder = "";
    private string? _downloadAlbumName;
    private int _downloadIndex;
    private int _downloadDone;
    private int _downloadFailed;

    public ICloudAccountTabViewModel(ICloudService icloud, bool ownsService)
    {
        _icloud = icloud;
        _ownsService = ownsService;
    }

    public string TabTitle => !string.IsNullOrWhiteSpace(AccountName)
        ? AccountName
        : (!string.IsNullOrWhiteSpace(AppleId) ? AppleId : Loc.Get("L.ICloud.NewAccountTab"));

    // ── sign-in state ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabTitle))]
    private string _appleId = "";

    [ObservableProperty]
    private string _password = "";

    [ObservableProperty]
    private string _twoFactorCode = "";

    [ObservableProperty]
    private bool _needsTwoFactorCode;

    [ObservableProperty]
    private string _twoFactorDeliveryText = "";

    [ObservableProperty]
    private bool _canSendSms;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabTitle))]
    private bool _isSignedIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabTitle))]
    private string _accountName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIndeterminateProgress))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusText))]
    private string _statusText = "";

    public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

    [ObservableProperty]
    private bool _hasError;

    // ── download queue state (pause / resume / offline auto-retry) ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadControls))]
    [NotifyPropertyChangedFor(nameof(ShowIndeterminateProgress))]
    [NotifyCanExecuteChangedFor(nameof(PauseDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadPhotosCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadAlbumCommand))]
    private bool _isDownloadingPhotos;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadControls))]
    [NotifyPropertyChangedFor(nameof(CanPauseDownload))]
    [NotifyPropertyChangedFor(nameof(CanResumeDownload))]
    [NotifyCanExecuteChangedFor(nameof(PauseDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadPhotosCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadAlbumCommand))]
    private bool _isDownloadPaused;

    [ObservableProperty]
    private bool _isWaitingForNetwork;

    [ObservableProperty]
    private double _downloadProgress;

    [ObservableProperty]
    private string _downloadCounterText = "";

    public bool ShowDownloadControls => IsDownloadingPhotos || IsDownloadPaused;
    public bool ShowIndeterminateProgress => IsBusy && !IsDownloadingPhotos;
    public bool CanPauseDownload => IsDownloadingPhotos && !IsDownloadPaused;
    public bool CanResumeDownload => IsDownloadPaused && _downloadQueue.Count > 0;
    private bool CanCancelDownload() => IsDownloadingPhotos || IsDownloadPaused;

    // ── data ──

    public ObservableCollection<ICloudContact> Contacts { get; } = new();
    public ObservableCollection<ICloudAssetViewModel> Photos { get; } = new();
    public ObservableCollection<ICloudNote> Notes { get; } = new();
    public ObservableCollection<ICloudAlbum> Albums { get; } = new();

    [ObservableProperty]
    private ICloudAlbum? _selectedAlbum;

    [ObservableProperty]
    private ICloudNote? _openNote;

    /// <summary>0 = contacts, 1 = photos, 2 = notes. Drives which list is loaded.</summary>
    [ObservableProperty]
    private int _selectedTab;

    public int SelectedPhotoCount => Photos.Count(p => p.IsSelected);

    public async Task TryResumeAsync()
    {
        if (IsSignedIn || IsBusy) return;

        if (_icloud.IsSignedIn)
        {
            IsBusy = true;
            HasError = false;
            try
            {
                await AfterSignInAsync().ConfigureAwait(true);
            }
            finally
            {
                IsBusy = false;
            }
            return;
        }

        if (!_icloud.HasSavedSession) return;

        var savedAccount = _icloud.SavedAccountName;
        IsBusy = true;
        StatusText = Loc.Get("L.ICloud.Resuming");
        HasError = false;
        try
        {
            if (await _icloud.TryRestoreSessionAsync().ConfigureAwait(true))
            {
                await AfterSignInAsync().ConfigureAwait(true);
                return;
            }
            PrepareExpiredSessionNotice(savedAccount);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud resume failed: {ex.Message}");
            PrepareExpiredSessionNotice(savedAccount);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void PrepareExpiredSessionNotice(string? savedAccount)
    {
        if (string.IsNullOrWhiteSpace(AppleId) && !string.IsNullOrWhiteSpace(savedAccount))
        {
            AppleId = savedAccount;
        }
        HasError = false;
        StatusText = Loc.Get("L.ICloud.SessionExpired");
    }

    public void PrepareAfterDecliningResume()
    {
        _icloud.ResetInMemorySession();
        HasError = false;
        StatusText = "";
        AppleId = "";
        Password = "";
    }

    private bool CanSignIn() => !IsBusy && !string.IsNullOrWhiteSpace(AppleId) && Password.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignIn()
    {
        IsBusy = true;
        HasError = false;
        StatusText = Loc.Get("L.ICloud.SigningIn");

        try
        {
            var result = await _icloud.SignInAsync(AppleId.Trim(), Password).ConfigureAwait(true);
            await HandleSignInResultAsync(result).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud sign-in failed: {ex.Message}");
            Fail(Loc.Get("L.ICloud.SignInFailed"));
        }
        finally
        {
            Password = "";
            IsBusy = false;
        }
    }

    private bool CanSubmitCode() => !IsBusy && TwoFactorCode.Trim().Length >= 6;

    [RelayCommand(CanExecute = nameof(CanSubmitCode))]
    private async Task SubmitCode()
    {
        IsBusy = true;
        HasError = false;
        StatusText = Loc.Get("L.ICloud.VerifyingCode");

        try
        {
            var result = await _icloud.SubmitTwoFactorCodeAsync(TwoFactorCode).ConfigureAwait(true);
            if (result == ICloudSignInResult.InvalidCredentials)
            {
                Fail(Loc.Get("L.ICloud.BadCode"));
                TwoFactorCode = "";
                return;
            }
            await HandleSignInResultAsync(result).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud 2FA failed: {ex.Message}");
            Fail(Loc.Get("L.ICloud.SignInFailed"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task HandleSignInResultAsync(ICloudSignInResult result)
    {
        switch (result)
        {
            case ICloudSignInResult.Success:
                NeedsTwoFactorCode = false;
                TwoFactorCode = "";
                await AfterSignInAsync().ConfigureAwait(true);
                break;

            case ICloudSignInResult.NeedsTwoFactorCode:
                NeedsTwoFactorCode = true;
                HasError = false;
                TwoFactorDeliveryText = DescribeCodeDelivery();
                CanSendSms = _icloud.CanSendTwoFactorSms && _icloud.TwoFactorDelivery == "device";
                StatusText = Loc.Get("L.ICloud.EnterCode");
                break;

            case ICloudSignInResult.InvalidCredentials:
                Fail(Loc.Get("L.ICloud.BadCredentials"));
                break;

            default:
                Fail(Loc.Get("L.ICloud.SignInFailed"));
                break;
        }
    }

    private string DescribeCodeDelivery() => _icloud.TwoFactorDelivery switch
    {
        "sms" when _icloud.TwoFactorPhoneNumber is { Length: > 0 } number
            => Loc.Format("L.ICloud.CodeSentSms", number),
        "voice" when _icloud.TwoFactorPhoneNumber is { Length: > 0 } number
            => Loc.Format("L.ICloud.CodeSentCall", number),
        "sms" or "voice" => Loc.Get("L.ICloud.CodeSentPhone"),
        _ => Loc.Get("L.ICloud.CodeSentDevice"),
    };

    [RelayCommand]
    private Task ResendCode() => RequestCodeAsync(preferSms: false);

    [RelayCommand]
    private Task SendCodeBySms() => RequestCodeAsync(preferSms: true);

    private async Task RequestCodeAsync(bool preferSms)
    {
        if (IsBusy) return;

        IsBusy = true;
        HasError = false;
        StatusText = Loc.Get(preferSms ? "L.ICloud.SendingSms" : "L.ICloud.SendingCode");
        try
        {
            var sent = await _icloud.ResendTwoFactorCodeAsync(preferSms).ConfigureAwait(true);
            TwoFactorCode = "";
            TwoFactorDeliveryText = DescribeCodeDelivery();
            CanSendSms = _icloud.CanSendTwoFactorSms && _icloud.TwoFactorDelivery == "device";

            if (sent) StatusText = Loc.Get("L.ICloud.CodeResent");
            else Fail(Loc.Get("L.ICloud.CodeResendFailed"));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud 2FA resend failed: {ex.Message}");
            Fail(Loc.Get("L.ICloud.CodeResendFailed"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AfterSignInAsync()
    {
        IsSignedIn = true;
        NeedsTwoFactorCode = false;
        HasError = false;
        AccountName = _icloud.AccountName ?? AppleId;
        StatusText = "";
        await LoadCurrentTabAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public void SignOut()
    {
        CancelDownload();
        _cts?.Cancel();
        _icloud.SignOut();

        IsSignedIn = false;
        NeedsTwoFactorCode = false;
        TwoFactorDeliveryText = "";
        CanSendSms = false;
        AccountName = "";
        Password = "";
        TwoFactorCode = "";
        StatusText = "";
        HasError = false;
        Contacts.Clear();
        Photos.Clear();
        Notes.Clear();
        Albums.Clear();
        _reloadOnAlbumChange = false;
        SelectedAlbum = null;
        _reloadOnAlbumChange = true;
        OpenNote = null;
    }

    partial void OnSelectedTabChanged(int value) => _ = LoadCurrentTabAsync();

    [RelayCommand]
    private void SetSection(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
        {
            SelectedTab = idx;
        }
    }

    [RelayCommand]
    private async Task Refresh() => await LoadCurrentTabAsync();

    private async Task LoadCurrentTabAsync()
    {
        if (!IsSignedIn || IsBusy) return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsBusy = true;
        HasError = false;
        StatusText = Loc.Get("L.ICloud.Loading");

        try
        {
            switch (SelectedTab)
            {
                case 0:
                    var contacts = await _icloud.GetContactsAsync(ct).ConfigureAwait(true);
                    Contacts.Clear();
                    foreach (var c in contacts) Contacts.Add(c);
                    StatusText = contacts.Count == 0
                        ? Loc.Get("L.ICloud.NoContacts")
                        : Loc.Format("L.ICloud.ContactCount", contacts.Count);
                    break;

                case 1:
                    if (Albums.Count == 0)
                    {
                        var albums = await _icloud.GetAlbumsAsync(ct).ConfigureAwait(true);
                        foreach (var a in albums) Albums.Add(a);
                    }

                    if (SelectedAlbum is null)
                    {
                        _reloadOnAlbumChange = false;
                        SelectedAlbum = Albums.FirstOrDefault();
                        _reloadOnAlbumChange = true;
                    }

                    await LoadPhotosAsync(SelectedAlbum, ct).ConfigureAwait(true);
                    break;

                default:
                    var notes = await _icloud.GetNotesAsync(ct).ConfigureAwait(true);
                    OpenNote = null;
                    Notes.Clear();
                    foreach (var n in notes) Notes.Add(n);
                    StatusText = notes.Count == 0
                        ? Loc.Get("L.ICloud.NoNotes")
                        : Loc.Format("L.ICloud.NoteCount", notes.Count);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Switching tabs quickly: the newer load owns the status text.
        }
        catch (ICloudRequestException ex)
        {
            AppLog.Warn($"iCloud load failed: {ex.Message}");
            Fail(ex.StatusCode is 401 or 421
                ? Loc.Get("L.ICloud.SessionExpired")
                : Loc.Format("L.ICloud.LoadFailedCode", ex.StatusCode));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud load failed: {ex.Message}");
            Fail(Loc.Get("L.ICloud.LoadFailed"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool _reloadOnAlbumChange = true;

    partial void OnSelectedAlbumChanged(ICloudAlbum? value)
    {
        DownloadAlbumCommand.NotifyCanExecuteChanged();
        if (_reloadOnAlbumChange) _ = LoadCurrentTabAsync();
    }

    private async Task LoadPhotosAsync(ICloudAlbum? album, CancellationToken ct)
    {
        var photos = album is null
            ? await _icloud.GetPhotosAsync(ct: ct).ConfigureAwait(true)
            : await _icloud.GetAlbumAssetsAsync(album, ct: ct).ConfigureAwait(true);

        Photos.Clear();
        foreach (var p in photos) Photos.Add(new ICloudAssetViewModel(p));
        OnPropertyChanged(nameof(SelectedPhotoCount));
        DownloadPhotosCommand.NotifyCanExecuteChanged();

        StatusText = photos.Count == 0
            ? Loc.Get("L.ICloud.NoPhotos")
            : Loc.Format("L.ICloud.PhotoCount", photos.Count);

        _ = LoadPreviewsAsync(Photos.ToList(), ct);
    }

    private async Task LoadPreviewsAsync(List<ICloudAssetViewModel> rows, CancellationToken ct)
    {
        const int Parallelism = 6;
        using var gate = new SemaphoreSlim(Parallelism);
        var loaded = 0;

        try
        {
            var tasks = rows.Select(async row =>
            {
                if (row.PreviewAttempted) return;
                if (row.Item.ThumbnailUrl is null && row.Item.PreviewUrl is null) return;
                row.PreviewAttempted = true;

                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var bytes = await _icloud.GetThumbnailAsync(row.Item, ct).ConfigureAwait(false);
                    if (bytes is null || bytes.Length == 0) return;

                    var image = DecodePreview(bytes);
                    if (image is null) return;

                    image.Freeze();
                    Interlocked.Increment(ref loaded);

                    await App.Current.Dispatcher.InvokeAsync(() => row.Preview = image);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(true);
            AppLog.Info($"icloud: {loaded} of {rows.Count} previews loaded");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"icloud: preview loading stopped ({ex.Message})");
        }
    }

    private static BitmapImage? DecodePreview(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.DecodePixelWidth = 160;
            image.StreamSource = stream;
            image.EndInit();
            return image;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"icloud: could not decode a preview ({ex.Message})");
            return null;
        }
    }

    [RelayCommand]
    private async Task OpenNoteBody(ICloudNote? note)
    {
        if (note is null) return;

        OpenNote = note;
        if (note.Body is not null) return;

        try
        {
            var body = await _icloud.GetNoteBodyAsync(note, _cts?.Token ?? default)
                .ConfigureAwait(true);

            note.Body = body ?? "";
            OnPropertyChanged(nameof(OpenNote));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"icloud: could not open the note ({ex.Message})");
            note.Body = Loc.Get("L.ICloud.NoteBodyFailed");
            OnPropertyChanged(nameof(OpenNote));
        }
    }

    [RelayCommand]
    private void CloseNote() => OpenNote = null;

    private bool CanExportContacts() => Contacts.Count > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanExportContacts))]
    private async Task ExportContacts()
    {
        var dialog = new SaveFileDialog
        {
            Title = Loc.Get("L.ICloud.ExportContacts"),
            FileName = "icloud-contacts",
            Filter = Loc.Get("L.ICloud.ContactsFilter"),
            DefaultExt = "vcf",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var isCsv = dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                        || (dialog.FilterIndex == 2 && !dialog.FileName.EndsWith(".vcf", StringComparison.OrdinalIgnoreCase));

            if (isCsv)
                await ICloudService.ExportContactsCsvAsync(Contacts, dialog.FileName).ConfigureAwait(true);
            else
                await ICloudService.ExportContactsVCardAsync(Contacts, dialog.FileName).ConfigureAwait(true);

            HasError = false;
            StatusText = Loc.Format("L.ICloud.ContactsExported", Contacts.Count);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud contact export failed: {ex.Message}");
            Fail(Loc.Get("L.ICloud.ExportFailed"));
        }
    }

    [RelayCommand]
    private void ToggleSelectAllPhotos()
    {
        var selectAll = SelectedPhotoCount < Photos.Count;
        foreach (var p in Photos) p.IsSelected = selectAll;
        OnPropertyChanged(nameof(SelectedPhotoCount));
        DownloadPhotosCommand.NotifyCanExecuteChanged();
    }

    public void OnPhotoSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedPhotoCount));
        DownloadPhotosCommand.NotifyCanExecuteChanged();
    }

    private bool CanDownloadPhotos() => SelectedPhotoCount > 0 && !IsBusy && !IsDownloadingPhotos && !IsDownloadPaused;

    [RelayCommand(CanExecute = nameof(CanDownloadPhotos))]
    private async Task DownloadPhotos()
    {
        var dialog = new OpenFolderDialog { Title = Loc.Get("L.ICloud.PickDownloadFolder") };
        if (dialog.ShowDialog() != true) return;

        var selected = Photos.Where(p => p.IsSelected).Select(p => p.Item).ToList();
        await StartDownloadQueueAsync(selected, dialog.FolderName, albumName: null).ConfigureAwait(true);
    }

    private bool CanDownloadAlbum() => SelectedAlbum is not null && !IsBusy && !IsDownloadingPhotos && !IsDownloadPaused;

    [RelayCommand(CanExecute = nameof(CanDownloadAlbum))]
    private async Task DownloadAlbum()
    {
        var album = SelectedAlbum;
        if (album is null) return;

        var dialog = new OpenFolderDialog { Title = Loc.Get("L.ICloud.PickDownloadFolder") };
        if (dialog.ShowDialog() != true) return;

        var folder = album.IsAllPhotos
            ? dialog.FolderName
            : Path.Combine(dialog.FolderName, SafeFolderName(album.Name));

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var listCt = _cts.Token;

        IsBusy = true;
        HasError = false;
        StatusText = Loc.Get("L.Loading");

        IReadOnlyList<ICloudAsset> assets;
        try
        {
            assets = await _icloud.GetAlbumAssetsAsync(album, ct: listCt).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            IsBusy = false;
            return;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud album listing failed: {ex.Message}");
            IsBusy = false;
            Fail(Loc.Get("L.ICloud.DownloadFailed"));
            return;
        }

        if (assets.Count == 0)
        {
            IsBusy = false;
            Fail(Loc.Format("L.ICloud.AlbumEmpty", album.Name));
            return;
        }

        IsBusy = false;
        await StartDownloadQueueAsync(assets, folder, album.Name).ConfigureAwait(true);
    }

    private async Task StartDownloadQueueAsync(IReadOnlyList<ICloudAsset> assets, string folder, string? albumName)
    {
        _downloadCts?.Cancel();
        _downloadQueue = assets.ToList();
        _downloadFolder = folder;
        _downloadAlbumName = albumName;
        _downloadIndex = 0;
        _downloadDone = 0;
        _downloadFailed = 0;
        IsDownloadPaused = false;
        IsWaitingForNetwork = false;
        DownloadProgress = 0;
        UpdateDownloadCounter();

        await RunDownloadQueueAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanPauseDownload))]
    private void PauseDownload()
    {
        if (!IsDownloadingPhotos || IsDownloadPaused) return;
        IsDownloadPaused = true;
        IsWaitingForNetwork = false;
        _downloadCts?.Cancel();
        StatusText = Loc.Format("L.ICloud.DownloadPaused", _downloadDone, _downloadQueue.Count);
    }

    [RelayCommand(CanExecute = nameof(CanResumeDownload))]
    private async Task ResumeDownload()
    {
        if (!IsDownloadPaused || _downloadQueue.Count == 0) return;
        IsDownloadPaused = false;
        HasError = false;
        await RunDownloadQueueAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    private void CancelDownload()
    {
        IsDownloadPaused = false;
        IsWaitingForNetwork = false;
        _downloadCts?.Cancel();
        var done = _downloadDone;
        _downloadQueue.Clear();
        _downloadIndex = 0;
        IsDownloadingPhotos = false;
        DownloadProgress = 0;
        DownloadCounterText = "";
        if (done > 0)
        {
            StatusText = Loc.Format("L.ICloud.Downloaded", done);
        }
    }

    private void UpdateDownloadCounter()
    {
        var total = _downloadQueue.Count;
        var completed = _downloadDone + _downloadFailed;
        DownloadCounterText = total > 0 ? $"{completed} / {total}" : "";
        DownloadProgress = total > 0 ? Math.Clamp(100.0 * completed / total, 0, 100) : 0;
    }

    private async Task RunDownloadQueueAsync()
    {
        if (_downloadQueue.Count == 0) return;

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        IsDownloadingPhotos = true;
        IsBusy = true;
        HasError = false;

        try
        {
            Directory.CreateDirectory(_downloadFolder);

            while (_downloadIndex < _downloadQueue.Count)
            {
                ct.ThrowIfCancellationRequested();

                // Wait for internet if connection dropped before starting the next file
                if (!NetworkInterface.GetIsNetworkAvailable())
                {
                    await WaitForNetworkAsync(ct).ConfigureAwait(true);
                }

                var asset = _downloadQueue[_downloadIndex];
                StatusText = _downloadAlbumName is null
                    ? Loc.Format("L.ICloud.Downloading", _downloadIndex + 1, _downloadQueue.Count)
                    : Loc.Format("L.ICloud.DownloadingAlbum", _downloadAlbumName, _downloadIndex + 1, _downloadQueue.Count);

                try
                {
                    var path = await _icloud.DownloadAssetAsync(asset, _downloadFolder, ct).ConfigureAwait(true);
                    if (path is null) _downloadFailed++;
                    else _downloadDone++;

                    _downloadIndex++;
                    UpdateDownloadCounter();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    // Check if internet actually dropped; if so, wait for recovery and retry this same asset!
                    var reachable = await _icloud.IsNetworkReachableAsync(ct).ConfigureAwait(true);
                    if (!reachable)
                    {
                        AppLog.Warn($"iCloud: network lost during download ({ex.Message}), waiting to auto-resume...");
                        await WaitForNetworkAsync(ct).ConfigureAwait(true);
                        continue;
                    }

                    AppLog.Warn($"iCloud asset download failed ({asset.FileName}): {ex.Message}");
                    _downloadFailed++;
                    _downloadIndex++;
                    UpdateDownloadCounter();
                }
            }

            StatusText = _downloadFailed == 0
                ? Loc.Format("L.ICloud.Downloaded", _downloadDone)
                : Loc.Format("L.ICloud.DownloadedWithErrors", _downloadDone, _downloadFailed);
            HasError = _downloadFailed > 0;
            _downloadQueue.Clear();
            DownloadProgress = 100;
        }
        catch (OperationCanceledException)
        {
            if (IsDownloadPaused)
            {
                StatusText = Loc.Format("L.ICloud.DownloadPaused", _downloadDone, _downloadQueue.Count);
            }
            else
            {
                StatusText = Loc.Format("L.ICloud.Downloaded", _downloadDone);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud download failed: {ex.Message}");
            Fail(Loc.Get("L.ICloud.DownloadFailed"));
        }
        finally
        {
            IsWaitingForNetwork = false;
            IsDownloadingPhotos = false;
            IsBusy = false;
        }
    }

    private async Task WaitForNetworkAsync(CancellationToken ct)
    {
        IsWaitingForNetwork = true;
        HasError = false;
        StatusText = Loc.Format("L.ICloud.WaitingNetwork", _downloadDone, _downloadQueue.Count);

        while (!ct.IsCancellationRequested)
        {
            if (await _icloud.IsNetworkReachableAsync(ct).ConfigureAwait(true))
            {
                IsWaitingForNetwork = false;
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(true);
        }
    }

    private static string SafeFolderName(string name)
    {
        var cleaned = string.Concat(name.Select(
            c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        cleaned = cleaned.TrimEnd('.');
        return cleaned.Length == 0 ? "album" : cleaned;
    }

    private void Fail(string message)
    {
        HasError = true;
        StatusText = message;
    }

    partial void OnAppleIdChanged(string value) => SignInCommand.NotifyCanExecuteChanged();
    partial void OnPasswordChanged(string value) => SignInCommand.NotifyCanExecuteChanged();
    partial void OnTwoFactorCodeChanged(string value) => SubmitCodeCommand.NotifyCanExecuteChanged();

    partial void OnIsBusyChanged(bool value)
    {
        SignInCommand.NotifyCanExecuteChanged();
        SubmitCodeCommand.NotifyCanExecuteChanged();
        ExportContactsCommand.NotifyCanExecuteChanged();
        DownloadPhotosCommand.NotifyCanExecuteChanged();
        DownloadAlbumCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        if (_ownsService)
        {
            _icloud.Dispose();
        }
    }
}

/// <summary>
/// Multi-session iCloud coordinator: prompts to resume an existing saved session on entry,
/// hosts multiple parallel iCloud account tabs (so photo downloads continue uninterrupted while
/// signing into another account), and manages tab switching.
/// </summary>
public sealed partial class ICloudViewModel : ObservableObject, IPageAware
{
    private readonly ICloudService _primaryService;
    private readonly ToolLocator _tools;
    private readonly AuthService? _auth;
    private INavigator? _navigator;

    public ObservableCollection<ICloudAccountTabViewModel> Tabs { get; } = new();

    [ObservableProperty]
    private ICloudAccountTabViewModel? _activeTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAccountTabs))]
    private bool _showResumePrompt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAccountTabs))]
    private bool _isCheckingSavedSession;

    [ObservableProperty]
    private string _savedSessionAccount = "";

    public bool CanCloseTabs => Tabs.Count > 1;
    public bool ShowAccountTabs => !ShowResumePrompt && !IsCheckingSavedSession && (Tabs.Count > 1 || Tabs.Any(t => t.IsSignedIn));

    public ICloudViewModel(ICloudService primaryService, ToolLocator tools, AuthService? auth = null, AppActivityTracker? activity = null)
    {
        _primaryService = primaryService;
        _tools = tools;
        _auth = auth;

        var initialTab = CreateWatchedTab(_primaryService, ownsService: false);
        Tabs.Add(initialTab);
        ActiveTab = initialTab;

        activity?.RegisterBusyProbe("icloud", () => Tabs.Any(t => t.IsBusy || t.IsDownloadingPhotos));
    }

    private ICloudAccountTabViewModel CreateWatchedTab(ICloudService service, bool ownsService)
    {
        var tab = new ICloudAccountTabViewModel(service, ownsService);
        tab.PropertyChanged += OnTabPropertyChanged;
        return tab;
    }

    private void OnTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ICloudAccountTabViewModel.IsSignedIn))
        {
            OnPropertyChanged(nameof(ShowAccountTabs));
        }
    }

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;

        if (IsCheckingSavedSession) return;

        if (Tabs.All(t => !t.IsSignedIn && !t.IsBusy))
        {
            if (_primaryService.IsSignedIn)
            {
                SavedSessionAccount = _primaryService.AccountName ?? _primaryService.SavedAccountName ?? Loc.Get("L.ICloud.SavedSessionFallback");
                ShowResumePrompt = true;
                return;
            }

            if (_primaryService.HasSavedSession)
            {
                _ = VerifySavedSessionOnEntryAsync();
                return;
            }

            if (Tabs.FirstOrDefault() is { } firstTab &&
                string.IsNullOrWhiteSpace(firstTab.AppleId))
            {
                var preferredEmail = !string.IsNullOrWhiteSpace(_primaryService.SavedAccountName)
                    ? _primaryService.SavedAccountName
                    : _auth?.CurrentAccount?.Email;
                if (!string.IsNullOrWhiteSpace(preferredEmail))
                {
                    firstTab.AppleId = preferredEmail;
                }
            }
        }

        ShowResumePrompt = false;
    }

    private async Task VerifySavedSessionOnEntryAsync()
    {
        var savedEmail = _primaryService.SavedAccountName;
        SavedSessionAccount = savedEmail ?? Loc.Get("L.ICloud.SavedSessionFallback");
        ShowResumePrompt = false;
        IsCheckingSavedSession = true;

        try
        {
            var ok = await _primaryService.TryRestoreSessionAsync().ConfigureAwait(true);
            if (ok)
            {
                SavedSessionAccount = _primaryService.AccountName ?? savedEmail ?? Loc.Get("L.ICloud.SavedSessionFallback");
                IsCheckingSavedSession = false;
                ShowResumePrompt = true;
                return;
            }

            if (_primaryService.HasSavedSession)
            {
                IsCheckingSavedSession = false;
                ShowResumePrompt = true;
                return;
            }

            if (Tabs.FirstOrDefault() is { } firstTab)
            {
                firstTab.PrepareExpiredSessionNotice(savedEmail);
            }
            IsCheckingSavedSession = false;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud entry session check failed: {ex.Message}");
            if (_primaryService.HasSavedSession)
            {
                IsCheckingSavedSession = false;
                ShowResumePrompt = true;
            }
            else
            {
                if (Tabs.FirstOrDefault() is { } firstTab)
                {
                    firstTab.PrepareExpiredSessionNotice(savedEmail);
                }
                IsCheckingSavedSession = false;
            }
        }
    }

    [RelayCommand]
    private void Back() => _navigator?.GoBack();

    [RelayCommand]
    private void GoHome() => _navigator?.GoHome();

    [RelayCommand]
    private void ResumeSavedSession()
    {
        ShowResumePrompt = false;
        var target = Tabs.FirstOrDefault() ?? ActiveTab;
        if (target is null) return;
        ActiveTab = target;
        _ = target.TryResumeAsync();
    }

    [RelayCommand]
    private void UseAnotherAccount()
    {
        ShowResumePrompt = false;
        if (Tabs.FirstOrDefault() is { IsSignedIn: false, IsBusy: false } first)
        {
            first.PrepareAfterDecliningResume();
            ActiveTab = first;
            return;
        }
        AddAccountTab();
    }

    [RelayCommand]
    private void SelectTab(ICloudAccountTabViewModel? tab)
    {
        if (tab is not null)
        {
            ActiveTab = tab;
        }
    }

    [RelayCommand]
    private void AddAccountTab()
    {
        ShowResumePrompt = false;
        var service = new ICloudService(_tools, $"tab-{Guid.NewGuid():N}");
        var tab = CreateWatchedTab(service, ownsService: true);
        Tabs.Add(tab);
        OnPropertyChanged(nameof(CanCloseTabs));
        OnPropertyChanged(nameof(ShowAccountTabs));
        ActiveTab = tab;
    }

    [RelayCommand]
    private void CloseAccountTab(ICloudAccountTabViewModel? tab)
    {
        if (tab is null || Tabs.Count <= 1) return;

        if (tab.IsDownloadingPhotos || tab.IsDownloadPaused)
        {
            var ok = ModernDialog.Confirm(
                Loc.Format("L.ICloud.CloseDownloadingConfirm", tab.TabTitle),
                Loc.Get("L.ICloud.Title"),
                ModernDialogType.Warning,
                isDestructive: true);
            if (!ok) return;
        }

        var idx = Tabs.IndexOf(tab);
        tab.PropertyChanged -= OnTabPropertyChanged;
        Tabs.Remove(tab);
        tab.Dispose();
        OnPropertyChanged(nameof(CanCloseTabs));
        OnPropertyChanged(nameof(ShowAccountTabs));

        if (ReferenceEquals(ActiveTab, tab))
        {
            ActiveTab = Tabs[Math.Clamp(idx - 1, 0, Tabs.Count - 1)];
        }
    }
}
