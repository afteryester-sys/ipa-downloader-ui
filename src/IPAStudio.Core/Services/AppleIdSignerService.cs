using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Diagnostics;

namespace IPAStudio.Core.Services;

/// <summary>Outcome of a <c>plumesign</c> Apple ID login or signing action.</summary>
public sealed record AppleIdSignResult(
    bool Success,
    bool NeedsTwoFactor = false,
    string? SignedIpaPath = null,
    string? Error = null,
    string? LogOutput = null);

/// <summary>
/// Wraps the standalone Windows <c>plumesign.exe</c> binary from <c>khcrysalis/PlumeImpactor</c>
/// (MIT, Rust) to sign and install custom/self-written IPA files using a free or paid Apple ID
/// (7-day free certificate or 1-year paid developer certificate).
/// </summary>
public sealed class AppleIdSignerService
{
    private const string PlumesignReleaseDownloadUrl =
        "https://github.com/khcrysalis/PlumeImpactor/releases/download/v2.7.3/plumesign-windows-x86_64.exe";

    private readonly string _localDir;
    private readonly string _accountsJsonPath;
    private string? _cachedPath;
    private bool _pathChecked;

    public AppleIdSignerService()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _localDir = Path.Combine(localAppData, "IPAStudio", "tools", "plumesign");

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _accountsJsonPath = Path.Combine(appData, "PlumeImpactor", "accounts.json");
    }

    /// <summary>Returns the cached path to <c>plumesign.exe</c>, or null if not installed yet.</summary>
    public string? FindPlumesignPath(bool forceRefresh = false)
    {
        if (_pathChecked && !forceRefresh)
            return _cachedPath != null && File.Exists(_cachedPath) ? _cachedPath : null;

        _pathChecked = true;
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "tools", "plumesign", "plumesign.exe"),
            Path.Combine(baseDir, "tools", "plumesign.exe"),
            Path.Combine(_localDir, "plumesign.exe"),
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                _cachedPath = candidate;
                return candidate;
            }
        }

        _cachedPath = null;
        return null;
    }

    /// <summary>Downloads <c>plumesign-windows-x86_64.exe</c> into <c>%LocalAppData%\IPAStudio\tools\plumesign\plumesign.exe</c>.</summary>
    public async Task<(bool Ok, string? Path, string? Error)> DownloadPlumesignAsync(
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(_localDir);
            var destExe = Path.Combine(_localDir, "plumesign.exe");
            var tempExe = destExe + ".part";

            status?.Report("Скачивание plumesign (10.3 МБ)…");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "IPAStudio");

            using var resp = await http.GetAsync(PlumesignReleaseDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength ?? -1;
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = File.Create(tempExe))
            {
                var buf = new byte[64 * 1024];
                long downloaded = 0;
                int read;
                while ((read = await netStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    if (total > 0)
                        status?.Report($"Скачивание plumesign: {downloaded * 100 / total}%");
                }
            }

            File.Move(tempExe, destExe, overwrite: true);
            _cachedPath = destExe;
            _pathChecked = true;
            return (true, destExe, null);
        }
        catch (OperationCanceledException)
        {
            return (false, null, "Загрузка отменена.");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AppleIdSignerService: download failed: {ex.Message}");
            return (false, null, ex.Message);
        }
    }

    /// <summary>Reads the currently selected Apple ID email from <c>%APPDATA%\PlumeImpactor\accounts.json</c>.</summary>
    public string? GetSavedAccountEmail()
    {
        try
        {
            if (!File.Exists(_accountsJsonPath)) return null;
            var json = File.ReadAllText(_accountsJsonPath);
            return ParseSelectedAccountEmail(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Pure JSON parser for PlumeImpactor's <c>accounts.json</c>.</summary>
    public static string? ParseSelectedAccountEmail(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("selected_account", out var sel) && sel.ValueKind == JsonValueKind.String)
            {
                var s = sel.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            if (root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in accounts.EnumerateObject())
                    if (!string.IsNullOrWhiteSpace(prop.Name)) return prop.Name;
            }
            if (root.TryGetProperty("accounts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String)
                    {
                        var e = em.GetString();
                        if (!string.IsNullOrWhiteSpace(e)) return e;
                    }
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Runs <c>plumesign account login</c> (supports optional 2FA code piped to stdin).</summary>
    public async Task<AppleIdSignResult> LoginAsync(
        string email,
        string password,
        string? twoFactorCode = null,
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var exe = FindPlumesignPath();
        if (exe is null)
            return new AppleIdSignResult(false, Error: "plumesign.exe не найден. Нажмите «Скачать plumesign».");
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
            return new AppleIdSignResult(false, Error: "Введите Apple ID и пароль.");

        status?.Report("Вход в Apple ID…");
        var args = $"account login -u \"{EscapeArg(email.Trim())}\" -p \"{EscapeArg(password)}\"";

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить plumesign.exe.");
            var sb = new StringBuilder();
            var needs2Fa = false;
            var codeSent = false;

            var readOut = Task.Run(async () =>
            {
                var buf = new char[256];
                while (true)
                {
                    var n = await proc.StandardOutput.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    var chunk = new string(buf, 0, n);
                    lock (sb) sb.Append(chunk);

                    if (LooksLikeTwoFactorPrompt(chunk) || LooksLikeTwoFactorPrompt(sb.ToString()))
                    {
                        if (!string.IsNullOrWhiteSpace(twoFactorCode) && !codeSent)
                        {
                            codeSent = true;
                            await proc.StandardInput.WriteLineAsync(twoFactorCode.Trim()).ConfigureAwait(false);
                            await proc.StandardInput.FlushAsync().ConfigureAwait(false);
                        }
                        else if (!codeSent)
                        {
                            needs2Fa = true;
                            try { proc.Kill(entireProcessTree: true); } catch { }
                            break;
                        }
                    }
                }
            }, ct);

            var readErr = proc.StandardError.ReadToEndAsync(ct);

            try { await proc.WaitForExitAsync(ct).ConfigureAwait(false); } catch { }
            try { await readOut.ConfigureAwait(false); } catch { }
            var errText = "";
            try { errText = await readErr.ConfigureAwait(false); } catch { }

            if (needs2Fa)
                return new AppleIdSignResult(false, NeedsTwoFactor: true, Error: "Введите 6-значный код подтверждения Apple (2FA) и нажмите «Войти».");

            var log = $"{sb}\n{errText}".Trim();
            if (proc.ExitCode == 0 || !string.IsNullOrWhiteSpace(GetSavedAccountEmail()))
                return new AppleIdSignResult(true, LogOutput: log);

            var cleanErr = string.IsNullOrWhiteSpace(errText) ? sb.ToString().Trim() : errText.Trim();
            return new AppleIdSignResult(false, Error: TruncateTail(cleanErr, 320), LogOutput: log);
        }
        catch (OperationCanceledException)
        {
            return new AppleIdSignResult(false, Error: "Вход отменён.");
        }
        catch (Exception ex)
        {
            return new AppleIdSignResult(false, Error: ex.Message);
        }
    }

    public async Task<bool> LogoutAsync(CancellationToken ct = default)
    {
        var exe = FindPlumesignPath();
        if (exe is null) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "account logout",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Signs <paramref name="sourceIpaPath"/> with the saved Apple ID and installs it directly
    /// onto <paramref name="targetUdid"/> over USB or Wi-Fi.
    /// </summary>
    public async Task<AppleIdSignResult> SignAndInstallAsync(
        string sourceIpaPath,
        string? targetUdid,
        string? customBundleId = null,
        string? customDisplayName = null,
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var exe = FindPlumesignPath();
        if (exe is null)
            return new AppleIdSignResult(false, Error: "plumesign.exe не найден. Нажмите «Скачать plumesign».");
        if (string.IsNullOrWhiteSpace(sourceIpaPath) || !File.Exists(sourceIpaPath))
            return new AppleIdSignResult(false, Error: "Файл .ipa не найден.");

        var args = new StringBuilder();
        args.Append($"sign -p \"{EscapeArg(sourceIpaPath)}\" --apple-id ");
        if (!string.IsNullOrWhiteSpace(customBundleId))
            args.Append($"--custom-identifier \"{EscapeArg(customBundleId.Trim())}\" ");
        if (!string.IsNullOrWhiteSpace(customDisplayName))
            args.Append($"--custom-name \"{EscapeArg(customDisplayName.Trim())}\" ");

        string? outPath = null;
        if (!string.IsNullOrWhiteSpace(targetUdid))
        {
            args.Append($"--register-and-install --udid \"{EscapeArg(targetUdid.Trim())}\"");
            status?.Report("Подпись через Apple ID и установка на iPhone…");
        }
        else
        {
            var outDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "IPAStudio", "signed_ipas");
            Directory.CreateDirectory(outDir);
            outPath = Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(sourceIpaPath)}_appleid_{DateTime.Now:yyyyMMdd_HHmmss}.ipa");
            args.Append($"-o \"{EscapeArg(outPath)}\"");
            status?.Report("Подпись IPA через Apple ID…");
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args.ToString(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить plumesign.exe.");
            var stdOutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stdErrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdOut = await stdOutTask.ConfigureAwait(false);
            var stdErr = await stdErrTask.ConfigureAwait(false);
            var log = $"{stdOut}\n{stdErr}".Trim();

            if (proc.ExitCode == 0)
            {
                status?.Report(targetUdid is not null
                    ? "Готово! Приложение подписано своим Apple ID и установлено."
                    : "Готово! IPA подписан своим Apple ID.");
                return new AppleIdSignResult(true, SignedIpaPath: outPath, LogOutput: log);
            }

            var err = string.IsNullOrWhiteSpace(stdErr) ? stdOut.Trim() : stdErr.Trim();
            AppLog.Warn($"AppleIdSignerService: sign failed ({proc.ExitCode}): {TruncateTail(err, 400)}");
            return new AppleIdSignResult(false, Error: TruncateTail(err, 360), LogOutput: log);
        }
        catch (OperationCanceledException)
        {
            return new AppleIdSignResult(false, Error: "Подпись отменена.");
        }
        catch (Exception ex)
        {
            return new AppleIdSignResult(false, Error: ex.Message);
        }
    }

    public static bool LooksLikeTwoFactorPrompt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("2FA", StringComparison.OrdinalIgnoreCase)
               || text.Contains("two-factor", StringComparison.OrdinalIgnoreCase)
               || text.Contains("verification code", StringComparison.OrdinalIgnoreCase)
               || text.Contains("6-digit", StringComparison.OrdinalIgnoreCase)
               || text.Contains("trusted device", StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeArg(string value) => value.Replace("\"", "\\\"");

    private static string TruncateTail(string value, int maxLen)
        => string.IsNullOrEmpty(value) || value.Length <= maxLen ? value : "…" + value[^maxLen..];
}
