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
    long SizeBytes,
    string TargetClientId = "all",
    string TargetName = "Все устройства");

public sealed record LanClientPeer(
    string ClientId,
    string Name,
    string Platform,
    string ColorHex,
    DateTime LastSeenUtc);

public sealed record DataTransferProgressEvent(
    string TransferId,
    string FileName,
    DataTransferDirection Direction,
    long TransferredBytes,
    long TotalBytes,
    double BytesPerSecond,
    DataTransferState State,
    string? SavedPath = null,
    string? ErrorMessage = null,
    string? SourceDevice = null,
    string? TargetDevice = null,
    string? TextContent = null);

/// <summary>
/// Embedded zero-privilege HTTP/1.1 file transfer hub for the local network (LAN / Wi-Fi).
/// Supports direct Phone/PC ↔ Host PC transfers AND multi-device LAN routing when 3+ devices
/// (iPhone, Android, Windows, macOS) connect to the same URL.
/// </summary>
public sealed class LocalWebTransferService : IDisposable
{
    private const int DefaultPort = 8787;
    private const int StreamChunkBytes = 128 * 1024;
    private const int MaxHeaderBytes = 64 * 1024;
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(45);

    private static readonly string[] PeerColorPalette =
    [
        "#007AFF", // Blue
        "#8B5CF6", // Violet
        "#10B981", // Emerald
        "#F59E0B", // Amber
        "#EC4899", // Pink
        "#06B6D4", // Cyan
        "#F97316", // Orange
        "#6366F1", // Indigo
    ];

    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, SharedLocalFile> _sharedFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LanClientPeer> _connectedPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _peerColors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RelayedLanFile> _relayFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<LanTextMessage> _textMessages = new();
    private readonly string _relayDirectory;
    private int _nextColorIndex;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private string _saveDirectory = GetDefaultSaveDirectory();
    private string _deviceName = Environment.MachineName;

    public LocalWebTransferService()
    {
        _relayDirectory = Path.Combine(Path.GetTempPath(), "IPAStudio-LanRelay-" + Environment.ProcessId);
    }

    public bool IsRunning => _listener is not null;
    public int Port { get; private set; }
    public string PrimaryUrl { get; private set; } = string.Empty;
    public IReadOnlyList<string> AllUrls { get; private set; } = Array.Empty<string>();
    public int ConnectedPeerCount => GetActivePeers().Count;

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

    /// <summary>
    /// When true, temporary relayed files (client -> client via this PC) are deleted from disk
    /// once the recipient completes downloading them.
    /// </summary>
    public bool AutoCleanupRelayedFiles { get; set; } = true;

    public static bool IsMobilePlatform(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return false;
        return platform.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            || platform.Contains("iPad", StringComparison.OrdinalIgnoreCase)
            || platform.Contains("Android", StringComparison.OrdinalIgnoreCase)
            || platform.Contains("Телефон", StringComparison.OrdinalIgnoreCase)
            || platform.Contains("Планшет", StringComparison.OrdinalIgnoreCase);
    }

    private string GetOrAssignPeerColor(string clientId)
    {
        return _peerColors.GetOrAdd(clientId, _ =>
        {
            var idx = Math.Abs(Interlocked.Increment(ref _nextColorIndex) - 1);
            return PeerColorPalette[idx % PeerColorPalette.Length];
        });
    }

    public event Action<DataTransferProgressEvent>? TransferUpdated;
    public event Action? SharedFilesChanged;
    public event Action? PeersChanged;

