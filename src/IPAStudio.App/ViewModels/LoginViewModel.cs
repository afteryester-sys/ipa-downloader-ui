using System.Threading;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// Apple ID sign-in flow: email + password, then an animated 2FA step when the
/// account requires it. The 2FA code is requested on demand while ipatool is
/// running and pushed back to it via stdin. Attempts silent session restore first.
/// </summary>
public sealed partial class LoginViewModel : ObservableObject, IPageAware
{
    private readonly AuthService _auth;
    private readonly SettingsService _settings;
    private readonly DeviceService _devices;
    private INavigator? _navigator;
    private bool _sessionChecked;

    /// <summary>When set, the user picked this device before signing in; after a
    /// successful login we jump straight to the app picker for it.</summary>
    private Device? _pendingDevice;

    /// <summary>When set, sign-in was triggered from "Cloud Apps" restore and will
    /// immediately start downloading and installing these apps after login.</summary>
    private CloudRestoreRequest? _pendingCloudRestore;

    private TaskCompletionSource<string?>? _twoFactorTcs;
    private CancellationTokenSource? _loginCts;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    private string _email = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    private string _password = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmTwoFactorCommand))]
    private string _twoFactorCode = "";

    [ObservableProperty]
    private bool _isTwoFactorStep;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipCommand))]
    private bool _isRestoringSession;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>True when the last login attempt failed because anisette could
    /// not find iCloud for Windows (ipatool v3 only). Shows a "switch to v2" button.</summary>
    [ObservableProperty]
    private bool _isICloudError;

    public LoginViewModel(AuthService auth, SettingsService settings, DeviceService devices)
    {
        _auth = auth;
        _settings = settings;
        _devices = devices;
    }

    /// <summary>
    /// Called by the shell before navigation. Remembers the device the user picked
    /// (if any) and pre-fills the email with the last-used Apple ID so only the
    /// password remains to be entered.
    /// </summary>
    public void SetPendingDevice(Device? device)
    {
        _pendingDevice = device;

        if (string.IsNullOrWhiteSpace(Email))
        {
            var remembered = device?.AppleId ?? _settings.Current.LastAppleId;
            if (!string.IsNullOrWhiteSpace(remembered))
                Email = remembered!;
        }
    }

    public void SetPendingCloudRestore(CloudRestoreRequest? request)
    {
        _pendingCloudRestore = request;
        if (request is null) return;

        Password = "";
        TwoFactorCode = "";
        IsTwoFactorStep = false;
        ErrorMessage = null;
        IsICloudError = false;

        if (!string.IsNullOrWhiteSpace(request.SuggestedAppleId))
        {
            Email = request.SuggestedAppleId!;
        }
        else if (!string.IsNullOrWhiteSpace(request.TargetDevice.AppleId))
        {
            Email = request.TargetDevice.AppleId!;
        }
        else if (string.IsNullOrWhiteSpace(Email))
        {
            var remembered = _settings.Current.LastAppleId;
            if (!string.IsNullOrWhiteSpace(remembered))
                Email = remembered!;
        }
    }

    public async void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;

        // Best-effort: read the Apple ID off the device to pre-fill the email.
        if (_pendingDevice is not null && string.IsNullOrWhiteSpace(Email))
        {
            try
            {
                var appleId = await _devices.TryReadAppleIdAsync(_pendingDevice.Udid);
                if (!string.IsNullOrWhiteSpace(appleId)) Email = appleId!;
            }
            catch { /* ignored — falls back to manual entry */ }
        }

        if (_pendingCloudRestore is not null && _auth.IsAuthenticated)
        {
            var targetEmail = _pendingCloudRestore.SuggestedAppleId;
            if (string.IsNullOrWhiteSpace(targetEmail) ||
                string.Equals(_auth.CurrentAccount?.Email, targetEmail, StringComparison.OrdinalIgnoreCase))
            {
                NavigateAfterLogin();
                return;
            }
        }

        if (_sessionChecked) return;
        _sessionChecked = true;

        IsRestoringSession = true;
        try
        {
            var account = await _auth.TryRestoreSessionAsync();
            if (account is not null)
            {
                if (_pendingCloudRestore is { SuggestedAppleId: { } wanted } &&
                    !string.IsNullOrWhiteSpace(wanted) &&
                    !string.Equals(account.Email, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    // Restored session is for a different Apple ID than the device owner:
                    // stay on the login form pre-filled with the owner's email.
                    return;
                }
                NavigateAfterLogin();
            }
        }
        finally
        {
            IsRestoringSession = false;
        }
    }

    /// <summary>Goes to the cloud restore queue, the app picker for the pending device, or the devices list.</summary>
    private void NavigateAfterLogin()
    {
        Password = "";

        if (_pendingCloudRestore is { } restore)
        {
            _pendingCloudRestore = null;
            _pendingDevice = null;
            _navigator?.CompleteCloudRestoreLogin(restore);
            return;
        }

        if (_pendingDevice is not null)
            _navigator?.GoToAppPicker(_pendingDevice);
        else
            _navigator?.GoTo(Page.Devices);
    }

    private bool CanSkip() => !IsBusy && !IsRestoringSession;

    /// <summary>Continues without signing in (device tools still work; App Store
    /// features prompt for sign-in when needed).</summary>
    [RelayCommand(CanExecute = nameof(CanSkip))]
    private void Skip()
    {
        var wasCloudRestore = _pendingCloudRestore is not null;
        _pendingCloudRestore = null;
        _pendingDevice = null;
        Password = "";

        if (wasCloudRestore)
            _navigator?.GoBack();
        else
            _navigator?.GoTo(Page.Devices);
    }

    private bool CanSignIn() =>
        !IsBusy && !string.IsNullOrWhiteSpace(Email) && !string.IsNullOrEmpty(Password);

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        IsBusy = true;
        IsTwoFactorStep = false;
        ErrorMessage = null;
        IsICloudError = false;
        _loginCts = new CancellationTokenSource();

        try
        {
            var result = await _auth.LoginAsync(
                Email.Trim(), Password, RequestTwoFactorCodeAsync, _loginCts.Token);

            if (result.Success)
            {
                // Remember the Apple ID so it can be pre-filled next time.
                _settings.Current.LastAppleId = Email.Trim();
                try { _settings.Save(); } catch { /* non-fatal */ }

                NavigateAfterLogin();
            }
            else if (result.ICloudNotFound)
            {
                // anisette couldn't find iCloud for Windows; offer switching to v2.
                IsICloudError = true;
                ErrorMessage = null; // shown via dedicated banner, not the generic error box
            }
            else
            {
                // Never surface ipatool's own output: it is untranslated and unreadable
                // ("Error: authentication failed with Apple: -20101"). The raw text stays
                // in the log; the user gets a sentence that says what to do next.
                if (!string.IsNullOrWhiteSpace(result.Error))
                    AppLog.Warn($"Login failed ({result.Reason}): {result.Error}");

                ErrorMessage = DescribeAuthFailure(result.Reason);
            }
        }
        catch (OperationCanceledException)
        {
            // User cancelled from the 2FA step; stay on the login screen.
        }
        catch (Exception ex)
        {
            AppLog.Error("Login threw.", ex);
            ErrorMessage = Loc.Get("L.Login.Error.Unknown");
        }
        finally
        {
            IsBusy = false;
            IsTwoFactorStep = false;
            _twoFactorTcs = null;
            _loginCts?.Dispose();
            _loginCts = null;
        }
    }

    /// <summary>Localized explanation for a classified sign-in failure.</summary>
    private static string DescribeAuthFailure(AuthFailureReason reason) => reason switch
    {
        AuthFailureReason.BadCredentials => Loc.Get("L.Login.Error.BadCredentials"),
        AuthFailureReason.WrongCode      => Loc.Get("L.Login.Error.WrongCode"),
        AuthFailureReason.WrongCodeOrPassword => Loc.Get("L.Login.Error.WrongCodeOrPassword"),
        AuthFailureReason.Cancelled      => Loc.Get("L.Login.Error.Cancelled"),
        AuthFailureReason.Network        => Loc.Get("L.Login.Error.Network"),
        AuthFailureReason.RateLimited    => Loc.Get("L.Login.Error.RateLimited"),
        AuthFailureReason.AccountLocked  => Loc.Get("L.Login.Error.AccountLocked"),
        AuthFailureReason.SessionExpired => Loc.Get("L.Login.Error.SessionExpired"),
        AuthFailureReason.ToolFailure    => Loc.Get("L.Login.Error.ToolFailure"),
        AuthFailureReason.AppleProtocolOverhaul => Loc.Get("L.Login.Error.AppleProtocolOverhaul"),
        _                                => Loc.Get("L.Login.Error.Unknown"),
    };

    /// <summary>
    /// Invoked by <see cref="AuthService"/> (on a background thread) when ipatool asks
    /// for a 2FA code. Switches the UI to the code entry step and awaits user input.
    /// </summary>
    private Task<string?> RequestTwoFactorCodeAsync(CancellationToken ct)
    {
        return Application.Current.Dispatcher.Invoke(() =>
        {
            IsBusy = false;
            IsTwoFactorStep = true;
            TwoFactorCode = "";
            ErrorMessage = null;

            _twoFactorTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => _twoFactorTcs?.TrySetResult(null));
            return _twoFactorTcs.Task;
        });
    }

    private bool CanConfirmTwoFactor() =>
        !IsBusy && TwoFactorCode.Trim().Length >= 6;

    [RelayCommand(CanExecute = nameof(CanConfirmTwoFactor))]
    private void ConfirmTwoFactor()
    {
        var tcs = _twoFactorTcs;
        if (tcs is null) return;

        // Hand the code back to ipatool and show progress while it finishes.
        IsTwoFactorStep = false;
        IsBusy = true;
        tcs.TrySetResult(TwoFactorCode.Trim());
    }

    [RelayCommand]
    private void BackToCredentials()
    {
        _loginCts?.Cancel();
        _twoFactorTcs?.TrySetResult(null);
        IsTwoFactorStep = false;
        IsBusy = false;
        TwoFactorCode = "";
        ErrorMessage = null;
    }

    /// <summary>
    /// Cancels the current login attempt and immediately retries step 1 to trigger
    /// Apple to send a new push notification with a fresh 2FA code.
    /// Useful when the code never arrived (push delivery failure, wrong trusted device, etc.).
    /// </summary>
    [RelayCommand]
    private async Task ResendCodeAsync()
    {
        // Cancel the in-flight login that is waiting for the code.
        _loginCts?.Cancel();
        _twoFactorTcs?.TrySetResult(null);
        IsTwoFactorStep = false;
        IsBusy = false;
        TwoFactorCode = "";
        ErrorMessage = null;

        // Small pause so the previous ipatool process has time to exit cleanly.
        await Task.Delay(600);

        // Re-run sign-in; this triggers Apple to push a new code.
        if (SignInCommand.CanExecute(null))
            await SignInAsync();
    }

    /// <summary>
    /// Switches ipatool to v2 (does not require iCloud for Windows) and clears
    /// the iCloud error so the user can immediately retry the login.
    /// </summary>
    [RelayCommand]
    private void SwitchToV2()
    {
        _settings.Current.IpatoolVersion = 2;
        try { _settings.Save(); } catch { /* non-fatal */ }
        IsICloudError = false;
        ErrorMessage = null;
    }
}
