using System.Text.Json;
using System.Text.RegularExpressions;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>
/// Apple ID authentication via the bundled ipatool fork. That fork exposes only two
/// global flags (--format, --keychain-passphrase) and has NO --non-interactive flag.
/// Its 2FA handling is:
///   1. "auth login" WITHOUT a code -> Apple pushes the code to the trusted device and
///      ipatool exits with "two-factor auth code required. Retry with --auth-code CODE".
///   2. We collect the code from the UI and re-run "auth login ... --auth-code CODE".
/// stdin is closed on every call so ipatool's interactive prompts get EOF instead of
/// hanging, and a fixed --keychain-passphrase unlocks the local keychain silently.
/// </summary>
public sealed partial class AuthService
{
    private readonly ToolLocator _tools;
    private readonly ProcessRunner _runner;
    private readonly AuthSecretStore _secrets;

    public AccountInfo? CurrentAccount { get; private set; }
    public bool IsAuthenticated => CurrentAccount is not null;

    public event EventHandler<AccountInfo?>? AccountChanged;

    /// <summary>
    /// Raised when sign-in had to move to the SAP-signed backend. The host persists it so
    /// the switch also applies to downloads and to the next start.
    /// </summary>
    public event EventHandler<bool>? AuthBackendSwitched;

    public AuthService(ToolLocator tools, ProcessRunner runner, AuthSecretStore secrets)
    {
        _tools = tools;
        _runner = runner;
        _secrets = secrets;
    }

    public string ActiveKeychainPassphrase => _tools.UseBetaAppleAuthentication
        ? _secrets.GetBetaKeychainPassphrase()
        : ToolLocator.KeychainPassphrase;

