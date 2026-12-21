using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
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
/// library lists, live search, and a persistent pause/resume/offline-resilient photo download
/// queue wired into <see cref="OperationService"/>.
/// </summary>
public sealed partial class ICloudAccountTabViewModel : ObservableObject, IDisposable
{
    private readonly ICloudService _icloud;
    private readonly bool _ownsService;
    private readonly ICloudDownloadStateStore? _stateStore;
    private readonly OperationService? _operations;

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _downloadCts;

    private List<ICloudAsset> _downloadQueue = new();
    private string _downloadFolder = "";
    private string? _downloadAlbumName;
    private ICloudAlbum? _downloadAlbum;
    private int _downloadIndex;
    private int _downloadDone;
    private int _downloadFailed;
    private bool _resumedFromDisk;
    private bool _urlsRefreshedForResume;
    private Operation? _downloadOp;
    private ICloudPendingDownloadState? _pendingRecoveryState;

    private bool _contactsLoaded;
    private bool _photosLoaded;
    private bool _notesLoaded;
    private bool _reloadOnAlbumChange = true;

    public ICloudAccountTabViewModel(
        ICloudService icloud,
        bool ownsService,
        ICloudDownloadStateStore? stateStore = null,
        OperationService? operations = null)
    {
        _icloud = icloud;
        _ownsService = ownsService;
        _stateStore = stateStore;
        _operations = operations;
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
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isSignedIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabTitle))]
    private string _accountName = "";

    /// <summary>True during sign-in, 2FA verification, session restore, or album listing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIndeterminateProgress))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isBusy;

    /// <summary>True while fetching Contacts, Photos, or Notes. Kept separate from <see cref="IsBusy"/>
    /// and <see cref="IsDownloadingPhotos"/> so tab switches and post-login auto-load never block.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIndeterminateProgress))]
    [NotifyPropertyChangedFor(nameof(IsContactsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsNotesEmpty))]
    [NotifyPropertyChangedFor(nameof(IsPhotosEmpty))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isLoadingTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusText))]
    private string _statusText = "";

    public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

    [ObservableProperty]
    private bool _hasError;

    // ── entry-only recovery prompt state ──

    [ObservableProperty]
    private bool _hasPendingRecovery;

    [ObservableProperty]
    private string _pendingRecoveryText = "";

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
    public bool ShowIndeterminateProgress => (IsBusy || IsLoadingTab) && !IsDownloadingPhotos;
    public bool CanPauseDownload => IsDownloadingPhotos && !IsDownloadPaused;
    public bool CanResumeDownload => IsDownloadPaused && _downloadQueue.Count > 0;
    private bool CanCancelDownload() => IsDownloadingPhotos || IsDownloadPaused;

    // ── data & live search ──

    public ObservableCollection<ICloudContact> Contacts { get; } = new();
    public ObservableCollection<ICloudContact> FilteredContacts { get; } = new();

    public ObservableCollection<ICloudAssetViewModel> Photos { get; } = new();

    public ObservableCollection<ICloudNote> Notes { get; } = new();
    public ObservableCollection<ICloudNote> FilteredNotes { get; } = new();

    public ObservableCollection<ICloudAlbum> Albums { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContactSearch))]
    [NotifyPropertyChangedFor(nameof(ContactCountBadge))]
    private string _contactSearchQuery = "";

    public bool HasContactSearch => !string.IsNullOrWhiteSpace(ContactSearchQuery);
    public bool IsContactsEmpty => _contactsLoaded && Contacts.Count == 0 && !IsLoadingTab;
    public bool IsContactsEmptyFiltered => _contactsLoaded && Contacts.Count > 0 && FilteredContacts.Count == 0;
    public string ContactCountBadge => HasContactSearch
        ? $"{FilteredContacts.Count} / {Contacts.Count}"
        : Contacts.Count.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoteSearch))]
    [NotifyPropertyChangedFor(nameof(NoteCountBadge))]
    private string _noteSearchQuery = "";

    public bool HasNoteSearch => !string.IsNullOrWhiteSpace(NoteSearchQuery);
    public bool IsNotesEmpty => _notesLoaded && Notes.Count == 0 && !IsLoadingTab;
    public bool IsNotesEmptyFiltered => _notesLoaded && Notes.Count > 0 && FilteredNotes.Count == 0;
    public string NoteCountBadge => HasNoteSearch
        ? $"{FilteredNotes.Count} / {Notes.Count}"
        : Notes.Count.ToString();

    public bool IsPhotosEmpty => _photosLoaded && Photos.Count == 0 && !IsLoadingTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadAlbumButtonLabel))]
    private ICloudAlbum? _selectedAlbum;

    public string DownloadAlbumButtonLabel => SelectedAlbum is { IsAllPhotos: true }
        ? Loc.Get("L.ICloud.DownloadAllPhotos")
        : Loc.Get("L.ICloud.DownloadAlbum");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoteBodyLoading))]
    private ICloudNote? _openNote;

    public bool IsNoteBodyLoading => OpenNote is not null && OpenNote.Body is null;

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
        _contactsLoaded = false;
        _photosLoaded = false;
        _notesLoaded = false;

        CheckPendingRecovery();

        // Always force-load on sign-in / 2FA / resume so the screen is never left blank!
        await LoadCurrentTabAsync(force: true).ConfigureAwait(true);
    }

    /// <summary>
    /// Checks disk for an interrupted photo download for this account.
    /// Called only when entering or signing into the iCloud view — never on app startup.
    /// </summary>
    public void CheckPendingRecovery()
    {
        if (!IsSignedIn || IsDownloadingPhotos || IsDownloadPaused || _stateStore is null)
            return;

        if (string.IsNullOrWhiteSpace(AccountName))
            return;

        var pending = _stateStore.Load(AccountName);
        if (pending is null || pending.RemainingCount <= 0)
        {
            _pendingRecoveryState = null;
            HasPendingRecovery = false;
            PendingRecoveryText = "";
            return;
        }

        _pendingRecoveryState = pending;
        var folderLabel = Path.GetFileName(pending.Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderLabel)) folderLabel = pending.Folder;
        PendingRecoveryText = Loc.Format("L.ICloud.RecoveryBody", pending.RemainingCount, pending.TotalCount, folderLabel);
        HasPendingRecovery = true;
    }

    [RelayCommand]
    private async Task ResumePendingRecovery()
    {
        var pending = _pendingRecoveryState;
        if (pending is null) return;

        _pendingRecoveryState = null;
        HasPendingRecovery = false;
        PendingRecoveryText = "";

        _downloadQueue = pending.Queue;
        _downloadFolder = pending.Folder;
        _downloadAlbumName = pending.AlbumName;
        _downloadAlbum = pending.ToAlbum();
        _downloadIndex = Math.Clamp(pending.CurrentIndex, 0, Math.Max(0, pending.Queue.Count - 1));
        _downloadDone = pending.DoneCount;
        _downloadFailed = pending.FailedCount;
        _resumedFromDisk = true;
        _urlsRefreshedForResume = false;
        IsDownloadPaused = false;
        IsWaitingForNetwork = false;
        UpdateDownloadCounter();

        await RunDownloadQueueAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void DismissPendingRecovery()
    {
        _pendingRecoveryState = null;
        HasPendingRecovery = false;
        PendingRecoveryText = "";
        if (!string.IsNullOrWhiteSpace(AccountName))
            _stateStore?.Clear(AccountName);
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
        HasPendingRecovery = false;
        PendingRecoveryText = "";
        _pendingRecoveryState = null;

        _contactsLoaded = false;
        _photosLoaded = false;
        _notesLoaded = false;

        ContactSearchQuery = "";
        NoteSearchQuery = "";

        Contacts.Clear();
        FilteredContacts.Clear();
        Photos.Clear();
        Notes.Clear();
        FilteredNotes.Clear();
        Albums.Clear();

        _reloadOnAlbumChange = false;
        SelectedAlbum = null;
        _reloadOnAlbumChange = true;
        OpenNote = null;

        NotifyListStateChanged();
    }

    partial void OnSelectedTabChanged(int value) => _ = LoadCurrentTabAsync(force: false);

    partial void OnContactSearchQueryChanged(string value) => ApplyContactFilter();
    partial void OnNoteSearchQueryChanged(string value) => ApplyNoteFilter();

    [RelayCommand]
    private void ClearContactSearch() => ContactSearchQuery = "";

    [RelayCommand]
    private void ClearNoteSearch() => NoteSearchQuery = "";

    [RelayCommand]
    private void SetSection(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
        {
            SelectedTab = idx;
        }
    }

    private bool CanRefresh() => IsSignedIn && !IsLoadingTab && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task Refresh() => await LoadCurrentTabAsync(force: true).ConfigureAwait(true);

    private bool IsCurrentTabLoaded() => SelectedTab switch
    {
        0 => _contactsLoaded,
        1 => _photosLoaded,
        _ => _notesLoaded,
    };

    private async Task LoadCurrentTabAsync(bool force = false)
    {
        if (!IsSignedIn) return;
        if (!force && IsCurrentTabLoaded())
        {
            RestoreTabStatusText();
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var tabIndex = SelectedTab;

        IsLoadingTab = true;
        HasError = false;
        if (!IsDownloadingPhotos && !IsDownloadPaused)
            StatusText = Loc.Get("L.ICloud.Loading");

        try
        {
            switch (tabIndex)
            {
                case 0:
                    var contacts = await _icloud.GetContactsAsync(ct).ConfigureAwait(true);
                    if (ct.IsCancellationRequested) return;
                    Contacts.Clear();
                    foreach (var c in contacts) Contacts.Add(c);
                    _contactsLoaded = true;
                    ApplyContactFilter();
                    if (!IsDownloadingPhotos && !IsDownloadPaused)
                    {
                        StatusText = contacts.Count == 0
                            ? Loc.Get("L.ICloud.NoContacts")
                            : Loc.Format("L.ICloud.ContactCount", contacts.Count);
                    }
                    ExportContactsCommand.NotifyCanExecuteChanged();
                    break;

                case 1:
                    if (Albums.Count == 0 || force)
                    {
                        var previousRecord = SelectedAlbum?.RecordName;
                        var previousSmart = SelectedAlbum?.SmartAlbum;
                        var previousIndex = SelectedAlbum?.Index;
                        var albums = await _icloud.GetAlbumsAsync(ct).ConfigureAwait(true);
                        if (ct.IsCancellationRequested) return;
                        _reloadOnAlbumChange = false;
                        Albums.Clear();
                        foreach (var a in albums) Albums.Add(a);
                        SelectedAlbum = Albums.FirstOrDefault(a =>
                                a.RecordName == previousRecord &&
                                a.SmartAlbum == previousSmart &&
                                a.Index == previousIndex)
                            ?? Albums.FirstOrDefault();
                        _reloadOnAlbumChange = true;
                    }

                    await LoadPhotosAsync(SelectedAlbum, ct).ConfigureAwait(true);
                    break;

                default:
                    var notes = await _icloud.GetNotesAsync(ct).ConfigureAwait(true);
                    if (ct.IsCancellationRequested) return;
                    OpenNote = null;
                    Notes.Clear();
                    foreach (var n in notes) Notes.Add(n);
                    _notesLoaded = true;
                    ApplyNoteFilter();
                    if (!IsDownloadingPhotos && !IsDownloadPaused)
                    {
                        StatusText = notes.Count == 0
                            ? Loc.Get("L.ICloud.NoNotes")
                            : Loc.Format("L.ICloud.NoteCount", notes.Count);
                    }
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
            if (!IsDownloadingPhotos && !IsDownloadPaused)
            {
                Fail(ex.StatusCode is 401 or 421
                    ? Loc.Get("L.ICloud.SessionExpired")
                    : Loc.Format("L.ICloud.LoadFailedCode", ex.StatusCode));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud load failed: {ex.Message}");
            if (!IsDownloadingPhotos && !IsDownloadPaused)
            {
                Fail(Loc.Get("L.ICloud.LoadFailed"));
            }
        }
        finally
        {
            // Only clear IsLoadingTab if this load is still the active one.
            if (!ct.IsCancellationRequested)
                IsLoadingTab = false;
            else if (_cts?.IsCancellationRequested == true)
                IsLoadingTab = false;
            NotifyListStateChanged();
        }
    }

    private void RestoreTabStatusText()
    {
        if (IsDownloadingPhotos || IsDownloadPaused || HasError) return;
        StatusText = SelectedTab switch
        {
            0 => Contacts.Count == 0 ? Loc.Get("L.ICloud.NoContacts") : Loc.Format("L.ICloud.ContactCount", Contacts.Count),
            1 => Photos.Count == 0 ? Loc.Get("L.ICloud.NoPhotos") : Loc.Format("L.ICloud.PhotoCount", Photos.Count),
            _ => Notes.Count == 0 ? Loc.Get("L.ICloud.NoNotes") : Loc.Format("L.ICloud.NoteCount", Notes.Count),
        };
    }

    private void ApplyContactFilter()
    {
        var matches = ICloudSearch.FilterContacts(Contacts, ContactSearchQuery);
        FilteredContacts.Clear();
        foreach (var c in matches) FilteredContacts.Add(c);
        OnPropertyChanged(nameof(ContactCountBadge));
        OnPropertyChanged(nameof(IsContactsEmpty));
        OnPropertyChanged(nameof(IsContactsEmptyFiltered));
    }

    private void ApplyNoteFilter()
    {
        var matches = ICloudSearch.FilterNotes(Notes, NoteSearchQuery);
        FilteredNotes.Clear();
        foreach (var n in matches) FilteredNotes.Add(n);
        OnPropertyChanged(nameof(NoteCountBadge));
        OnPropertyChanged(nameof(IsNotesEmpty));
        OnPropertyChanged(nameof(IsNotesEmptyFiltered));
    }

    private void NotifyListStateChanged()
    {
        OnPropertyChanged(nameof(ContactCountBadge));
        OnPropertyChanged(nameof(NoteCountBadge));
        OnPropertyChanged(nameof(IsContactsEmpty));
        OnPropertyChanged(nameof(IsContactsEmptyFiltered));
        OnPropertyChanged(nameof(IsNotesEmpty));
        OnPropertyChanged(nameof(IsNotesEmptyFiltered));
        OnPropertyChanged(nameof(IsPhotosEmpty));
        ExportContactsCommand.NotifyCanExecuteChanged();
        DownloadPhotosCommand.NotifyCanExecuteChanged();
        DownloadAlbumCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedAlbumChanged(ICloudAlbum? value)
    {
        DownloadAlbumCommand.NotifyCanExecuteChanged();
        if (_reloadOnAlbumChange && IsSignedIn && SelectedTab == 1)
            _ = LoadCurrentTabAsync(force: true);
    }

    private async Task LoadPhotosAsync(ICloudAlbum? album, CancellationToken ct)
    {
        var photos = album is null
            ? await _icloud.GetPhotosAsync(ct: ct).ConfigureAwait(true)
            : await _icloud.GetAlbumAssetsAsync(album, ct: ct).ConfigureAwait(true);

        if (ct.IsCancellationRequested) return;

        Photos.Clear();
        foreach (var p in photos) Photos.Add(new ICloudAssetViewModel(p));
        _photosLoaded = true;
        OnPropertyChanged(nameof(SelectedPhotoCount));
        OnPropertyChanged(nameof(IsPhotosEmpty));
        DownloadPhotosCommand.NotifyCanExecuteChanged();

        if (!IsDownloadingPhotos && !IsDownloadPaused)
        {
            StatusText = photos.Count == 0
                ? Loc.Get("L.ICloud.NoPhotos")
                : Loc.Format("L.ICloud.PhotoCount", photos.Count);
        }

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

                    await Application.Current.Dispatcher.InvokeAsync(() => row.Preview = image);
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
        OnPropertyChanged(nameof(IsNoteBodyLoading));
        if (note.Body is not null) return;

        try
        {
            var body = await _icloud.GetNoteBodyAsync(note, _cts?.Token ?? default)
                .ConfigureAwait(true);

            note.Body = body ?? "";
            OnPropertyChanged(nameof(OpenNote));
            OnPropertyChanged(nameof(IsNoteBodyLoading));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"icloud: could not open the note ({ex.Message})");
            note.Body = Loc.Get("L.ICloud.NoteBodyFailed");
            OnPropertyChanged(nameof(OpenNote));
            OnPropertyChanged(nameof(IsNoteBodyLoading));
        }
    }

    [RelayCommand]
    private void CloseNote()
    {
        OpenNote = null;
        OnPropertyChanged(nameof(IsNoteBodyLoading));
    }

    [RelayCommand]
    private void CopyNote()
    {
        if (OpenNote is null) return;
        try
        {
            var text = string.IsNullOrEmpty(OpenNote.Body)
                ? OpenNote.Title
                : (string.IsNullOrEmpty(OpenNote.Title) ? OpenNote.Body : $"{OpenNote.Title}\n\n{OpenNote.Body}");
            Clipboard.SetText(text);
            if (!IsDownloadingPhotos && !IsDownloadPaused)
            {
                HasError = false;
                StatusText = Loc.Get("L.ICloud.NoteCopied");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"icloud: clipboard copy failed ({ex.Message})");
        }
    }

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
        await StartDownloadQueueAsync(selected, dialog.FolderName, albumName: null, album: null).ConfigureAwait(true);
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
        _cts?.Dispose();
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
        await StartDownloadQueueAsync(assets, folder, album.Name, album).ConfigureAwait(true);
    }

    private async Task StartDownloadQueueAsync(
        IReadOnlyList<ICloudAsset> assets,
        string folder,
        string? albumName,
        ICloudAlbum? album)
    {
        // Dismiss any older pending recovery prompt since the user started a fresh queue.
        _pendingRecoveryState = null;
        HasPendingRecovery = false;
        PendingRecoveryText = "";

        _downloadCts?.Cancel();
        _downloadQueue = assets.ToList();
        _downloadFolder = folder;
        _downloadAlbumName = albumName;
        _downloadAlbum = album;
        _downloadIndex = 0;
        _downloadDone = 0;
        _downloadFailed = 0;
        _resumedFromDisk = false;
        _urlsRefreshedForResume = false;
        IsDownloadPaused = false;
        IsWaitingForNetwork = false;
        DownloadProgress = 0;
        UpdateDownloadCounter();
        PersistDownloadState(isPaused: false);

        await RunDownloadQueueAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanPauseDownload))]
    private void PauseDownload()
    {
        if (!IsDownloadingPhotos || IsDownloadPaused) return;
        IsDownloadPaused = true;
        IsWaitingForNetwork = false;
        _downloadCts?.Cancel();
        PersistDownloadState(isPaused: true);

        StatusText = Loc.Format("L.ICloud.DownloadPaused", _downloadDone, _downloadQueue.Count);
        if (_downloadOp is { IsRunning: true } op)
        {
            op.SetPaused(true);
            op.Detail = Loc.Format("L.ICloud.OpsPhotosPaused", _downloadDone, _downloadQueue.Count);
        }
    }

    [RelayCommand(CanExecute = nameof(CanResumeDownload))]
    private async Task ResumeDownload()
    {
        if (!IsDownloadPaused || _downloadQueue.Count == 0) return;
        IsDownloadPaused = false;
        HasError = false;
        PersistDownloadState(isPaused: false);
        _downloadOp?.SetPaused(false);
        await RunDownloadQueueAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    private void CancelDownload()
    {
        var done = _downloadDone;
        var total = _downloadQueue.Count;

        IsDownloadPaused = false;
        IsWaitingForNetwork = false;
        _downloadCts?.Cancel();
        _downloadQueue.Clear();
        _downloadIndex = 0;
        _resumedFromDisk = false;
        _urlsRefreshedForResume = false;
        IsDownloadingPhotos = false;
        DownloadProgress = 0;
        DownloadCounterText = "";

        if (!string.IsNullOrWhiteSpace(AccountName))
            _stateStore?.Clear(AccountName);

        if (_downloadOp is { IsRunning: true } op)
        {
            _downloadOp = null;
            op.Finish(OperationState.Cancelled,
                total > 0 ? Loc.Format("L.ICloud.OpsPhotosCancelled", done, total) : null);
        }
        else
        {
            _downloadOp = null;
        }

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
        var progress = total > 0 ? Math.Clamp(100.0 * completed / total, 0, 100) : 0;
        DownloadProgress = progress;

        if (_downloadOp is { IsRunning: true } op)
        {
            op.Progress = progress;
        }
    }

    private void PersistDownloadState(bool isPaused)
    {
        if (_stateStore is null || string.IsNullOrWhiteSpace(AccountName) || _downloadQueue.Count == 0)
            return;

        _stateStore.Save(new ICloudPendingDownloadState
        {
            AccountName = AccountName,
            Folder = _downloadFolder,
            AlbumName = _downloadAlbumName,
            AlbumRecordName = _downloadAlbum?.RecordName,
            AlbumSmartAlbum = _downloadAlbum?.SmartAlbum,
            AlbumIndex = _downloadAlbum?.Index,
            AlbumIncludesDeleted = _downloadAlbum?.IncludesDeleted ?? false,
            TotalCount = _downloadQueue.Count,
            DoneCount = _downloadDone,
            FailedCount = _downloadFailed,
            CurrentIndex = _downloadIndex,
            IsPaused = isPaused,
            Queue = _downloadQueue,
        });
    }

    private void EnsureDownloadOperation()
    {
        if (_operations is null) return;
        if (_downloadOp is { IsRunning: true } existing)
        {
            existing.SetPaused(false);
            return;
        }

        var subtitle = !string.IsNullOrWhiteSpace(_downloadAlbumName)
            ? $"{AccountName} · {_downloadAlbumName}"
            : AccountName;

        _downloadOp = _operations.Start(new Operation(
            OperationKind.Photos,
            Page.ICloud,
            Loc.Get("L.ICloud.OpsPhotosTitle"),
            subtitle,
            cancel: () => RunOnUi(CancelDownload),
            pause: () => RunOnUi(PauseDownload),
            resume: () => RunOnUi(() => _ = ResumeDownload())));
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.InvokeAsync(action);
    }

    private async Task RunDownloadQueueAsync()
    {
        if (_downloadQueue.Count == 0) return;

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        IsDownloadingPhotos = true;
        HasError = false;
        EnsureDownloadOperation();
        UpdateDownloadCounter();

        try
        {
            Directory.CreateDirectory(_downloadFolder);

            while (_downloadIndex < _downloadQueue.Count)
            {
                ct.ThrowIfCancellationRequested();

                // Wait for internet if connection dropped before starting the next file.
                if (!NetworkInterface.GetIsNetworkAvailable())
                {
                    await WaitForNetworkAsync(ct).ConfigureAwait(true);
                }

                var asset = _downloadQueue[_downloadIndex];
                var activeStatus = _downloadAlbumName is null
                    ? Loc.Format("L.ICloud.Downloading", _downloadIndex + 1, _downloadQueue.Count)
                    : Loc.Format("L.ICloud.DownloadingAlbum", _downloadAlbumName, _downloadIndex + 1, _downloadQueue.Count);
                StatusText = activeStatus;
                if (_downloadOp is { IsRunning: true } op)
                    op.Detail = activeStatus;

                try
                {
                    var path = await _icloud.DownloadAssetAsync(asset, _downloadFolder, ct).ConfigureAwait(true);

                    // Signed CloudKit URLs expire after an app exit or long pause; refresh once and retry.
                    if (path is null && _resumedFromDisk && !_urlsRefreshedForResume)
                    {
                        var refreshed = await TryRefreshQueueUrlsAsync(ct).ConfigureAwait(true);
                        if (refreshed)
                        {
                            asset = _downloadQueue[_downloadIndex];
                            path = await _icloud.DownloadAssetAsync(asset, _downloadFolder, ct).ConfigureAwait(true);
                        }
                    }

                    if (path is null) _downloadFailed++;
                    else _downloadDone++;

                    _downloadIndex++;
                    UpdateDownloadCounter();
                    PersistDownloadState(isPaused: false);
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
                    PersistDownloadState(isPaused: false);
                }
            }

            var finalStatus = _downloadFailed == 0
                ? Loc.Format("L.ICloud.Downloaded", _downloadDone)
                : Loc.Format("L.ICloud.DownloadedWithErrors", _downloadDone, _downloadFailed);
            var finalOpDetail = _downloadFailed == 0
                ? Loc.Format("L.ICloud.OpsPhotosDone", _downloadDone)
                : Loc.Format("L.ICloud.OpsPhotosDoneErrors", _downloadDone, _downloadFailed);

            StatusText = finalStatus;
            HasError = _downloadFailed > 0;
            _downloadQueue.Clear();
            _resumedFromDisk = false;
            _urlsRefreshedForResume = false;
            DownloadProgress = 100;

            if (!string.IsNullOrWhiteSpace(AccountName))
                _stateStore?.Clear(AccountName);

            if (_downloadOp is { IsRunning: true } doneOp)
            {
                doneOp.Progress = 100;
                doneOp.Finish(OperationState.Done, finalOpDetail);
                _downloadOp = null;
            }
        }
        catch (OperationCanceledException)
        {
            if (IsDownloadPaused)
            {
                PersistDownloadState(isPaused: true);
                StatusText = Loc.Format("L.ICloud.DownloadPaused", _downloadDone, _downloadQueue.Count);
                if (_downloadOp is { IsRunning: true } pausedOp)
                {
                    pausedOp.SetPaused(true);
                    pausedOp.Detail = Loc.Format("L.ICloud.OpsPhotosPaused", _downloadDone, _downloadQueue.Count);
                }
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
            if (_downloadOp is { IsRunning: true } failOp)
            {
                failOp.Finish(OperationState.Failed, Loc.Get("L.ICloud.DownloadFailed"));
                _downloadOp = null;
            }
        }
        finally
        {
            IsWaitingForNetwork = false;
            IsDownloadingPhotos = false;
        }
    }

    private async Task<bool> TryRefreshQueueUrlsAsync(CancellationToken ct)
    {
        _urlsRefreshedForResume = true;
        StatusText = Loc.Get("L.ICloud.RefreshingUrls");
        if (_downloadOp is { IsRunning: true } op)
            op.Detail = Loc.Get("L.ICloud.RefreshingUrls");

        try
        {
            var freshList = _downloadAlbum is not null
                ? await _icloud.GetAlbumAssetsAsync(_downloadAlbum, ct: ct).ConfigureAwait(true)
                : await _icloud.GetPhotosAsync(ct: ct).ConfigureAwait(true);

            if (freshList.Count == 0) return false;

            var byId = freshList
                .Where(a => !string.IsNullOrEmpty(a.RecordName) && !string.IsNullOrEmpty(a.DownloadUrl))
                .ToDictionary(a => a.RecordName, a => a, StringComparer.Ordinal);

            var updated = 0;
            for (var i = _downloadIndex; i < _downloadQueue.Count; i++)
            {
                var current = _downloadQueue[i];
                if (byId.TryGetValue(current.RecordName, out var fresh))
                {
                    _downloadQueue[i] = fresh;
                    updated++;
                }
            }

            if (updated > 0)
            {
                PersistDownloadState(isPaused: false);
                AppLog.Info($"iCloud: refreshed signed URLs for {updated} queued photo(s)");
                return true;
            }
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"iCloud: could not refresh photo URLs ({ex.Message})");
            return false;
        }
    }

    private async Task WaitForNetworkAsync(CancellationToken ct)
    {
        IsWaitingForNetwork = true;
        HasError = false;
        StatusText = Loc.Format("L.ICloud.WaitingNetwork", _downloadDone, _downloadQueue.Count);
        if (_downloadOp is { IsRunning: true } op)
            op.Detail = Loc.Format("L.ICloud.OpsPhotosWaitingNetwork", _downloadDone, _downloadQueue.Count);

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
    private readonly OperationService? _operations;
    private readonly ICloudDownloadStateStore _downloadStateStore;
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

    public ICloudViewModel(
        ICloudService primaryService,
        ToolLocator tools,
        AuthService? auth = null,
        AppActivityTracker? activity = null,
        OperationService? operations = null)
    {
        _primaryService = primaryService;
        _tools = tools;
        _auth = auth;
        _operations = operations ?? App.Services?.GetService(typeof(OperationService)) as OperationService;
        _downloadStateStore = new ICloudDownloadStateStore(_tools);

        var initialTab = CreateWatchedTab(_primaryService, ownsService: false);
        Tabs.Add(initialTab);
        ActiveTab = initialTab;

        activity?.RegisterBusyProbe("icloud", () => Tabs.Any(t => t.IsBusy || t.IsLoadingTab || t.IsDownloadingPhotos));
    }

    private ICloudAccountTabViewModel CreateWatchedTab(ICloudService service, bool ownsService)
    {
        var tab = new ICloudAccountTabViewModel(service, ownsService, _downloadStateStore, _operations);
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

        // If already signed in and returning to the iCloud page, check for unfinished photo downloads.
        if (ActiveTab is { IsSignedIn: true } active)
        {
            active.CheckPendingRecovery();
        }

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
        var wasActive = ReferenceEquals(ActiveTab, tab);
        var nextIndex = idx > 0 ? idx - 1 : 1;
        var nextTab = wasActive && nextIndex >= 0 && nextIndex < Tabs.Count && !ReferenceEquals(Tabs[nextIndex], tab)
            ? Tabs[nextIndex]
            : Tabs.FirstOrDefault(t => !ReferenceEquals(t, tab));

        // Switch ActiveTab BEFORE removing the tab so WPF ListBox TwoWay SelectedItem
        // never transiently pushes ActiveTab = null (which leaves DataContext-null controls visible).
        if (wasActive && nextTab is not null)
        {
            ActiveTab = nextTab;
        }

        tab.PropertyChanged -= OnTabPropertyChanged;
        Tabs.Remove(tab);
        tab.Dispose();

        if (ActiveTab is null && Tabs.Count > 0)
        {
            ActiveTab = Tabs[Math.Clamp(idx - 1, 0, Tabs.Count - 1)];
        }

        OnPropertyChanged(nameof(CanCloseTabs));
        OnPropertyChanged(nameof(ShowAccountTabs));
    }
}
