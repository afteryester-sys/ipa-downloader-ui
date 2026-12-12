using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Diagnostics;

namespace IPAStudio.Core.Services;

public enum DataTransferDirection
{
    Incoming,
    Outgoing,
}

public enum DataTransferState
{
    InProgress,
    Completed,
    Failed,
    Cancelled,
}

public sealed record SharedLocalFile(
    string Id,
    string FilePath,
    string FileName,
    long SizeBytes);

public sealed record DataTransferProgressEvent(
    string TransferId,
    string FileName,
    DataTransferDirection Direction,
    long TransferredBytes,
    long TotalBytes,
    double BytesPerSecond,
    DataTransferState State,
    string? SavedPath = null,
    string? ErrorMessage = null);

/// <summary>
/// Embedded zero-privilege HTTP/1.1 file transfer server for the local network (LAN / Wi-Fi).
/// Uses raw <see cref="TcpListener"/> rather than HttpListener so it never requires
/// Windows Administrator / netsh URLACL registration.
/// </summary>
public sealed class LocalWebTransferService : IDisposable
{
    private const int DefaultPort = 8787;
    private const int StreamChunkBytes = 128 * 1024;
    private const int MaxHeaderBytes = 64 * 1024;

    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, SharedLocalFile> _sharedFiles = new(StringComparer.Ordinal);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private string _saveDirectory = GetDefaultSaveDirectory();
    private string _deviceName = Environment.MachineName;

    public bool IsRunning => _listener is not null;
    public int Port { get; private set; }
    public string PrimaryUrl { get; private set; } = string.Empty;
    public IReadOnlyList<string> AllUrls { get; private set; } = Array.Empty<string>();