    [GeneratedRegex(@"email[=:]\s*([^\s""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    /// <summary>
    /// Signs in with email + password. If the account has two-factor authentication,
    /// <paramref name="twoFactorProvider"/> is invoked (once) to obtain the code that
    /// Apple sent to the user's trusted device; the code is then written to ipatool's
    /// stdin. Pass a provider that shows the 2FA UI and awaits user input.
    /// </summary>
    public async Task<AuthResult> LoginAsync(
        string email,
        string password,
        Func<CancellationToken, Task<string?>>? twoFactorProvider = null,
        CancellationToken ct = default)
    {
        _tools.EnsureFolders();

        if (_tools.UseBetaAppleAuthentication)
        {
            var missing = _tools.ValidateTools()
                .Where(path => string.Equals(path, _tools.BetaIpatoolPath, StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName)
                .ToArray();
            if (missing.Length > 0)
            {
                var detail = $"SAP BETA dependencies are missing: {string.Join(", ", missing)}";
                AppLog.Warn(detail);
                return AuthResult.Fail(AuthFailureReason.ToolFailure, detail);
            }
        }

        // ---- Step 1: attempt login WITHOUT a 2FA code. ------------------------------
        // If the account has 2FA, ipatool asks Apple to push the code (which the user
        // receives on their trusted device) and then exits with:
        //   "Error: two-factor auth code required. Retry with --auth-code CODE"
        var backend = _tools.UseBetaAppleAuthentication ? "SAP BETA" : $"ipatool v{_tools.IpatoolVersion}";
        AppLog.Info($"Login: step 1 (no code) using {backend}.");
        ProcessResult first;
        try
        {
            first = await RunLoginAsync(email, password, authCode: null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Error("Login step 1 threw.", ex); return AuthResult.Fail(ClassifyException(ex), ex.Message); }

        // Success (no 2FA on the account) -> done.
        if (first.Success)
        {
            AppLog.Info("Login: succeeded without 2FA.");
            return Complete(ParseAccount(first.CombinedOutput));
        }

        // Apple now refuses any sign-in that is not signed with its SAP handshake. The Go
        // ipatool build cannot produce that signature, so Apple rejects the request outright
        // and - this is the part that looks like a broken app - never pushes a code to the
        // trusted device. ipatool has no mapping for that response and reports its catch-all
        // "something went wrong".
        //
        // The signed backend (ipatool-rs) is shipped alongside and does the handshake, so
        // move onto it and start over rather than asking the user for a code that Apple was
        // never asked to send.
        if (!first.Success
            && !_tools.UseBetaAppleAuthentication
            && IsUnmappedAppleFailure(first.CombinedOutput)
            && File.Exists(_tools.BetaIpatoolPath))
        {
            AppLog.Warn("Login: Apple rejected the unsigned backend; retrying with the SAP-signed one.");
            _tools.UseBetaAppleAuthentication = true;
            AuthBackendSwitched?.Invoke(this, true);
            _tools.EnsureFolders();

            try
            {
                first = await RunLoginAsync(email, password, authCode: null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Error("Login step 1 (SAP) threw.", ex); return AuthResult.Fail(ClassifyException(ex), ex.Message); }

            if (first.Success)
            {
                AppLog.Info("Login: succeeded on the SAP-signed backend without 2FA.");
                return Complete(ParseAccount(first.CombinedOutput));
            }
        }

        // Not a 2FA request -> real failure (bad password, iCloud missing, etc.).
        if (!RequiresTwoFactor(first.CombinedOutput))
        {
            var errText = ExtractError(first.CombinedOutput);
            AppLog.Warn($"Login failed (not a 2FA prompt): {errText}");

            // Special case: anisette says iCloud is not installed.
            // Return a typed result so the UI can offer switching to v2.
            if (IsICloudNotFoundError(first.CombinedOutput))
                return AuthResult.ICloudMissing(errText);

            if (IsSessionExpiredError(first.CombinedOutput))
                return AuthResult.Expired(errText);

            return AuthResult.Fail(Classify(first.CombinedOutput), errText);
        }

        // ---- Step 2: get the code Apple just sent and retry with --auth-code. -------
        AppLog.Info("Login: the backend requested a 2FA code; prompting the user.");
        if (twoFactorProvider is null)
            return AuthResult.NeedTwoFactor();

        var code = await twoFactorProvider(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(code))
        {
            AppLog.Info("Login: 2FA entry cancelled by the user.");
            return AuthResult.Fail(AuthFailureReason.Cancelled);
        }

        AppLog.Info("Login: step 2 (with 2FA code).");
        ProcessResult second;
        try
        {
            second = await RunLoginAsync(email, password, code.Trim(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Error("Login step 2 threw.", ex); return AuthResult.Fail(ClassifyException(ex), ex.Message); }

        if (second.Success)
        {
            AppLog.Info("Login: succeeded after 2FA.");
            return Complete(ParseAccount(second.CombinedOutput));
        }

        // Wrong/expired code -> a clearer message when ipatool says so.
        var lower = second.CombinedOutput.ToLowerInvariant();

        // Apple answers a wrong password and a wrong code with the same BadLogin, which the
        // SAP backend prints as "login rejected; check your password and 2FA code". Calling
        // that a bad code sent everyone who mistyped a password back for another code that
        // was never going to help, so the ambiguity is passed on to the user instead.
        if (lower.Contains("check your password and 2fa")
            || lower.Contains("password may be wrong")
            || (lower.Contains("rejected") && lower.Contains("password")))
            return AuthResult.Fail(AuthFailureReason.WrongCodeOrPassword, ExtractError(second.CombinedOutput));

        if (lower.Contains("invalid credentials"))
            return AuthResult.Fail(AuthFailureReason.BadCredentials, ExtractError(second.CombinedOutput));

        if (lower.Contains("rejected") || lower.Contains("invalid") || RequiresTwoFactor(second.CombinedOutput))
            return AuthResult.Fail(AuthFailureReason.WrongCode, ExtractError(second.CombinedOutput));

        return AuthResult.Fail(Classify(second.CombinedOutput), ExtractError(second.CombinedOutput));

        AuthResult Complete(AccountInfo? acc)
        {
            acc ??= new AccountInfo { Email = email };
            if (string.IsNullOrEmpty(acc.Email))
                acc = new AccountInfo { Email = email, Name = acc.Name };
            CurrentAccount = acc;
            SignedInAtUtc = DateTime.UtcNow;

            // Remember the credentials for silent re-authentication (see
            // TryReauthenticateAsync). Kept in memory only, for this process: a token that
            // Apple expires mid-queue can then be renewed without stopping to ask, while
            // closing the app still forgets the password.
            _reauth = new ReauthCredentials(email, password);

            AccountChanged?.Invoke(this, acc);
            return AuthResult.Ok(acc);
        }
    }

    /// <summary>
    /// Runs a single "auth login" (optionally with a 2FA code). The bundled ipatool
    /// legacy fork exposes only --format and --keychain-passphrase as global flags;
    /// ipatool-rs additionally receives --non-interactive. In both cases stdin is
    /// closed so authentication can never hang on a hidden console prompt.
    /// </summary>
    private async Task<ProcessResult> RunLoginAsync(string email, string password, string? authCode, CancellationToken ct)
    {
        var args = new List<string> { "auth", "login" };
        if (_tools.UseBetaAppleAuthentication)
        {
            // ipatool-rs intentionally exposes no short aliases for credentials.
            args.AddRange(new[] { "--email", email, "--password", password });
        }
        else
        {
            args.AddRange(new[] { "-e", email, "-p", password });
        }
        args.AddRange(new[]
        {
            "--keychain-passphrase", ActiveKeychainPassphrase,
            "--format", "json",
        });
        if (!string.IsNullOrWhiteSpace(authCode))
        {
            args.Add("--auth-code");
            args.Add(authCode!.Trim());
        }

        const int maxAttempts = 3;
        ProcessResult? result = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            // Sweep cookies first; if retrying, force-purge to clear any poisoned sessions.
            IpatoolProfile.RepairCookieJar(_tools, force: attempt > 1);

            result = await _runner.RunAsync(
                _tools.IpatoolPath,
                args,
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);

            if (result.Success || RequiresTwoFactor(result.CombinedOutput))
                return result;

            var isCookieFailure = IpatoolProfile.IsCookieJarFailure(result.CombinedOutput);
            var isTransientFailure = IpatoolProfile.IsTransientAuthFailure(result.CombinedOutput);

            if ((isCookieFailure || isTransientFailure) && attempt < maxAttempts)
            {
                var delayMs = attempt * 2000;
                var reason = isCookieFailure ? "damaged cookie jar" : "transient network/gateway error";
                AppLog.Warn($"Login attempt {attempt} failed ({reason}); resetting cookies and retrying in {delayMs}ms...");

                IpatoolProfile.RepairCookieJar(_tools, force: true);
                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return result;
                }
                continue;
            }

            break;
        }

        return result!;
    }

    /// <summary>
    /// Checks for an existing saved session (~/.ipatool keychain). Returns account
    /// info when a valid session exists, allowing the UI to skip the login screen.
    /// </summary>
    public async Task<AccountInfo?> TryRestoreSessionAsync(CancellationToken ct = default)
    {
        try
        {
            IpatoolProfile.RepairCookieJar(_tools);

            var result = await _runner.RunAsync(
                _tools.IpatoolPath,
                new[] { "auth", "info", "--keychain-passphrase", ActiveKeychainPassphrase,
                        "--format", "json" },
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);

            // The keychain file exists but is unprotected / created with a different
            // passphrase -> treat as "not logged in" so the UI shows the login screen.
            if (!result.Success || IsSessionExpiredError(result.CombinedOutput))
            {
                CurrentAccount = null;
                return null;
            }

            var account = ParseAccount(result.CombinedOutput);
            if (account is not null)
            {
                CurrentAccount = account;
                AccountChanged?.Invoke(this, account);
            }
            return account;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    /// <summary>Signs out and clears the stored session.</summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try
        {
            IpatoolProfile.RepairCookieJar(_tools);

            await _runner.RunAsync(
                _tools.IpatoolPath,
                new[] { "auth", "revoke", "--keychain-passphrase", ActiveKeychainPassphrase,
                        "--format", "json" },
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);
        }
        finally
        {
            CurrentAccount = null;
            SignedInAtUtc = null;

            // Signing out must also forget the password, or a later expiry would silently
            // sign the user back into the account they just left.
            _reauth = null;

            AccountChanged?.Invoke(this, null);
        }
    }

    // ---- Parsing helpers ----

    private static AccountInfo? ParseAccount(string output)
    {
        // ipatool-rs prints pretty (multi-line) JSON and returns the account object
        // directly. Parse that complete document before trying the legacy JSON-lines
        // envelopes used by the Go backends.
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var document = JsonDocument.Parse(output[start..(end + 1)]);
                var root = document.RootElement;
                var account = root.TryGetProperty("account", out var nested) ? nested : root;
                var email = account.TryGetProperty("email", out var emailElement)
                    ? emailElement.GetString()
                    : null;
                var name = account.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(email))
                    return new AccountInfo { Email = email!, Name = name ?? "" };
            }
            catch (JsonException)
            {
                // Fall through to the legacy line-by-line parser.
            }
        }

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{'))
            {
                // Text format from "ipatool auth info": e.g. "email=user@example.com name=..."
                var m = EmailRegex().Match(line);
                if (m.Success)
                    return new AccountInfo { Email = m.Groups[1].Value.Trim() };
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                // ipatool auth info: { "success": true, "account": { "email": ..., "name": ... } }
                if (root.TryGetProperty("account", out var acc))
                {
                    var email = acc.TryGetProperty("email", out var e) ? e.GetString() : null;
                    var name = acc.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (!string.IsNullOrEmpty(email))
                        return new AccountInfo { Email = email!, Name = name ?? "" };
                }

                // ipatool auth login: { "email": ..., "name": ..., "success": true }
                if (root.TryGetProperty("email", out var e2))
                {
                    var email = e2.GetString();
                    var name = root.TryGetProperty("name", out var n2) ? n2.GetString() : null;
                    if (!string.IsNullOrEmpty(email))
                        return new AccountInfo { Email = email!, Name = name ?? "" };
                }
            }
            catch (JsonException)
            {
                // Not a JSON line; keep scanning.
            }
        }
        return null;
    }

    [GeneratedRegex(@"\b(?:session|token)\s+(?:is\s+|has\s+(?:been\s+)?|already\s+)?expired\b", RegexOptions.IgnoreCase)]
    private static partial Regex TokenOrSessionExpiredRegex();

    [GeneratedRegex(@"(?:failure[-_\s]?type|error[-_\s]?code|status[-_\s]?code|\bcode)[""']?\s*[:=]?\s*[""']?2034\b", RegexOptions.IgnoreCase)]
    private static partial Regex Contextual2034Regex();

    [GeneratedRegex(@"(?:status(?:[-_\s]?code)?[""']?\s*[:=]?\s*[""']?(?:401|403)\b(?!\s*(?:kb|mb|gb|b/s|bytes|ms|s\b))|http(?:/\d(?:\.\d)?)?\s+(?:401|403)\b|\b(?:401\s+unauthorized|403\s+forbidden)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex StoreAuthStatusRegex();

    /// <summary>
    /// True when ipatool says the keychain/account file is not protected or the
    /// session/token is no longer valid. Safe to call during interactive login because
    /// it deliberately excludes messages like "Your password has changed." and HTTP 401/403
    /// that can occur on a real login rejection; use <see cref="IsStoreSessionExpiredError"/>
    /// for post-login store commands (purchase, download, list-purchases, list-versions).
    /// Messages observed:
    ///   "account file is not protected. Please run 'auth login' again."
    ///   "not logged in"
    ///   "password token is expired" / "passwordTokenExpired"
    ///   "Sign in to the iTunes Store"
    ///   "failureType 2034"
    /// </summary>
    public static bool IsSessionExpiredError(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;

        var lower = output.ToLowerInvariant();
        return lower.Contains("account file is not protected")
            || lower.Contains("not logged in")
            || lower.Contains("please run 'auth login'")
            || lower.Contains("please run \"auth login\"")
            // ipatool's wording once Apple has invalidated the stored token. This is the form
            // users actually hit, because "auth info" only reads the local keychain and never
            // asks Apple: the app keeps showing a signed-in account long after the token
            // behind it died, and a download is the first thing that finds out.
            || lower.Contains("password token is expired")
            || lower.Contains("password token has expired")
            || lower.Contains("passwordtokenexpired")
            || lower.Contains("sign in to the itunes store")
            || TokenOrSessionExpiredRegex().IsMatch(output)
            || Contextual2034Regex().IsMatch(output);
    }

    /// <summary>
    /// True when a post-login App Store command (purchase, download, list-purchases,
    /// list-versions) failed because Apple rejected the stored session or token.
    /// Includes all signatures from <see cref="IsSessionExpiredError"/> plus store-only
    /// rejections such as "Your password has changed." and HTTP 401/403.
    /// </summary>
    public static bool IsStoreSessionExpiredError(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        if (IsSessionExpiredError(output)) return true;

        var lower = output.ToLowerInvariant();
        return lower.Contains("your password has changed")
            || StoreAuthStatusRegex().IsMatch(output);
    }

    /// <summary>
    /// Drops the cached account after something that talks to Apple reported the session
    /// dead, without running "auth revoke".
    ///
    /// Needed because the cached account comes from the local keychain, which stays readable
    /// after Apple stops honouring the token in it. Leaving it in place let the window go on
    /// naming a signed-in Apple ID while every download failed asking the user to sign in —
    /// the contradiction that made the message look like a bug rather than an instruction.
    /// The keychain is deliberately left alone so a fresh login can reuse it.
    /// </summary>
    public void InvalidateSession()
    {
        if (CurrentAccount is null) return;

        // Log how long the token actually survived. "Sometimes I have to sign in again"
        // is impossible to act on without this: a token dying after minutes points at the
        // keychain passphrase or anisette, whereas one dying after hours or days is simply
        // Apple's normal expiry and argues for re-authenticating silently instead.
        var age = SignedInAtUtc is { } since
            ? $" after {(DateTime.UtcNow - since).TotalMinutes:F0} min"
            : "";

        AppLog.Warn($"Apple rejected the active session{age}; clearing the cached account.");
        CurrentAccount = null;
        AccountChanged?.Invoke(this, null);
    }

    /// <summary>
    /// When the current session was established, used to report how long a token lasted
    /// before Apple rejected it. Null after a restore from the keychain, where the
    /// original sign-in time is not recorded anywhere.
    /// </summary>
    public DateTime? SignedInAtUtc { get; private set; }

    /// <summary>
    /// Credentials for silent re-authentication, held for the lifetime of the process only.
    ///
    /// Deliberately not persisted. Writing the password to disk (even DPAPI-encrypted)
    /// would make an Apple ID password recoverable by anything running as this user, which
    /// is a poor trade for saving one prompt; ipatool's own keychain already covers the
    /// across-restarts case. This exists for the case the user actually hits: a token that
    /// dies in the middle of a session, where the password is still known because they
    /// typed it minutes ago.
    /// </summary>
    private sealed record ReauthCredentials(string Email, string Password);

    private ReauthCredentials? _reauth;

    /// <summary>
    /// True when a silent re-login can be attempted without asking the user anything.
    /// </summary>
    public bool CanReauthenticate => _reauth is not null;

    /// <summary>
    /// Signs in again with the credentials from this session's sign-in, for use when Apple
    /// expired the token while the app was running.
    ///
    /// Returns true only on a clean success. Anything that needs the user — a 2FA code, a
    /// changed password — returns false, and the caller falls back to the normal
    /// "please sign in again" path: no <c>twoFactorProvider</c> is passed, precisely so
    /// that this can never put a dialog on screen behind the user's back.
    /// </summary>
    public async Task<bool> TryReauthenticateAsync(CancellationToken ct = default)
    {
        var creds = _reauth;
        if (creds is null) return false;

        AppLog.Info("The active Apple session expired; signing in again silently.");

        try
        {
            var result = await LoginAsync(creds.Email, creds.Password, twoFactorProvider: null, ct)
                .ConfigureAwait(false);

            if (result.Success)
            {
                AppLog.Info("Silent re-authentication succeeded; continuing.");
                return true;
            }

            // Apple wants a code (or the password no longer works): that needs the user, so
            // stop trying and drop the stored credentials rather than retrying in a loop.
            AppLog.Warn($"Silent re-authentication did not succeed ({result.Reason}); " +
                        "the user will be asked to sign in.");
            _reauth = null;
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Error("Silent re-authentication threw.", ex);
            return false;
        }
    }

    /// <summary>
    /// True when anisette exits with "iCloud Not Found" — ipatool v3 requires
    /// Apple iCloud for Windows to be installed locally.
    /// Messages observed:
    ///   "iCloud Not Found (1)"
    ///   "anisette exited with code 1"
    /// </summary>
    public static bool IsICloudNotFoundError(string output)
    {
        var lower = output.ToLowerInvariant();
        return lower.Contains("icloud not found")
            || (lower.Contains("anisette") && lower.Contains("code 1"));
    }

    /// <summary>
    /// True when ipatool reports that a 2FA code is needed. The bundled fork prints:
    /// "Error: two-factor auth code required. Retry with --auth-code CODE"
    /// (and, in other spots, "auth code is required" / "Enter 2FA code:").
    /// </summary>
    private static bool RequiresTwoFactor(string output)
    {
        var lower = output.ToLowerInvariant();
        return lower.Contains("two-factor auth code required")
            || lower.Contains("auth code is required")
            || lower.Contains("--auth-code")
            || lower.Contains("enter 2fa code")
            || (lower.Contains("2fa") && lower.Contains("required"))
            || (lower.Contains("two-factor") && lower.Contains("required"));
    }

    /// <summary>
    /// True when ipatool fell back to its catch-all error because Apple sent a response it
    /// has no mapping for ("something went wrong"). It says nothing about what failed, so it
    /// must never be reported as a bad password - the same output covers a pending 2FA
    /// challenge.
    /// </summary>
    public static bool IsUnmappedAppleFailure(string output)
    {
        var lower = output.ToLowerInvariant();
        return lower.Contains("something went wrong")
            || lower.Contains("unknown error occurred")
            || lower.Contains("an unknown error");
    }

    /// <summary>
    /// Maps raw ipatool/Apple output onto a <see cref="AuthFailureReason"/>. Matching is
    /// done on substrings because the fork prints Apple's own wording verbatim and there
    /// is no machine-readable error code to key on.
    /// </summary>
    public static AuthFailureReason Classify(string output)
    {
        var lower = output.ToLowerInvariant();

        if (IsICloudNotFoundError(output)) return AuthFailureReason.ICloudNotFound;
        if (IsSessionExpiredError(output)) return AuthFailureReason.SessionExpired;

        if (lower.Contains("too many") || lower.Contains("try again later") || lower.Contains("-20301")
            || lower.Contains("temporarily locked out") || lower.Contains("rate limit"))
            return AuthFailureReason.RateLimited;

        if (lower.Contains("account disabled") || lower.Contains("disabled") || lower.Contains("locked") || lower.Contains("appleid.apple.com")
            || lower.Contains("-20209"))
            return AuthFailureReason.AccountLocked;

        // "invalid credentials" is the SAP backend's wording for Apple failure type -5000,
        // which Apple only returns for a genuinely wrong email/password pair. Without it this
        // landed in the catch-all and was reported as a tool failure.
        if (lower.Contains("incorrect") || lower.Contains("bad credentials") || lower.Contains("wrong password")
            || lower.Contains("invalid password") || lower.Contains("invalid credentials")
            || lower.Contains("authentication failed")
            || lower.Contains("-20101") || lower.Contains("unauthorized"))
            return AuthFailureReason.BadCredentials;

        if (lower.Contains("no such host") || lower.Contains("dial tcp") || lower.Contains("i/o timeout")
            || lower.Contains("timeout") || lower.Contains("timed out") || lower.Contains("connection refused")
            || lower.Contains("connection reset") || lower.Contains("tls handshake")
            || lower.Contains("network is unreachable") || lower.Contains("eof")
            || lower.Contains("invalid type: string \"<html>\"") || lower.Contains("invalid type: string '<html>'")
            || lower.Contains("<html>") || lower.Contains("504 gateway") || lower.Contains("502 bad gateway")
            || lower.Contains("503 service unavailable"))
            return AuthFailureReason.Network;

        if (lower.Contains("is not recognized") || lower.Contains("cannot find the file")
            || lower.Contains("no such file") || lower.Contains("access is denied")
            || lower.Contains("permission denied"))
            return AuthFailureReason.ToolFailure;

        if (lower.Contains("status=301") || lower.Contains("status=204") || lower.Contains("store amd")
            || lower.Contains("native store authentication"))
            return AuthFailureReason.AppleProtocolOverhaul;

        return AuthFailureReason.Unknown;
    }

    /// <summary>Classifies an exception thrown while starting or driving ipatool.</summary>
    private static AuthFailureReason ClassifyException(Exception ex) => ex switch
    {
        TimeoutException                                     => AuthFailureReason.Network,
        HttpRequestException                                 => AuthFailureReason.Network,
        System.Net.Sockets.SocketException                    => AuthFailureReason.Network,
        System.ComponentModel.Win32Exception                  => AuthFailureReason.ToolFailure,
        FileNotFoundException or DirectoryNotFoundException   => AuthFailureReason.ToolFailure,
        UnauthorizedAccessException                           => AuthFailureReason.ToolFailure,
        _                                                     => Classify(ex.Message),
    };

    private static string ExtractError(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var err))
                    return err.GetString() ?? line;
            }
            catch (JsonException) { }
        }

        // Text output: return the last non-empty line (usually the error message).
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[^1] : "Unknown authentication error";
    }
}