    public static string GetDefaultSaveDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, "Downloads", "IPA Studio Transfer");
    }

    public IReadOnlyList<SharedLocalFile> GetSharedFiles()
        => _sharedFiles.Values.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<LanClientPeer> GetActivePeers()
    {
        var cutoff = DateTime.UtcNow - PeerTimeout;
        var pruned = false;
        foreach (var kv in _connectedPeers)
        {
            if (kv.Value.LastSeenUtc < cutoff && _connectedPeers.TryRemove(kv.Key, out _))
                pruned = true;
        }
        if (pruned)
            PeersChanged?.Invoke();

        return _connectedPeers.Values
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public SharedLocalFile? AddSharedFile(string filePath, string? targetClientId = null, string? targetName = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var targetId = string.IsNullOrWhiteSpace(targetClientId) ? "all" : targetClientId.Trim();
        var resolvedTargetName = string.IsNullOrWhiteSpace(targetName)
            ? (targetId == "all" ? "Все устройства" : targetId)
            : targetName.Trim();

        var full = Path.GetFullPath(filePath);
        var existing = _sharedFiles.Values.FirstOrDefault(f =>
            string.Equals(f.FilePath, full, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(f.TargetClientId, targetId, StringComparison.Ordinal));
        if (existing is not null)
            return existing;

        var info = new FileInfo(full);
        var item = new SharedLocalFile(
            Id: Guid.NewGuid().ToString("N")[..12],
            FilePath: full,
            FileName: info.Name,
            SizeBytes: info.Length,
            TargetClientId: targetId,
            TargetName: resolvedTargetName);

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
    /// Publishes a text snippet / URL / log from the Host PC to all or a specific LAN device.
    /// </summary>
    public void SendHostText(string text, string? targetClientId = null, string? targetName = null)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        if (trimmed.Length > 200_000) trimmed = trimmed[..200_000];

        var targetId = string.IsNullOrWhiteSpace(targetClientId) ? "all" : targetClientId.Trim();
        var resolvedTargetName = string.IsNullOrWhiteSpace(targetName)
            ? (targetId == "all" ? "Локальная сеть" : targetId)
            : targetName.Trim();

        var id = Guid.NewGuid().ToString("N")[..12];
        var msg = new LanTextMessage(id, trimmed, _deviceName, TargetClientId: targetId, TargetName: resolvedTargetName, DateTime.UtcNow);
        EnqueueTextMessage(msg);

        var bytes = Encoding.UTF8.GetByteCount(trimmed);
        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            id, BuildTextTitle(trimmed), DataTransferDirection.Outgoing,
            bytes, bytes, bytes, DataTransferState.Completed,
            SavedPath: null, ErrorMessage: null, SourceDevice: _deviceName, TargetDevice: resolvedTargetName, TextContent: trimmed));
    }

    private void EnqueueTextMessage(LanTextMessage msg)
    {
        _textMessages.Enqueue(msg);
        while (_textMessages.Count > 50)
            _textMessages.TryDequeue(out _);
    }

    internal static string BuildTextTitle(string text)
    {
        var firstLine = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "Текст";
        return firstLine.Length > 72 ? firstLine[..72] + "…" : firstLine;
    }

    public void Start(int preferredPort = DefaultPort)
    {
        lock (_lifecycleLock)
        {
            if (_listener is not null) return;

            Directory.CreateDirectory(_saveDirectory);
            Directory.CreateDirectory(_relayDirectory);

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Any, preferredPort);
                listener.Start();
            }
            catch (SocketException) when (preferredPort > 0)
            {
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

        _connectedPeers.Clear();
        _relayFiles.Clear();
        while (_textMessages.TryDequeue(out _)) { }
        PeersChanged?.Invoke();

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { if (Directory.Exists(_relayDirectory)) Directory.Delete(_relayDirectory, recursive: true); } catch { }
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
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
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
                var targetParts = rawTarget.Split('?', 2);
                var path = targetParts[0];
                var query = ParseQueryString(targetParts.Length > 1 ? targetParts[1] : string.Empty);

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

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && path == "/api/presence")
                {
                    await HandlePresenceAsync(stream, headers, leftover, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && path == "/api/text")
                {
                    await HandleIncomingTextAsync(stream, headers, leftover, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && path == "/api/info")
                {
                    query.TryGetValue("clientId", out var clientId);
                    if (!string.IsNullOrWhiteSpace(clientId) && _connectedPeers.TryGetValue(clientId, out var existingSelf))
                    {
                        _connectedPeers[clientId] = existingSelf with { LastSeenUtc = DateTime.UtcNow };
                    }
                    var activePeers = GetActivePeers();

                    var peerList = new List<object>
                    {
                        new { id = "host", name = _deviceName, platform = "Windows", isHost = true, isMobile = false, color = "#007AFF" },
                    };
                    var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in activePeers)
                    {
                        if (string.Equals(p.ClientId, clientId, StringComparison.Ordinal))
                            continue;
                        nameCounts.TryGetValue(p.Name, out var seen);
                        seen++;
                        nameCounts[p.Name] = seen;
                        var displayName = seen > 1 ? $"{p.Name} #{seen}" : p.Name;
                        peerList.Add(new
                        {
                            id = p.ClientId,
                            name = displayName,
                            platform = p.Platform,
                            isHost = false,
                            isMobile = IsMobilePlatform(p.Platform),
                            color = p.ColorHex,
                        });
                    }

                    var selfColor = !string.IsNullOrWhiteSpace(clientId)
                        ? GetOrAssignPeerColor(clientId)
                        : "#16A34A";

                    var inbox = string.IsNullOrWhiteSpace(clientId)
                        ? Array.Empty<object>()
                        : _relayFiles.Values
                            .Where(r => string.Equals(r.TargetClientId, clientId, StringComparison.Ordinal) && File.Exists(r.FilePath))
                            .OrderByDescending(r => r.CreatedUtc)
                            .Select(r => (object)new
                            {
                                id = r.Id,
                                name = r.FileName,
                                size = r.SizeBytes,
                                from = r.SenderName,
                            })
                            .ToArray();

                    var textInbox = _textMessages
                        .Where(m =>
                            string.Equals(m.TargetClientId, "all", StringComparison.Ordinal) ||
                            (!string.IsNullOrWhiteSpace(clientId) && string.Equals(m.TargetClientId, clientId, StringComparison.Ordinal)))
                        .OrderByDescending(m => m.CreatedUtc)
                        .Take(20)
                        .Select(m => new
                        {
                            id = m.Id,
                            text = m.Text,
                            from = m.SenderName,
                        })
                        .ToArray();

                    var visibleFiles = GetSharedFiles()
                        .Where(f =>
                            string.Equals(f.TargetClientId, "all", StringComparison.Ordinal) ||
                            (!string.IsNullOrWhiteSpace(clientId) && string.Equals(f.TargetClientId, clientId, StringComparison.Ordinal)))
                        .Select(f => new
                        {
                            id = f.Id,
                            name = f.FileName,
                            size = f.SizeBytes,
                        });

                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        deviceName = _deviceName,
                        totalDevices = activePeers.Count + 1,
                        selfColor,
                        peers = peerList,
                        files = visibleFiles,
                        inbox,
                        texts = textInbox,
                    });
                    await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", payload, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    path.StartsWith("/api/download/", StringComparison.Ordinal))
                {
                    var id = Uri.UnescapeDataString(path["/api/download/".Length..]);
                    var targetName = ResolveClientDeviceName(headers, query);
                    await HandleSharedDownloadAsync(stream, id, headers, targetName, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    path.StartsWith("/api/relay/", StringComparison.Ordinal))
                {
                    var id = Uri.UnescapeDataString(path["/api/relay/".Length..]);
                    await HandleRelayDownloadAsync(stream, id, headers, ct).ConfigureAwait(false);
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

    private async Task HandlePresenceAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        ReadOnlyMemory<byte> leftover,
        CancellationToken ct)
    {
        var bodyBytes = await ReadSmallBodyAsync(stream, headers, leftover, 4096, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idP) ? idP.GetString()?.Trim() : null;
            var name = root.TryGetProperty("name", out var nP) ? nP.GetString()?.Trim() : null;
            var platform = root.TryGetProperty("platform", out var pP) ? pP.GetString()?.Trim() : null;

            if (!string.IsNullOrWhiteSpace(id) && id.Length <= 48)
            {
                var inferred = DetectDeviceLabelFromUserAgent(headers.GetValueOrDefault("user-agent"));
                var finalName = string.IsNullOrWhiteSpace(name) ? inferred : name[..Math.Min(name.Length, 32)];
                var finalPlatform = string.IsNullOrWhiteSpace(platform) ? inferred : platform[..Math.Min(platform.Length, 20)];
                var isNew = !_connectedPeers.ContainsKey(id);
                var color = GetOrAssignPeerColor(id);
                _connectedPeers[id] = new LanClientPeer(id, finalName, finalPlatform, color, DateTime.UtcNow);
                if (isNew)
                    PeersChanged?.Invoke();
            }
        }
        catch { }

        await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", "{\"ok\":true}"u8.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task HandleIncomingTextAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        ReadOnlyMemory<byte> leftover,
        CancellationToken ct)
    {
        var bodyBytes = await ReadSmallBodyAsync(stream, headers, leftover, 256 * 1024, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            var root = doc.RootElement;
            var text = root.TryGetProperty("text", out var tP) ? (tP.GetString() ?? string.Empty).Trim() : string.Empty;
            var senderName = root.TryGetProperty("senderName", out var sP) && !string.IsNullOrWhiteSpace(sP.GetString())
                ? sP.GetString()!.Trim()
                : DetectDeviceLabelFromUserAgent(headers.GetValueOrDefault("user-agent"));
            var targetId = root.TryGetProperty("targetId", out var tgtP) && !string.IsNullOrWhiteSpace(tgtP.GetString())
                ? tgtP.GetString()!.Trim()
                : "host";

            if (string.IsNullOrEmpty(text))
            {
                await WriteSimpleResponseAsync(stream, 400, "Bad Request", "application/json; charset=utf-8", "{\"error\":\"empty\"}"u8.ToArray(), ct).ConfigureAwait(false);
                return;
            }

            LanClientPeer? targetPeer = null;
            var isToOtherClient = !string.Equals(targetId, "host", StringComparison.OrdinalIgnoreCase)
                && _connectedPeers.TryGetValue(targetId, out targetPeer);
            var targetName = isToOtherClient ? targetPeer!.Name : _deviceName;

            var id = Guid.NewGuid().ToString("N")[..12];
            if (isToOtherClient)
                EnqueueTextMessage(new LanTextMessage(id, text, senderName, targetId, targetName, DateTime.UtcNow));

            var byteLen = Encoding.UTF8.GetByteCount(text);
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                id, BuildTextTitle(text), DataTransferDirection.Incoming,
                byteLen, byteLen, byteLen, DataTransferState.Completed,
                SavedPath: null, ErrorMessage: null, SourceDevice: senderName, TargetDevice: targetName, TextContent: text));

            await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", "{\"ok\":true}"u8.ToArray(), ct).ConfigureAwait(false);
        }
        catch
        {
            await WriteSimpleResponseAsync(stream, 400, "Bad Request", "application/json; charset=utf-8", "{\"error\":\"invalid\"}"u8.ToArray(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleSharedDownloadAsync(
        NetworkStream stream,
        string fileId,
        Dictionary<string, string> headers,
        string targetDeviceName,
        CancellationToken ct)
    {
        if (!_sharedFiles.TryGetValue(fileId, out var shared) || !File.Exists(shared.FilePath))
        {
            await WriteSimpleResponseAsync(
                stream, 404, "Not Found", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("File not found"), ct).ConfigureAwait(false);
            return;
        }

        await StreamFileDownloadAsync(
            stream, shared.FilePath, shared.FileName, headers,
            sourceDevice: _deviceName, targetDevice: targetDeviceName, reportTransfer: true, ct).ConfigureAwait(false);
    }

    private async Task HandleRelayDownloadAsync(
        NetworkStream stream,
        string relayId,
        Dictionary<string, string> headers,
        CancellationToken ct)
    {
        if (!_relayFiles.TryGetValue(relayId, out var relayed) || !File.Exists(relayed.FilePath))
        {
            await WriteSimpleResponseAsync(
                stream, 404, "Not Found", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("File expired or not found"), ct).ConfigureAwait(false);
            return;
        }

        var completedToEnd = await StreamFileDownloadAsync(
            stream, relayed.FilePath, relayed.FileName, headers,
            sourceDevice: relayed.SenderName, targetDevice: relayed.TargetName, reportTransfer: false, ct).ConfigureAwait(false);

        if (completedToEnd && AutoCleanupRelayedFiles)
            ScheduleRelayedFileCleanup(relayId, relayed.FilePath);
    }

    private void ScheduleRelayedFileCleanup(string relayId, string filePath)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000).ConfigureAwait(false);
                _relayFiles.TryRemove(relayId, out _);
                if (File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch { }
        });
    }

    private async Task<bool> StreamFileDownloadAsync(
        NetworkStream stream,
        string filePath,
        string fileName,
        Dictionary<string, string> headers,
        string sourceDevice,
        string targetDevice,
        bool reportTransfer,
        CancellationToken ct)
    {
        var fileInfo = new FileInfo(filePath);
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
        var encodedName = Uri.EscapeDataString(fileName);
        var asciiFallback = SanitizeAsciiHeaderFileName(fileName);

        var sb = new StringBuilder();
        sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append("Content-Type: application/octet-stream\r\n");
        sb.Append($"Content-Disposition: attachment; filename=\"{asciiFallback}\"; filename*=UTF-8''{encodedName}\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (isPartial)
            sb.Append($"Content-Range: bytes {rangeStart}-{rangeEnd}/{totalLength}\r\n");
        sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);

        var transferId = Guid.NewGuid().ToString("N")[..12];
        var sw = Stopwatch.StartNew();
        long sent = 0;
        long lastReportMs = 0;

        if (reportTransfer)
        {
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, fileName, DataTransferDirection.Outgoing,
                0, contentLength, 0, DataTransferState.InProgress, filePath, null, sourceDevice, targetDevice));
        }

        try
        {
            await using var fs = new FileStream(
                filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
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
                if (reportTransfer && nowMs - lastReportMs >= 150)
                {
                    lastReportMs = nowMs;
                    var bps = nowMs > 0 ? sent * 1000.0 / nowMs : 0;
                    TransferUpdated?.Invoke(new DataTransferProgressEvent(
                        transferId, fileName, DataTransferDirection.Outgoing,
                        sent, contentLength, bps, DataTransferState.InProgress, filePath, null, sourceDevice, targetDevice));
                }
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
            if (reportTransfer)
            {
                var finalBps = sw.Elapsed.TotalSeconds > 0.01 ? sent / sw.Elapsed.TotalSeconds : sent;
                TransferUpdated?.Invoke(new DataTransferProgressEvent(
                    transferId, fileName, DataTransferDirection.Outgoing,
                    sent, contentLength, finalBps, DataTransferState.Completed, filePath, null, sourceDevice, targetDevice));
            }
            return sent == contentLength && (totalLength == 0 || rangeEnd == totalLength - 1);
        }
        catch (Exception ex)
        {
            if (reportTransfer)
            {
                TransferUpdated?.Invoke(new DataTransferProgressEvent(
                    transferId, fileName, DataTransferDirection.Outgoing,
                    sent, contentLength, 0, DataTransferState.Failed, filePath, ex.Message, sourceDevice, targetDevice));
            }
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

        var senderName = headers.TryGetValue("x-sender-name", out var sHeader) && !string.IsNullOrWhiteSpace(sHeader)
            ? Uri.UnescapeDataString(sHeader).Trim()
            : DetectDeviceLabelFromUserAgent(headers.GetValueOrDefault("user-agent"));

        var targetId = headers.TryGetValue("x-target-id", out var tHeader) && !string.IsNullOrWhiteSpace(tHeader)
            ? Uri.UnescapeDataString(tHeader).Trim()
            : "host";

        LanClientPeer? targetPeer = null;
        var isRelayToPeer = !string.Equals(targetId, "host", StringComparison.OrdinalIgnoreCase)
            && _connectedPeers.TryGetValue(targetId, out targetPeer);
        var targetName = isRelayToPeer ? targetPeer!.Name : _deviceName;

        var safeName = SanitizeFileName(rawName);
        var destDir = isRelayToPeer ? _relayDirectory : _saveDirectory;
        Directory.CreateDirectory(destDir);
        var finalPath = GetUniqueFilePath(destDir, safeName);
        var partPath = finalPath + ".part";
        var transferId = Guid.NewGuid().ToString("N")[..12];

        var sw = Stopwatch.StartNew();
        long received = 0;
        long lastReportMs = 0;

        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
            0, contentLength, 0, DataTransferState.InProgress, isRelayToPeer ? null : finalPath, null, senderName, targetName));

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
                            received, contentLength, bps, DataTransferState.InProgress, isRelayToPeer ? null : finalPath, null, senderName, targetName));
                    }
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(partPath, finalPath, overwrite: true);

            if (isRelayToPeer)
            {
                var relayId = Guid.NewGuid().ToString("N")[..12];
                _relayFiles[relayId] = new RelayedLanFile(
                    relayId, finalPath, safeName, received, senderName, targetId, targetName, DateTime.UtcNow);
            }

            var finalBps = sw.Elapsed.TotalSeconds > 0.01 ? received / sw.Elapsed.TotalSeconds : received;
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, contentLength, finalBps, DataTransferState.Completed, isRelayToPeer ? null : finalPath, null, senderName, targetName));

            var resp = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ok = true,
                fileName = Path.GetFileName(finalPath),
                size = received,
                target = targetName,
            });
            await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", resp, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, contentLength, 0, DataTransferState.Failed, isRelayToPeer ? null : finalPath, ex.Message, senderName, targetName));
            throw;
        }
    }

    private static async Task<byte[]> ReadSmallBodyAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        ReadOnlyMemory<byte> leftover,
        int maxBytes,
        CancellationToken ct)
    {
        var len = 0;
        if (headers.TryGetValue("content-length", out var ls))
            int.TryParse(ls, NumberStyles.Integer, CultureInfo.InvariantCulture, out len);
        len = Math.Clamp(len, 0, maxBytes);
        if (len == 0) return Array.Empty<byte>();

        var buf = new byte[len];
        var copied = Math.Min(leftover.Length, len);
        if (copied > 0)
            leftover[..copied].CopyTo(buf);

        while (copied < len)
        {
            var r = await stream.ReadAsync(buf.AsMemory(copied, len - copied), ct).ConfigureAwait(false);
            if (r <= 0) break;
            copied += r;
        }
        return copied == len ? buf : buf[..copied];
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
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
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

    private static Dictionary<string, string> ParseQueryString(string rawQuery)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawQuery)) return map;
        foreach (var part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
                map[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return map;
    }

    private string ResolveClientDeviceName(Dictionary<string, string> headers, Dictionary<string, string> query)
    {
        if (query.TryGetValue("clientId", out var cid) && _connectedPeers.TryGetValue(cid, out var peer))
            return peer.Name;
        if (headers.TryGetValue("x-sender-name", out var s) && !string.IsNullOrWhiteSpace(s))
            return Uri.UnescapeDataString(s).Trim();
        return DetectDeviceLabelFromUserAgent(headers.GetValueOrDefault("user-agent"));
    }

    internal static string DetectDeviceLabelFromUserAgent(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Устройство";
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android";
        if (ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)) return "Mac";
        if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "Windows ПК";
        return "Браузер";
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
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
<title>Передача данных · {{escapedName}}</title>
<style>
  :root {
    --bg: #f6f7f9; --surface: #ffffff; --surface2: #f1f3f6; --border: #e5e7eb;
    --text: #111827; --muted: #6b7280; --accent: #007aff;
    --accent-soft: rgba(0, 122, 255, 0.11); --ok: #16a34a; --err: #dc2626;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #0f1115; --surface: #171a21; --surface2: #1f232c; --border: #2a2f3a;
      --text: #f3f4f6; --muted: #9ca3af; --accent: #3b82f6;
      --accent-soft: rgba(59, 130, 246, 0.16); --ok: #22c55e; --err: #ef4444;
    }
  }
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body {
    margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
    background: var(--bg); color: var(--text); padding: 20px 14px 48px;
  }
  .wrap { max-width: 680px; margin: 0 auto; }
  .header { display: flex; align-items: center; justify-content: space-between; margin-bottom: 18px; gap: 10px; flex-wrap: wrap; }
  .title { font-size: 20px; font-weight: 700; margin: 0; letter-spacing: -0.02em; }
  .sub { font-size: 12.5px; color: var(--muted); margin-top: 2px; }
  .me-chip {
    display: inline-flex; align-items: center; gap: 6px; padding: 6px 12px;
    border-radius: 999px; background: var(--surface); border: 1px solid var(--border);
    color: var(--text); font-size: 12.5px; font-weight: 600; cursor: pointer;
  }
  .dot { width: 7px; height: 7px; border-radius: 50%; background: var(--ok); }
  .card {
    background: var(--surface); border: 1px solid var(--border);
    border-radius: 14px; padding: 18px; margin-bottom: 14px;
  }
  .card-head { display: flex; align-items: center; justify-content: space-between; margin-bottom: 12px; gap: 8px; }
  .card h2 { margin: 0; font-size: 14.5px; font-weight: 600; }
  .peers-wrap { margin-bottom: 14px; }
  .peers-label { font-size: 12px; color: var(--muted); margin-bottom: 8px; font-weight: 500; display: flex; align-items: center; justify-content: space-between; }
  .peers { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 8px; }
  .peer {
    display: flex; align-items: center; gap: 9px; text-align: left;
    border: 1.5px solid var(--border); background: var(--surface2); color: var(--text);
    border-radius: 12px; padding: 9px 11px; font-size: 13px; font-weight: 600;
    cursor: pointer; transition: border-color .15s, background .15s, transform .12s;
  }
  .peer:active { transform: scale(0.97); }
  .peer-ico {
    width: 30px; height: 30px; border-radius: 9px; flex-shrink: 0;
    display: grid; place-items: center; color: #fff;
  }
  .peer-meta { min-width: 0; flex: 1; }
  .peer-name { font-size: 12.5px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .peer-role { font-size: 11px; color: var(--muted); font-weight: 500; margin-top: 1px; }
  .peer.active { border-color: var(--peer-color, var(--accent)); background: var(--surface); box-shadow: 0 0 0 2px color-mix(in srgb, var(--peer-color, var(--accent)) 20%, transparent); }
  .peer.active .peer-role { color: var(--peer-color, var(--accent)); font-weight: 600; }
  .drop {
    border: 1.5px dashed var(--border); border-radius: 12px; padding: 26px 14px;
    text-align: center; cursor: pointer; transition: border-color .15s, background .15s;
  }
  .drop.over { border-color: var(--accent); background: var(--accent-soft); }
  .drop p { margin: 0 0 12px; color: var(--muted); font-size: 13.5px; }
  .btn {
    display: inline-flex; align-items: center; justify-content: center; gap: 6px;
    border: 0; border-radius: 9px; padding: 10px 18px; font-size: 13.5px; font-weight: 600;
    cursor: pointer; background: var(--accent); color: #fff; text-decoration: none;
  }
  .btn.sec { background: var(--accent-soft); color: var(--accent); padding: 7px 12px; font-size: 12.5px; }
  .list { display: flex; flex-direction: column; gap: 8px; margin-top: 12px; }
  .row {
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    padding: 11px 13px; border: 1px solid var(--border); border-radius: 10px; background: var(--surface2);
  }
  .row-main { min-width: 0; flex: 1; }
  .fname { font-size: 13.5px; font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .fmeta { font-size: 12px; color: var(--muted); margin-top: 2px; }
  .bar-bg { height: 5px; border-radius: 999px; background: var(--border); overflow: hidden; margin-top: 7px; }
  .bar { height: 100%; width: 0%; background: var(--accent); transition: width .12s linear; }
  .bar.ok { background: var(--ok); }
  .bar.err { background: var(--err); }
  .empty { font-size: 13px; color: var(--muted); text-align: center; padding: 10px 0; }
    .badge { font-size: 11.5px; font-weight: 600; padding: 2px 8px; border-radius: 999px; background: var(--accent-soft); color: var(--accent); }
  .text-box {
    display: flex; gap: 8px; margin-top: 12px; align-items: stretch;
  }
  .text-box textarea {
    flex: 1; resize: vertical; min-height: 44px; max-height: 160px;
    border: 1px solid var(--border); border-radius: 10px; padding: 10px 12px;
    background: var(--surface2); color: var(--text); font-family: inherit; font-size: 13.5px;
    outline: none;
  }
  .text-box textarea:focus { border-color: var(--accent); }
  .msg-text {
    font-size: 13px; white-space: pre-wrap; word-break: break-word;
    margin-top: 4px; max-height: 140px; overflow-y: auto;
  }
  .row-actions { display: flex; gap: 6px; flex-shrink: 0; align-items: center; }
</style>
</head>
<body>
<div class="wrap">
  <div class="header">
    <div>
      <h1 class="title">Передача данных</h1>
      <div class="sub" id="netSub">Хост: {{escapedName}} · Локальная сеть</div>
    </div>
    <button type="button" class="me-chip" id="meChip" title="Нажмите, чтобы изменить имя">
      <span class="dot" id="meDot"></span><span id="meName">Устройство</span>
    </button>
  </div>

  <div class="card" id="inboxCard" style="display:none;">
    <div class="card-head">
      <h2>Входящие для вас</h2>
      <span class="badge" id="inboxCount">0</span>
    </div>
    <div class="list" id="inboxList"></div>
  </div>

  <div class="card">
    <div class="card-head">
      <h2 id="sendHeading">Отправить на {{escapedName}}</h2>
    </div>

    <div class="peers-wrap" id="peersWrap">
      <div class="peers-label">Кому отправить:</div>
      <div class="peers" id="peersList"></div>
    </div>

    <div class="drop" id="dropZone">
      <p id="dropHint">Перетащите файлы сюда или нажмите, чтобы выбрать</p>
      <button class="btn" type="button" id="pickBtn">Выбрать файлы</button>
      <input type="file" id="fileInput" multiple hidden />
    </div>

    <div class="text-box">
      <textarea id="textInput" rows="2" placeholder="Вставьте ссылку, лог или текст для отправки…"></textarea>
      <button class="btn" type="button" id="sendTextBtn">Отправить</button>
    </div>

    <div class="list" id="uploadList"></div>
  </div>

  <div class="card">
    <div class="card-head">
      <h2>Файлы с {{escapedName}}</h2>
      <button class="btn sec" type="button" onclick="refreshState()">Обновить</button>
    </div>
    <div class="list" id="sharedList"><div class="empty">Загрузка…</div></div>
  </div>
</div>

<script>
const detectPlatform = () => {
  const ua = navigator.userAgent || '';
  if (/iPhone/i.test(ua)) return 'iPhone';
  if (/iPad/i.test(ua)) return 'iPad';
  if (/Android/i.test(ua)) return 'Android';
  if (/Macintosh/i.test(ua)) return 'Mac';
  if (/Windows/i.test(ua)) return 'Windows ПК';
  return 'Устройство';
};

let clientId = sessionStorage.getItem('ipa_lan_cid');
if (!clientId) {
  clientId = 'c-' + Math.random().toString(36).slice(2, 10) + Date.now().toString(36).slice(-4);
  sessionStorage.setItem('ipa_lan_cid', clientId);
}
const platform = detectPlatform();
let myName = localStorage.getItem('ipa_lan_name') || platform;
let selectedTargetId = 'host';
let selectedTargetName = '{{escapedName}}';

const meNameEl = document.getElementById('meName');
meNameEl.textContent = myName;
document.getElementById('meChip').onclick = () => {
  const next = prompt('Имя этого устройства в сети:', myName);
  if (next && next.trim().length >= 2) {
    myName = next.trim().slice(0, 32);
    localStorage.setItem('ipa_lan_name', myName);
    meNameEl.textContent = myName;
    sendPresence();
  }
};

const fmt = b => {
  if (b < 1024) return b + ' Б';
  if (b < 1048576) return (b / 1024).toFixed(1) + ' КБ';
  if (b < 1073741824) return (b / 1048576).toFixed(1) + ' МБ';
  return (b / 1073741824).toFixed(2) + ' ГБ';
};

const drop = document.getElementById('dropZone');
const input = document.getElementById('fileInput');
const uploadList = document.getElementById('uploadList');
const textInput = document.getElementById('textInput');
const sendTextBtn = document.getElementById('sendTextBtn');
document.getElementById('pickBtn').onclick = () => input.click();
drop.onclick = e => { if (e.target === drop) input.click(); };
drop.ondragover = e => { e.preventDefault(); drop.classList.add('over'); };
drop.ondragleave = () => drop.classList.remove('over');
drop.ondrop = e => { e.preventDefault(); drop.classList.remove('over'); handleFiles(e.dataTransfer.files); };
input.onchange = () => { handleFiles(input.files); input.value = ''; };

async function sendText() {
  const txt = (textInput.value || '').trim();
  if (!txt) return;
  const targetId = selectedTargetId;
  const targetName = selectedTargetName;
  sendTextBtn.disabled = true;
  try {
    const r = await fetch('/api/text', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ text: txt, senderName: myName, targetId })
    });
    if (r.ok) {
      textInput.value = '';
      const row = document.createElement('div');
      row.className = 'row';
      row.innerHTML = `<div class="row-main"><div class="fname"></div><div class="fmeta"></div></div>`;
      row.querySelector('.fname').textContent = txt.split(/\r?\n/)[0].slice(0, 80);
      row.querySelector('.fmeta').textContent = `Текст → ${targetName} · Отправлено`;
      uploadList.prepend(row);
    }
  } finally {
    sendTextBtn.disabled = false;
  }
}
sendTextBtn.onclick = sendText;
textInput.addEventListener('keydown', e => {
  if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); sendText(); }
});