    public string SaveDirectory
    {
        get => _saveDirectory;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                _saveDirectory = value.Trim();
        }
    }

    public string DeviceName
    {
        get => _deviceName;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                _deviceName = value.Trim();
        }
    }

    public event Action<DataTransferProgressEvent>? TransferUpdated;
    public event Action? SharedFilesChanged;

    public static string GetDefaultSaveDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(profile, "Downloads", "IPA Studio Transfer");
        return downloads;
    }

    public IReadOnlyList<SharedLocalFile> GetSharedFiles()
        => _sharedFiles.Values.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase).ToList();

    public SharedLocalFile? AddSharedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var full = Path.GetFullPath(filePath);
        var existing = _sharedFiles.Values.FirstOrDefault(f =>
            string.Equals(f.FilePath, full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return existing;

        var info = new FileInfo(full);
        var item = new SharedLocalFile(
            Id: Guid.NewGuid().ToString("N")[..12],
            FilePath: full,
            FileName: info.Name,
            SizeBytes: info.Length);

        _sharedFiles[item.Id] = item;
        SharedFilesChanged?.Invoke();
        return item;
    }

    public void RemoveSharedFile(string id)
    {
        if (_sharedFiles.TryRemove(id, out _))
            SharedFilesChanged?.Invoke();
    }

    public void ClearSharedFiles()
    {
        if (_sharedFiles.IsEmpty) return;
        _sharedFiles.Clear();
        SharedFilesChanged?.Invoke();
    }

    /// <summary>
    /// Starts the local HTTP server. Pass <paramref name="preferredPort"/> = 0 to let the OS
    /// assign any ephemeral port (useful for automated tests).
    /// </summary>
    public void Start(int preferredPort = DefaultPort)
    {
        lock (_lifecycleLock)
        {
            if (_listener is not null) return;

            Directory.CreateDirectory(_saveDirectory);

            TcpListener? listener = null;
            var portToTry = preferredPort;
            try
            {
                listener = new TcpListener(IPAddress.Any, portToTry);
                listener.Start();
            }
            catch (SocketException) when (preferredPort > 0)
            {
                // Preferred port is busy — fall back to an ephemeral port.
                listener = new TcpListener(IPAddress.Any, 0);
                listener.Start();
            }

            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var ips = DiscoverLocalIpv4Addresses();
            var urls = ips.Select(ip => $"http://{ip}:{Port}").ToList();
            if (urls.Count == 0)
                urls.Add($"http://127.0.0.1:{Port}");

            AllUrls = urls;
            PrimaryUrl = urls[0];

            _cts = new CancellationTokenSource();
            _listener = listener;
            var ct = _cts.Token;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, ct), ct);

            AppLog.Info($"LocalWebTransfer: started on {PrimaryUrl} (all: {string.Join(", ", AllUrls)})");
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_lifecycleLock)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            _acceptTask = null;
            Port = 0;
            PrimaryUrl = string.Empty;
            AllUrls = Array.Empty<string>();
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }
        AppLog.Info("LocalWebTransfer: stopped.");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 60_000;
            client.SendTimeout = 60_000;

            using var stream = client.GetStream();
            try
            {
                var headerResult = await ReadHttpHeaderAsync(stream, ct).ConfigureAwait(false);
                if (headerResult is null) return;

                var (method, rawTarget, headers, leftover) = headerResult.Value;
                var path = rawTarget.Split('?', 2)[0];

                if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteSimpleResponseAsync(stream, 204, "No Content", "text/plain", Array.Empty<byte>(), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    (path == "/" || path == "/index.html"))
                {
                    var html = Encoding.UTF8.GetBytes(BuildWebPageHtml(_deviceName));
                    await WriteSimpleResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", html, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && path == "/api/info")
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        deviceName = _deviceName,
                        files = GetSharedFiles().Select(f => new
                        {
                            id = f.Id,
                            name = f.FileName,
                            size = f.SizeBytes,
                        }),
                    });
                    await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", payload, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    path.StartsWith("/api/download/", StringComparison.Ordinal))
                {
                    var id = Uri.UnescapeDataString(path["/api/download/".Length..]);
                    await HandleDownloadAsync(stream, id, headers, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && path == "/api/upload")
                {
                    await HandleUploadAsync(stream, headers, leftover, ct).ConfigureAwait(false);
                    return;
                }

                await WriteSimpleResponseAsync(
                    stream, 404, "Not Found", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Not found"), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                AppLog.Info($"LocalWebTransfer: request error ({ex.Message})");
            }
        }
    }

    private async Task HandleDownloadAsync(
        NetworkStream stream,
        string fileId,
        Dictionary<string, string> headers,
        CancellationToken ct)
    {
        if (!_sharedFiles.TryGetValue(fileId, out var shared) || !File.Exists(shared.FilePath))
        {
            await WriteSimpleResponseAsync(
                stream, 404, "Not Found", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("File not found"), ct).ConfigureAwait(false);
            return;
        }

        var fileInfo = new FileInfo(shared.FilePath);
        var totalLength = fileInfo.Length;
        long rangeStart = 0;
        long rangeEnd = totalLength - 1;
        var isPartial = false;

        if (totalLength > 0 &&
            headers.TryGetValue("range", out var rangeHeader) &&
            rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
            var dash = spec.IndexOf('-');
            if (dash >= 0)
            {
                var startStr = spec[..dash].Trim();
                var endStr = spec[(dash + 1)..].Trim();
                if (long.TryParse(startStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStart))
                {
                    rangeStart = Math.Clamp(parsedStart, 0, Math.Max(0, totalLength - 1));
                    if (long.TryParse(endStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedEnd))
                        rangeEnd = Math.Clamp(parsedEnd, rangeStart, totalLength - 1);
                    isPartial = true;
                }
            }
        }

        var contentLength = totalLength == 0 ? 0 : (rangeEnd - rangeStart + 1);
        var encodedName = Uri.EscapeDataString(shared.FileName);
        var asciiFallback = SanitizeAsciiHeaderFileName(shared.FileName);

        var sb = new StringBuilder();
        sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append("Content-Type: application/octet-stream\r\n");
        sb.Append($"Content-Disposition: attachment; filename=\"{asciiFallback}\"; filename*=UTF-8''{encodedName}\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (isPartial)
            sb.Append($"Content-Range: bytes {rangeStart}-{rangeEnd}/{totalLength}\r\n");
        sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("Connection: close\r\n\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        var transferId = Guid.NewGuid().ToString("N")[..12];
        var sw = Stopwatch.StartNew();
        long sent = 0;
        long lastReportMs = 0;

        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            transferId, shared.FileName, DataTransferDirection.Outgoing,
            0, contentLength, 0, DataTransferState.InProgress, shared.FilePath));

        try
        {
            await using var fs = new FileStream(
                shared.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                StreamChunkBytes, useAsync: true);
            if (rangeStart > 0)
                fs.Seek(rangeStart, SeekOrigin.Begin);

            var buffer = new byte[StreamChunkBytes];
            long remaining = contentLength;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read <= 0) break;

                await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                sent += read;
                remaining -= read;

                var nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 150)
                {
                    lastReportMs = nowMs;
                    var bps = nowMs > 0 ? sent * 1000.0 / nowMs : 0;
                    TransferUpdated?.Invoke(new DataTransferProgressEvent(
                        transferId, shared.FileName, DataTransferDirection.Outgoing,
                        sent, contentLength, bps, DataTransferState.InProgress, shared.FilePath));
                }
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
            var finalBps = sw.Elapsed.TotalSeconds > 0.01 ? sent / sw.Elapsed.TotalSeconds : sent;
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, shared.FileName, DataTransferDirection.Outgoing,
                sent, contentLength, finalBps, DataTransferState.Completed, shared.FilePath));
        }
        catch (Exception ex)
        {
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, shared.FileName, DataTransferDirection.Outgoing,
                sent, contentLength, 0, DataTransferState.Failed, shared.FilePath, ex.Message));
            throw;
        }
    }

    private async Task HandleUploadAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        ReadOnlyMemory<byte> leftover,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("content-length", out var lenStr) ||
            !long.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLength) ||
            contentLength < 0)
        {
            await WriteSimpleResponseAsync(
                stream, 411, "Length Required", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"error\":\"Missing Content-Length\"}"), ct).ConfigureAwait(false);
            return;
        }

        var rawName = headers.TryGetValue("x-file-name", out var fnHeader) && !string.IsNullOrWhiteSpace(fnHeader)
            ? Uri.UnescapeDataString(fnHeader)
            : $"upload-{DateTime.Now:yyyyMMdd-HHmmss}.bin";

        var safeName = SanitizeFileName(rawName);
        Directory.CreateDirectory(_saveDirectory);
        var finalPath = GetUniqueFilePath(_saveDirectory, safeName);
        var partPath = finalPath + ".part";
        var transferId = Guid.NewGuid().ToString("N")[..12];

        var sw = Stopwatch.StartNew();
        long received = 0;
        long lastReportMs = 0;

        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
            0, contentLength, 0, DataTransferState.InProgress, finalPath));

        try
        {
            await using (var fs = new FileStream(
                partPath, FileMode.Create, FileAccess.Write, FileShare.None,
                StreamChunkBytes, useAsync: true))
            {
                if (leftover.Length > 0)
                {
                    var take = (int)Math.Min(leftover.Length, contentLength);
                    if (take > 0)
                    {
                        await fs.WriteAsync(leftover[..take], ct).ConfigureAwait(false);
                        received += take;
                    }
                }

                var buffer = new byte[StreamChunkBytes];
                while (received < contentLength)
                {
                    var toRead = (int)Math.Min(buffer.Length, contentLength - received);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read <= 0)
                        throw new IOException("Client disconnected before upload completed.");

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;

                    var nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150)
                    {
                        lastReportMs = nowMs;
                        var bps = nowMs > 0 ? received * 1000.0 / nowMs : 0;
                        TransferUpdated?.Invoke(new DataTransferProgressEvent(
                            transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                            received, contentLength, bps, DataTransferState.InProgress, finalPath));
                    }
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(partPath, finalPath, overwrite: true);

            var finalBps = sw.Elapsed.TotalSeconds > 0.01 ? received / sw.Elapsed.TotalSeconds : received;
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, contentLength, finalBps, DataTransferState.Completed, finalPath));

            var resp = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ok = true,
                fileName = Path.GetFileName(finalPath),
                size = received,
            });
            await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", resp, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, contentLength, 0, DataTransferState.Failed, finalPath, ex.Message));
            throw;
        }
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, ReadOnlyMemory<byte> Leftover)?> ReadHttpHeaderAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        int headerEnd = -1;

        while (ms.Length < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) return null;

            ms.Write(buffer, 0, read);
            headerEnd = IndexOfHeaderTerminator(ms.GetBuffer(), (int)ms.Length);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        var totalBytes = (int)ms.Length;
        var raw = ms.GetBuffer();
        var headerText = Encoding.ASCII.GetString(raw, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var requestParts = lines[0].Split(' ', 3);
        if (requestParts.Length < 2) return null;

        var method = requestParts[0];
        var target = requestParts[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var key = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            headers[key] = value;
        }

        var bodyStart = headerEnd + 4;
        var leftoverLen = totalBytes - bodyStart;
        var leftover = leftoverLen > 0
            ? new ReadOnlyMemory<byte>(raw.AsSpan(bodyStart, leftoverLen).ToArray())
            : ReadOnlyMemory<byte>.Empty;

        return (method, target, headers, leftover);
    }

    private static int IndexOfHeaderTerminator(byte[] buf, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buf[i] == (byte)'\r' &&
                buf[i + 1] == (byte)'\n' &&
                buf[i + 2] == (byte)'\r' &&
                buf[i + 3] == (byte)'\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task WriteSimpleResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        CancellationToken ct)
    {
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n");

        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static IReadOnlyList<string> DiscoverLocalIpv4Addresses()
    {
        var preferred = new List<(int Score, string Ip)>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                var isVirtual = desc.Contains("virtual") || desc.Contains("vethernet") ||
                                desc.Contains("hyper-v") || desc.Contains("wsl") ||
                                desc.Contains("vmware") || desc.Contains("vbox") ||
                                desc.Contains("loopback") || desc.Contains("bluetooth");

                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = uni.Address.ToString();
                    if (ip.StartsWith("127.", StringComparison.Ordinal) ||
                        ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    var score = 0;
                    if (!isVirtual) score += 100;
                    if (hasGateway) score += 50;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
                        score += 25;
                    if (ip.StartsWith("192.168.", StringComparison.Ordinal)) score += 15;
                    else if (ip.StartsWith("10.", StringComparison.Ordinal)) score += 10;

                    preferred.Add((score, ip));
                }
            }
        }
        catch { }

        return preferred
            .OrderByDescending(x => x.Score)
            .Select(x => x.Ip)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    internal static string SanitizeFileName(string name)
    {
        var baseName = Path.GetFileName(name.Replace('\\', '/').Trim());
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = $"file-{DateTime.Now:HHmmss}.bin";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
            sb.Append(invalid.Contains(ch) ? '_' : ch);

        var cleaned = sb.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) ? "file.bin" : cleaned;
    }

    private static string SanitizeAsciiHeaderFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(ch >= 32 && ch < 127 && ch != '"' && ch != '\\' ? ch : '_');
        var res = sb.ToString().Trim();
        return string.IsNullOrEmpty(res) ? "download.bin" : res;
    }

    internal static string GetUniqueFilePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i < 10_000; i++)
        {
            var next = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    private static string BuildWebPageHtml(string deviceName)
    {
        var escapedName = WebUtility.HtmlEncode(deviceName);
        return $$"""
<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>IPA Studio — Передача данных ({{escapedName}})</title>
<style>
  :root {
    --bg: #f5f6f8; --surface: #ffffff; --border: #e5e7eb;
    --text: #111827; --muted: #6b7280; --accent: #007aff;
    --accent-soft: rgba(0, 122, 255, 0.10); --ok: #16a34a; --err: #dc2626;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #111318; --surface: #1a1d24; --border: #2a2f3a;
      --text: #f3f4f6; --muted: #9ca3af; --accent: #2f8cff;
      --accent-soft: rgba(47, 140, 255, 0.15); --ok: #22c55e; --err: #ef4444;
    }
  }
  * { box-sizing: border-box; }
  body {
    margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
    background: var(--bg); color: var(--text); padding: 24px 16px 48px;
  }
  .wrap { max-width: 720px; margin: 0 auto; }
  .header { display: flex; align-items: center; justify-content: space-between; margin-bottom: 20px; gap: 12px; }
  .title { font-size: 22px; font-weight: 700; margin: 0; letter-spacing: -0.02em; }
  .sub { font-size: 13px; color: var(--muted); margin-top: 3px; }
  .pill {
    display: inline-flex; align-items: center; gap: 6px; padding: 5px 12px;
    border-radius: 999px; background: var(--accent-soft); color: var(--accent);
    font-size: 12px; font-weight: 600; white-space: nowrap;
  }
  .dot { width: 7px; height: 7px; border-radius: 50%; background: var(--ok); }
  .card {
    background: var(--surface); border: 1px solid var(--border);
    border-radius: 14px; padding: 20px; margin-bottom: 16px;
  }
  .card h2 { margin: 0 0 12px; font-size: 15px; font-weight: 600; }
  .drop {
    border: 1.5px dashed var(--border); border-radius: 12px; padding: 32px 16px;
    text-align: center; cursor: pointer; transition: border-color .15s, background .15s;
  }
  .drop.over { border-color: var(--accent); background: var(--accent-soft); }
  .drop p { margin: 0 0 12px; color: var(--muted); font-size: 14px; }
  .btn {
    display: inline-flex; align-items: center; justify-content: center; gap: 6px;
    border: 0; border-radius: 9px; padding: 10px 18px; font-size: 14px; font-weight: 600;
    cursor: pointer; background: var(--accent); color: #fff; text-decoration: none;
  }
  .btn.sec { background: var(--accent-soft); color: var(--accent); padding: 7px 13px; font-size: 13px; }
  .list { display: flex; flex-direction: column; gap: 10px; margin-top: 14px; }
  .row {
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    padding: 12px 14px; border: 1px solid var(--border); border-radius: 10px;
  }
  .row-main { min-width: 0; flex: 1; }
  .fname { font-size: 14px; font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .fmeta { font-size: 12px; color: var(--muted); margin-top: 2px; }
  .bar-bg { height: 6px; border-radius: 999px; background: var(--border); overflow: hidden; margin-top: 8px; }
  .bar { height: 100%; width: 0%; background: var(--accent); transition: width .12s linear; }
  .bar.ok { background: var(--ok); }
  .bar.err { background: var(--err); }
  .empty { font-size: 13px; color: var(--muted); text-align: center; padding: 12px 0; }
</style>
</head>
<body>
<div class="wrap">
  <div class="header">
    <div>
      <h1 class="title">Передача данных</h1>
      <div class="sub">ПК: {{escapedName}} · Локальная сеть</div>
    </div>
    <span class="pill"><span class="dot"></span>Онлайн</span>
  </div>

  <div class="card">
    <h2>Отправить файлы на ПК</h2>
    <div class="drop" id="dropZone">
      <p>Перетащите файлы сюда или нажмите, чтобы выбрать с телефона / ПК</p>
      <button class="btn" type="button" id="pickBtn">Выбрать файлы</button>
      <input type="file" id="fileInput" multiple hidden />
    </div>
    <div class="list" id="uploadList"></div>
  </div>

  <div class="card">
    <div style="display:flex;align-items:center;justify-content:space-between;margin-bottom:10px;">
      <h2 style="margin:0;">Файлы с ПК ({{escapedName}})</h2>
      <button class="btn sec" type="button" onclick="loadFiles()">Обновить</button>
    </div>
    <div class="list" id="sharedList"><div class="empty">Загрузка…</div></div>
  </div>
</div>

<script>
const fmt = b => {
  if (b < 1024) return b + ' Б';
  if (b < 1048576) return (b / 1024).toFixed(1) + ' КБ';
  if (b < 1073741824) return (b / 1048576).toFixed(1) + ' МБ';
  return (b / 1073741824).toFixed(2) + ' ГБ';
};

const drop = document.getElementById('dropZone');
const input = document.getElementById('fileInput');
const uploadList = document.getElementById('uploadList');
document.getElementById('pickBtn').onclick = () => input.click();
drop.onclick = e => { if (e.target === drop) input.click(); };
drop.ondragover = e => { e.preventDefault(); drop.classList.add('over'); };
drop.ondragleave = () => drop.classList.remove('over');
drop.ondrop = e => { e.preventDefault(); drop.classList.remove('over'); handleFiles(e.dataTransfer.files); };
input.onchange = () => { handleFiles(input.files); input.value = ''; };

function handleFiles(files) {
  for (const file of files) uploadFile(file);
}

function uploadFile(file) {
  const row = document.createElement('div');
  row.className = 'row';
  row.innerHTML = `<div class="row-main">
    <div class="fname"></div>
    <div class="fmeta">Подготовка…</div>
    <div class="bar-bg"><div class="bar"></div></div>
  </div>`;
  row.querySelector('.fname').textContent = file.name;
  uploadList.prepend(row);

  const meta = row.querySelector('.fmeta');
  const bar = row.querySelector('.bar');
  const xhr = new XMLHttpRequest();
  const started = Date.now();

  xhr.upload.onprogress = e => {
    if (!e.lengthComputable) return;
    const pct = Math.min(100, Math.round(e.loaded * 100 / e.total));
    const sec = Math.max(0.05, (Date.now() - started) / 1000);
    bar.style.width = pct + '%';
    meta.textContent = `${pct}% · ${fmt(e.loaded)} / ${fmt(e.total)} · ${fmt(e.loaded / sec)}/с`;
  };
  xhr.onload = () => {
    if (xhr.status >= 200 && xhr.status < 300) {
      bar.style.width = '100%';
      bar.classList.add('ok');
      meta.textContent = `Готово · ${fmt(file.size)}`;
    } else {
      bar.classList.add('err');
      meta.textContent = 'Ошибка передачи (' + xhr.status + ')';
    }
  };
  xhr.onerror = () => { bar.classList.add('err'); meta.textContent = 'Нет соединения'; };
  xhr.open('POST', '/api/upload', true);
  xhr.setRequestHeader('X-File-Name', encodeURIComponent(file.name));
  xhr.send(file);
}

async function loadFiles() {
  const list = document.getElementById('sharedList');
  try {
    const r = await fetch('/api/info', { cache: 'no-store' });
    const data = await r.json();
    if (!data.files || data.files.length === 0) {
      list.innerHTML = '<div class="empty">На ПК пока не выбрано ни одного файла для раздачи</div>';
      return;
    }
    list.innerHTML = '';
    for (const f of data.files) {
      const row = document.createElement('div');
      row.className = 'row';
      row.innerHTML = `<div class="row-main"><div class="fname"></div><div class="fmeta"></div></div>
        <a class="btn sec" download>Скачать</a>`;
      row.querySelector('.fname').textContent = f.name;
      row.querySelector('.fmeta').textContent = fmt(f.size);
      row.querySelector('a').href = '/api/download/' + encodeURIComponent(f.id);
      list.appendChild(row);
    }
  } catch {
    list.innerHTML = '<div class="empty">Не удалось получить список файлов</div>';
  }
}
loadFiles();
setInterval(loadFiles, 6000);
</script>
</body>
</html>
""";
    }

    public void Dispose()
    {
        Stop();
    }
}