const isUrl = s => /^https?:\/\/\S+$/i.test((s || '').trim());
async function copyStr(str, btn) {
  try {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      await navigator.clipboard.writeText(str);
    } else {
      const ta = document.createElement('textarea');
      ta.value = str; document.body.appendChild(ta); ta.select();
      document.execCommand('copy'); document.body.removeChild(ta);
    }
    const old = btn.textContent;
    btn.textContent = 'Скопировано';
    setTimeout(() => btn.textContent = old, 1400);
  } catch {}
}

function handleFiles(files) {
  for (const file of files) uploadFile(file);
}

function uploadFile(file) {
  const targetId = selectedTargetId;
  const targetName = selectedTargetName;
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
    meta.textContent = `→ ${targetName} · ${pct}% · ${fmt(e.loaded)} / ${fmt(e.total)} · ${fmt(e.loaded / sec)}/с`;
  };
  xhr.onload = () => {
    if (xhr.status >= 200 && xhr.status < 300) {
      bar.style.width = '100%';
      bar.classList.add('ok');
      meta.textContent = `→ ${targetName} · Готово · ${fmt(file.size)}`;
    } else {
      bar.classList.add('err');
      meta.textContent = 'Ошибка передачи (' + xhr.status + ')';
    }
  };
  xhr.onerror = () => { bar.classList.add('err'); meta.textContent = 'Нет соединения'; };
  xhr.open('POST', '/api/upload', true);
  xhr.setRequestHeader('X-File-Name', encodeURIComponent(file.name));
  xhr.setRequestHeader('X-Sender-Name', encodeURIComponent(myName));
  xhr.setRequestHeader('X-Target-Id', encodeURIComponent(targetId));
  xhr.send(file);
}

async function sendPresence() {
  try {
    await fetch('/api/presence', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ id: clientId, name: myName, platform })
    });
  } catch {}
}

async function refreshState() {
  try {
    const r = await fetch('/api/info?clientId=' + encodeURIComponent(clientId), { cache: 'no-store' });
    const data = await r.json();

    const peers = data.peers || [];
    const peersWrap = document.getElementById('peersWrap');
    const peersList = document.getElementById('peersList');
    const sendHeading = document.getElementById('sendHeading');
    const netSub = document.getElementById('netSub');
    const meDot = document.getElementById('meDot');
    if (meDot && data.selfColor) meDot.style.background = data.selfColor;

    netSub.textContent = `Хост: ${data.deviceName} · Устройств в сети: ${data.totalDevices || 1}`;

    if (!peers.some(p => p.id === selectedTargetId)) {
      selectedTargetId = 'host';
      selectedTargetName = data.deviceName;
    } else {
      const cur = peers.find(p => p.id === selectedTargetId);
      if (cur) selectedTargetName = cur.name;
    }

    const phoneSvg = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="6" y="2" width="12" height="20" rx="2.5"/><line x1="12" y1="18" x2="12" y2="18.01"/></svg>';
    const pcSvg = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="3" width="20" height="14" rx="2"/><line x1="8" y1="21" x2="16" y2="21"/><line x1="12" y1="17" x2="12" y2="21"/></svg>';

    peersWrap.style.display = 'block';
    peersList.innerHTML = '';
    for (const p of peers) {
      const btn = document.createElement('button');
      btn.type = 'button';
      const clr = p.color || '#007AFF';
      btn.className = 'peer' + (p.id === selectedTargetId ? ' active' : '');
      btn.style.setProperty('--peer-color', clr);

      const ico = document.createElement('span');
      ico.className = 'peer-ico';
      ico.style.background = clr;
      ico.innerHTML = p.isMobile ? phoneSvg : pcSvg;

      const meta = document.createElement('div');
      meta.className = 'peer-meta';
      const nm = document.createElement('div');
      nm.className = 'peer-name';
      nm.textContent = p.name;
      const role = document.createElement('div');
      role.className = 'peer-role';
      role.textContent = p.isHost ? 'Хост ПК' : (p.isMobile ? (p.platform || 'Телефон') : (p.platform || 'ПК'));

      meta.appendChild(nm);
      meta.appendChild(role);
      btn.appendChild(ico);
      btn.appendChild(meta);
      btn.onclick = () => {
        selectedTargetId = p.id;
        selectedTargetName = p.name;
        refreshState();
      };
      peersList.appendChild(btn);
    }
    sendHeading.textContent = `Отправить на «${selectedTargetName}»`;

    // Inbox from other devices (files + texts/links)
    const inbox = data.inbox || [];
    const texts = data.texts || [];
    const totalInbox = inbox.length + texts.length;
    const inboxCard = document.getElementById('inboxCard');
    const inboxList = document.getElementById('inboxList');
    document.getElementById('inboxCount').textContent = String(totalInbox);
    if (totalInbox > 0) {
      inboxCard.style.display = 'block';
      inboxList.innerHTML = '';
      for (const t of texts) {
        const row = document.createElement('div');
        row.className = 'row';
        const main = document.createElement('div');
        main.className = 'row-main';
        const meta = document.createElement('div');
        meta.className = 'fmeta';
        meta.textContent = `Текст от ${t.from}`;
        const body = document.createElement('div');
        body.className = 'msg-text';
        body.textContent = t.text;
        main.appendChild(meta);
        main.appendChild(body);

        const acts = document.createElement('div');
        acts.className = 'row-actions';
        if (isUrl(t.text)) {
          const link = document.createElement('a');
          link.className = 'btn sec';
          link.href = t.text.trim();
          link.target = '_blank';
          link.rel = 'noopener noreferrer';
          link.textContent = 'Открыть';
          acts.appendChild(link);
        }
        const cp = document.createElement('button');
        cp.type = 'button';
        cp.className = 'btn sec';
        cp.textContent = 'Копировать';
        cp.onclick = () => copyStr(t.text, cp);
        acts.appendChild(cp);

        row.appendChild(main);
        row.appendChild(acts);
        inboxList.appendChild(row);
      }
      for (const item of inbox) {
        const row = document.createElement('div');
        row.className = 'row';
        row.innerHTML = `<div class="row-main"><div class="fname"></div><div class="fmeta"></div></div>
          <a class="btn sec" download>Скачать</a>`;
        row.querySelector('.fname').textContent = item.name;
        row.querySelector('.fmeta').textContent = `От ${item.from} · ${fmt(item.size)}`;
        row.querySelector('a').href = '/api/relay/' + encodeURIComponent(item.id);
        inboxList.appendChild(row);
      }
    } else {
      inboxCard.style.display = 'none';
    }

    // Shared files from host PC
    const list = document.getElementById('sharedList');
    if (!data.files || data.files.length === 0) {
      list.innerHTML = '<div class="empty">На ПК пока не добавлено файлов для раздачи</div>';
    } else {
      list.innerHTML = '';
      for (const f of data.files) {
        const row = document.createElement('div');
        row.className = 'row';
        row.innerHTML = `<div class="row-main"><div class="fname"></div><div class="fmeta"></div></div>
          <a class="btn sec" download>Скачать</a>`;
        row.querySelector('.fname').textContent = f.name;
        row.querySelector('.fmeta').textContent = fmt(f.size);
        row.querySelector('a').href = '/api/download/' + encodeURIComponent(f.id) + '?clientId=' + encodeURIComponent(clientId);
        list.appendChild(row);
      }
    }
  } catch {}
}

sendPresence().then(refreshState);
setInterval(sendPresence, 3000);
setInterval(refreshState, 3000);
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) sendPresence().then(refreshState);
});
window.addEventListener('pageshow', () => sendPresence().then(refreshState));
</script>
</body>
</html>
""";
    }

    public void Dispose()
    {
        Stop();
    }

    private sealed record RelayedLanFile(
        string Id,
        string FilePath,
        string FileName,
        long SizeBytes,
        string SenderName,
        string TargetClientId,
        string TargetName,
        DateTime CreatedUtc);

    private sealed record LanTextMessage(
        string Id,
        string Text,
        string SenderName,
        string TargetClientId,
        string TargetName,
        DateTime CreatedUtc);
}
