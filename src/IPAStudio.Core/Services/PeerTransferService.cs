using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Diagnostics;

namespace IPAStudio.Core.Services;

public enum PeerConnectionState
{
    Offline,
    Ready,
    Connecting,
    AwaitingApproval,
    Connected,
}

public enum PeerTransportMode
{
    None,
    DirectTcp,
    EncryptedRelay,
}

public sealed record PeerConnectionRequest(
    string RequestId,
    string PeerName,
    string SessionTopic,
    byte[] SessionKey,
    IReadOnlyList<string> PeerLanIps,
    int PeerTcpPort,
    string PeerId = "",
    string PeerCode = "");

/// <summary>
/// End-to-end AES-256-GCM encrypted PC-to-PC file transfer over LAN or Internet.
/// Uses an 8-digit pairing code with explicit user confirmation on the receiving PC,
/// establishes a one-time persistent session, and transfers files via Direct TCP when
/// reachable or falls back transparently to an end-to-end encrypted streaming relay.
/// </summary>
public sealed class PeerTransferService : IDisposable
{
    private const string NtfyBaseUrl = "https://ntfy.sh";
    private const string PipeBaseUrl = "https://ppng.io";
    private const int ChunkPlainBytes = 64 * 1024;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private static readonly byte[] DirectMagic = "IPAP2P1\0"u8.ToArray();

    private readonly HttpClient _http;
    private readonly HttpClient _streamHttp;
    private readonly string _localSenderId = Guid.NewGuid().ToString("N")[..12];
    private readonly object _lock = new();

    private CancellationTokenSource? _serviceCts;
    private CancellationTokenSource? _sessionCts;
    private readonly object _transferControlLock = new();
    private CancellationTokenSource _activeTransferCts = new();
    private volatile bool _isTransferPaused;
    private TaskCompletionSource _resumeTcs = CreateCompletedTcs();
    private TcpListener? _tcpListener;
    private int _localTcpPort;
    private string _deviceName = Environment.MachineName;
    private string _localPeerId = Guid.NewGuid().ToString("N");
    private string _saveDirectory = LocalWebTransferService.GetDefaultSaveDirectory();
    private string _ownCode = GenerateCode();

    // Active paired session state
    private string? _activeSessionTopic;
    private byte[]? _activeSessionKey;
    private string _connectedPeerName = string.Empty;
    private string? _connectedPeerId;
    private string? _connectedPeerCode;
    private string? _peerDirectIp;
    private int _peerDirectPort;
    private PeerConnectionRequest? _pendingRequest;

    public PeerTransferService()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("IPAStudio-Transfer/1.0");
        _http.DefaultRequestHeaders.ExpectContinue = false;

        var streamHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        _streamHttp = new HttpClient(streamHandler) { Timeout = Timeout.InfiniteTimeSpan };
        _streamHttp.DefaultRequestHeaders.UserAgent.ParseAdd("IPAStudio-Transfer/1.0");
        _streamHttp.DefaultRequestHeaders.ExpectContinue = false;
    }

    public PeerConnectionState State { get; private set; } = PeerConnectionState.Offline;
    public PeerTransportMode TransportMode { get; private set; } = PeerTransportMode.None;
    public string OwnCode => _ownCode;
    public string FormattedOwnCode => FormatCode(_ownCode);
    public string? ConnectedPeerName => _connectedPeerName;
    public string? ConnectedPeerId => _connectedPeerId;
    public string? ConnectedPeerCode => _connectedPeerCode;
    public int LocalTcpPort => _localTcpPort;

    /// <summary>Sets a persisted 8-digit pairing code before calling StartListening.</summary>
    public void SetOwnCode(string rawCode)
    {
        var clean = NormalizeCode(rawCode);
        if (clean.Length is >= 6 and <= 10)
            _ownCode = clean;
    }

    public string LocalPeerId
    {
        get => _localPeerId;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                _localPeerId = value.Trim();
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

    public string SaveDirectory
    {
        get => _saveDirectory;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                _saveDirectory = value.Trim();
        }
    }

    public event Action<PeerConnectionState, string?, PeerTransportMode>? StateChanged;
    public event Action<PeerConnectionRequest>? IncomingConnectionRequested;
    public event Action<string>? StatusMessage;
    public event Action<DataTransferProgressEvent>? TransferUpdated;
    public event Action<bool>? PauseStateChanged;
    public event Action<RemoteControlSignal>? RemoteControlSignalReceived;
    public event Action<TcpClient, byte[]>? IncomingRemoteControlTcp;

    /// <summary>
    /// Optional predicate consulted when an incoming pairing request arrives.
    /// When it returns true (peer previously ticked "Connect without confirmation"),
    /// the request is approved automatically without showing the approval banner.
    /// </summary>
    public Func<string?, string?, bool>? ShouldAutoApproveIncoming { get; set; }

    public bool TryGetActiveSessionContext(
        out byte[] sessionKey,
        out string peerName,
        out string peerId,
        out string? directIp,
        out int directPort)
    {
        lock (_lock)
        {
            if (State == PeerConnectionState.Connected && _activeSessionKey is not null)
            {
                sessionKey = _activeSessionKey;
                peerName = _connectedPeerName ?? "Второй ПК";
                peerId = _connectedPeerId ?? string.Empty;
                directIp = _peerDirectIp;
                directPort = _peerDirectPort;
                return true;
            }
        }
        sessionKey = Array.Empty<byte>();
        peerName = string.Empty;
        peerId = string.Empty;
        directIp = null;
        directPort = 0;
        return false;
    }

    public async Task SendRemoteControlSignalAsync(RemoteControlSignal signal, CancellationToken ct = default)
    {
        string? sessionTopic;
        byte[]? sessionKey;
        lock (_lock)
        {
            if (State != PeerConnectionState.Connected || _activeSessionKey is null || string.IsNullOrEmpty(_activeSessionTopic))
                throw new InvalidOperationException("Not connected to a peer.");
            sessionTopic = _activeSessionTopic;
            sessionKey = _activeSessionKey;
        }

        var env = new SignalEnvelope
        {
            Type = signal.Type,
            SenderId = _localSenderId,
            PeerId = signal.FromPeerId,
            Name = signal.FromName,
            TransferId = signal.RequestId,
            PipeId = signal.HostToViewerTopic,
            Text = signal.ViewerToHostTopic,
            FileName = signal.Mode,
            TcpPort = signal.DirectPort,
            SessionTopic = signal.Reason,
        };
        await PublishSignalAsync(sessionTopic, sessionKey, env, ct).ConfigureAwait(false);
    }

    public async Task<RemoteControlChannel?> TryOpenDirectRemoteControlChannelAsync(
        string? directIp, int directPort, byte[] sessionKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directIp) || directPort <= 0)
            return null;

        TcpClient? tcp = null;
        try
        {
            tcp = new TcpClient
            {
                NoDelay = true,
                SendBufferSize = 256 * 1024,
                ReceiveBufferSize = 256 * 1024,
            };
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromMilliseconds(2200));
            await tcp.ConnectAsync(directIp, directPort, connectCts.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await stream.WriteAsync(RemoteControlProtocol.DirectMagic, connectCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(connectCts.Token).ConfigureAwait(false);
            return new RemoteControlChannel(stream, stream, PeerTransportMode.DirectTcp, tcp);
        }
        catch
        {
            try { tcp?.Dispose(); } catch { }
            return null;
        }
    }

    public Task<RemoteControlRelayTransport> CreateRelayRemoteControlTransportAsync(
        string sendTopic, string recvTopic, byte[] sessionKey, CancellationToken ct = default)
    {
        var transport = new RemoteControlRelayTransport(_streamHttp, PipeBaseUrl, sendTopic, recvTopic, sessionKey, ct);
        return Task.FromResult(transport);
    }

    public bool IsTransferPaused => _isTransferPaused;

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    /// <summary>Pauses all active outgoing and incoming PC-to-PC file transfers cleanly between chunks.</summary>
    public void PauseTransfer()
    {
        var changed = false;
        lock (_transferControlLock)
        {
            if (!_isTransferPaused)
            {
                _isTransferPaused = true;
                _resumeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = true;
            }
        }
        if (changed) PauseStateChanged?.Invoke(true);
    }

    /// <summary>Resumes previously paused PC-to-PC file transfers immediately.</summary>
    public void ResumeTransfer()
    {
        TaskCompletionSource? toRelease = null;
        var changed = false;
        lock (_transferControlLock)
        {
            if (_isTransferPaused)
            {
                _isTransferPaused = false;
                toRelease = _resumeTcs;
                _resumeTcs = CreateCompletedTcs();
                changed = true;
            }
        }
        toRelease?.TrySetResult();
        if (changed) PauseStateChanged?.Invoke(false);
    }

    /// <summary>
    /// Cancels any currently running outgoing or incoming file transfer without tearing down
    /// the paired PC-to-PC session, so the user can immediately start a new batch.
    /// </summary>
    public void CancelActiveTransfers()
    {
        ResumeTransfer();
        CancellationTokenSource oldCts;
        lock (_transferControlLock)
        {
            oldCts = _activeTransferCts;
            _activeTransferCts = new CancellationTokenSource();
        }
        try { oldCts.Cancel(); } catch { }
        try { oldCts.Dispose(); } catch { }
    }

    private CancellationTokenSource CreateLinkedTransferCts(CancellationToken outerCt)
    {
        lock (_transferControlLock)
            return CancellationTokenSource.CreateLinkedTokenSource(outerCt, _activeTransferCts.Token);
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        while (_isTransferPaused)
        {
            Task waitTask;
            lock (_transferControlLock)
            {
                if (!_isTransferPaused) return;
                waitTask = _resumeTcs.Task;
            }
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public static string GenerateCode()
    {
        var num = RandomNumberGenerator.GetInt32(10_000_000, 100_000_000);
        return num.ToString();
    }

    public static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiDigit(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string FormatCode(string? raw)
    {
        var clean = NormalizeCode(raw);
        if (clean.Length == 8)
            return $"{clean[..4]}-{clean[4..]}";
        if (clean.Length == 6)
            return $"{clean[..3]}-{clean[3..]}";
        return clean;
    }

    /// <summary>
    /// Brings this PC online on its 8-digit pairing code and opens a local Direct TCP
    /// receiver so peers on LAN/VPN can connect directly at full speed.
    /// </summary>
    public void StartListening(bool enableSignaling = true)
    {
        lock (_lock)
        {
            if (_serviceCts is not null) return;
            _serviceCts = new CancellationTokenSource();

            EnsureTcpListenerLocked();
            SetStateLocked(PeerConnectionState.Ready, null, PeerTransportMode.None);

            if (enableSignaling)
            {
                var ct = _serviceCts.Token;
                var ownTopic = DeriveCodeTopic(_ownCode);
                var ownKey = DeriveCodeKey(_ownCode);
                _ = Task.Run(() => ListenSseLoopAsync(ownTopic, ownKey, isOwnInbox: true, onOpened: null, ct), ct);
            }
        }
    }

    public void RegenerateOwnCode()
    {
        DisconnectSession(notifyPeer: true);
        StopListening();
        _ownCode = GenerateCode();
        StartListening();
    }

    public void StopListening()
    {
        DisconnectSession(notifyPeer: true);

        CancellationTokenSource? cts;
        TcpListener? listener;
        lock (_lock)
        {
            cts = _serviceCts;
            listener = _tcpListener;
            _serviceCts = null;
            _tcpListener = null;
            _localTcpPort = 0;
            SetStateLocked(PeerConnectionState.Offline, null, PeerTransportMode.None);
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    /// <summary>
    /// Initiates a one-time pairing request to another PC using its 6-10 digit code.
    /// </summary>
    public async Task ConnectByCodeAsync(string rawTargetCode, CancellationToken ct = default)
    {
        var code = NormalizeCode(rawTargetCode);
        if (code.Length is < 6 or > 10)
            throw new ArgumentException("Code must contain 6 to 10 digits.");
        if (string.Equals(code, _ownCode, StringComparison.Ordinal))
            throw new InvalidOperationException("Cannot connect to your own code.");

        if (_serviceCts is null)
            StartListening();

        DisconnectSession(notifyPeer: false);

        var sessionKey = RandomNumberGenerator.GetBytes(32);
        var sessionTopic = "ipastudio-s-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_serviceCts!.Token, ct);

        lock (_lock)
        {
            EnsureTcpListenerLocked();
            _activeSessionTopic = sessionTopic;
            _activeSessionKey = sessionKey;
            _sessionCts = sessionCts;
            SetStateLocked(PeerConnectionState.Connecting, null, PeerTransportMode.None);
        }

        // Start listening on the private session topic and wait for SSE 'open' before sending HELLO so ACCEPT cannot race.
        var sseOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => ListenSseLoopAsync(sessionTopic, sessionKey, isOwnInbox: false, sseOpened, sessionCts.Token), sessionCts.Token);
        try { await sseOpened.Task.WaitAsync(TimeSpan.FromSeconds(5), sessionCts.Token).ConfigureAwait(false); }
        catch (TimeoutException) { }

        var targetTopic = DeriveCodeTopic(code);
        var targetKey = DeriveCodeKey(code);

        var hello = new SignalEnvelope
        {
            Type = "hello",
            SenderId = _localSenderId,
            PeerId = _localPeerId,
            Name = _deviceName,
            PeerCode = _ownCode,
            SessionTopic = sessionTopic,
            SessionKeyB64 = Convert.ToBase64String(sessionKey),
            LanIps = LocalWebTransferService.DiscoverLocalIpv4Addresses().ToList(),
            TcpPort = _localTcpPort,
        };

        await PublishSignalAsync(targetTopic, targetKey, hello, sessionCts.Token).ConfigureAwait(false);
        StatusMessage?.Invoke("Запрос отправлен. Ожидание подтверждения на втором ПК…");
    }

    /// <summary>
    /// Accepts an incoming connection request after the user confirmed the remote PC's name.
    /// </summary>
    public async Task ApproveIncomingAsync(PeerConnectionRequest request, CancellationToken ct = default)
    {
        if (_serviceCts is null)
            StartListening();

        DisconnectSession(notifyPeer: false);

        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_serviceCts!.Token, ct);
        var reqPeerId = string.IsNullOrWhiteSpace(request.PeerId) ? null : request.PeerId;
        var reqPeerCode = NormalizeCode(request.PeerCode);

        lock (_lock)
        {
            EnsureTcpListenerLocked();
            _pendingRequest = null;
            _activeSessionTopic = request.SessionTopic;
            _activeSessionKey = request.SessionKey;
            _connectedPeerName = request.PeerName;
            _connectedPeerId = reqPeerId;
            _connectedPeerCode = string.IsNullOrWhiteSpace(reqPeerCode) ? null : reqPeerCode;
            _sessionCts = sessionCts;
        }

        // Subscribe to the session topic and wait for SSE 'open' before sending ACCEPT back to the initiator.
        var sseOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => ListenSseLoopAsync(request.SessionTopic, request.SessionKey, isOwnInbox: false, sseOpened, sessionCts.Token), sessionCts.Token);
        try { await sseOpened.Task.WaitAsync(TimeSpan.FromSeconds(5), sessionCts.Token).ConfigureAwait(false); }
        catch (TimeoutException) { }

        var accept = new SignalEnvelope
        {
            Type = "accept",
            SenderId = _localSenderId,
            PeerId = _localPeerId,
            Name = _deviceName,
            PeerCode = _ownCode,
            LanIps = LocalWebTransferService.DiscoverLocalIpv4Addresses().ToList(),
            TcpPort = _localTcpPort,
        };
        await PublishSignalAsync(request.SessionTopic, request.SessionKey, accept, sessionCts.Token).ConfigureAwait(false);

        var direct = await ProbeDirectTcpAsync(request.PeerLanIps, request.PeerTcpPort, sessionCts.Token).ConfigureAwait(false);
        lock (_lock)
        {
            _peerDirectIp = direct?.Ip;
            _peerDirectPort = direct?.Port ?? 0;
            var mode = direct is not null ? PeerTransportMode.DirectTcp : PeerTransportMode.EncryptedRelay;
            SetStateLocked(PeerConnectionState.Connected, request.PeerName, mode);
        }
    }

    public async Task RejectIncomingAsync(PeerConnectionRequest request)
    {
        lock (_lock)
        {
            _pendingRequest = null;
            if (State == PeerConnectionState.AwaitingApproval)
                SetStateLocked(PeerConnectionState.Ready, null, PeerTransportMode.None);
        }

        try
        {
            var reject = new SignalEnvelope
            {
                Type = "reject",
                SenderId = _localSenderId,
                Name = _deviceName,
            };
            await PublishSignalAsync(request.SessionTopic, request.SessionKey, reject, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    public void DisconnectSession(bool notifyPeer = true)
    {
        string? topic;
        byte[]? key;
        CancellationTokenSource? sessionCts;

        lock (_lock)
        {
            topic = _activeSessionTopic;
            key = _activeSessionKey;
            sessionCts = _sessionCts;
            _activeSessionTopic = null;
            _activeSessionKey = null;
            _connectedPeerName = string.Empty;
            _connectedPeerId = null;
            _connectedPeerCode = null;
            _peerDirectIp = null;
            _peerDirectPort = 0;
            _pendingRequest = null;
            _sessionCts = null;

            var nextState = _serviceCts is not null ? PeerConnectionState.Ready : PeerConnectionState.Offline;
            SetStateLocked(nextState, null, PeerTransportMode.None);
        }

        if (notifyPeer && !string.IsNullOrEmpty(topic) && key is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await PublishSignalAsync(topic, key, new SignalEnvelope
                    {
                        Type = "bye",
                        SenderId = _localSenderId,
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }

        try { sessionCts?.Cancel(); } catch { }
        try { sessionCts?.Dispose(); } catch { }
    }

    /// <summary>
    /// Sends a file to the currently paired PC. Uses Direct TCP if reachable,
    /// otherwise streams end-to-end AES-256-GCM encrypted chunks over the internet relay.
    /// </summary>
    public async Task SendFileAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("File not found.", filePath);

        string? sessionTopic;
        byte[]? sessionKey;
        string? directIp;
        int directPort;

        lock (_lock)
        {
            if (State != PeerConnectionState.Connected || _activeSessionKey is null)
                throw new InvalidOperationException("Not connected to a peer.");
            sessionTopic = _activeSessionTopic;
            sessionKey = _activeSessionKey;
            directIp = _peerDirectIp;
            directPort = _peerDirectPort;
        }

        var fileInfo = new FileInfo(filePath);
        var transferId = Guid.NewGuid().ToString("N")[..12];

        using var linkedCts = CreateLinkedTransferCts(ct);
        var transferCt = linkedCts.Token;

        // Try Direct TCP first if a direct endpoint was discovered.
        if (!string.IsNullOrEmpty(directIp) && directPort > 0)
        {
            try
            {
                await SendFileDirectTcpAsync(directIp, directPort, sessionKey, transferId, fileInfo, transferCt).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Info($"PeerTransfer: Direct TCP send failed ({ex.Message}), falling back to encrypted relay.");
            }
        }

        if (string.IsNullOrEmpty(sessionTopic))
            throw new InvalidOperationException("No active internet session channel.");

        await SendFileViaEncryptedPipeAsync(sessionTopic, sessionKey, transferId, fileInfo, transferCt).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends an end-to-end AES-256-GCM encrypted text snippet / link / log to the paired PC.
    /// </summary>
    public async Task SendTextAsync(string text, CancellationToken ct = default)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        if (trimmed.Length > 200_000) trimmed = trimmed[..200_000];

        string? sessionTopic;
        byte[]? sessionKey;
        string peerName;

        lock (_lock)
        {
            if (State != PeerConnectionState.Connected || _activeSessionKey is null || string.IsNullOrEmpty(_activeSessionTopic))
                throw new InvalidOperationException("Not connected to a peer.");
            sessionTopic = _activeSessionTopic;
            sessionKey = _activeSessionKey;
            peerName = _connectedPeerName ?? "Второй ПК";
        }

        var transferId = Guid.NewGuid().ToString("N")[..12];
        var env = new SignalEnvelope
        {
            Type = "text_msg",
            SenderId = _localSenderId,
            TransferId = transferId,
            Text = trimmed,
        };
        await PublishSignalAsync(sessionTopic, sessionKey, env, ct).ConfigureAwait(false);

        var bytes = Encoding.UTF8.GetByteCount(trimmed);
        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            transferId, LocalWebTransferService.BuildTextTitle(trimmed), DataTransferDirection.Outgoing,
            bytes, bytes, bytes, DataTransferState.Completed,
            SavedPath: null, ErrorMessage: null, SourceDevice: _deviceName, TargetDevice: peerName, TextContent: trimmed));
    }

    /// <summary>
    /// Directly configures a local loopback/LAN Direct TCP session without internet signaling.
    /// Used for deterministic integration tests.
    /// </summary>
    internal void PairDirectForTest(string peerName, string peerIp, int peerPort, byte[] sharedKey)
    {
        lock (_lock)
        {
            EnsureTcpListenerLocked();
            _activeSessionKey = sharedKey;
            _connectedPeerName = peerName;
            _peerDirectIp = peerIp;
            _peerDirectPort = peerPort;
            SetStateLocked(PeerConnectionState.Connected, peerName, PeerTransportMode.DirectTcp);
        }
    }

    private void EnsureTcpListenerLocked()
    {
        if (_tcpListener is not null) return;
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        _tcpListener = listener;
        _localTcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var ct = _serviceCts?.Token ?? CancellationToken.None;
        _ = Task.Run(() => AcceptDirectTcpLoopAsync(listener, ct), ct);
    }

    private async Task AcceptDirectTcpLoopAsync(TcpListener listener, CancellationToken ct)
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

            _ = Task.Run(() => HandleIncomingDirectTcpAsync(client, ct), ct);
        }
    }

    private async Task HandleIncomingDirectTcpAsync(TcpClient client, CancellationToken ct)
    {
        var keepOpen = false;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();

            var magic = new byte[DirectMagic.Length];
            if (!await ReadExactAsync(stream, magic, ct).ConfigureAwait(false))
                return;

            var sessionKey = _activeSessionKey;
            if (sessionKey is null) return;

            if (magic.AsSpan().SequenceEqual(RemoteControlProtocol.DirectMagic))
            {
                var handler = IncomingRemoteControlTcp;
                if (handler is not null)
                {
                    keepOpen = true;
                    handler.Invoke(client, sessionKey);
                }
                return;
            }

            if (!magic.AsSpan().SequenceEqual(DirectMagic))
                return;

            // Read encrypted metadata frame
            var metaBytes = await ReadEncryptedFrameAsync(stream, sessionKey, ct).ConfigureAwait(false);
            if (metaBytes is null) return;

            var meta = JsonSerializer.Deserialize<DirectFileHeader>(metaBytes);
            if (meta is null || string.IsNullOrWhiteSpace(meta.FileName)) return;

            await ReceiveEncryptedStreamToDiskAsync(
                stream, sessionKey, meta.TransferId, meta.FileName, meta.TotalBytes, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!keepOpen)
                client.Dispose();
        }
    }

    private async Task SendFileDirectTcpAsync(
        string ip,
        int port,
        byte[] sessionKey,
        string transferId,
        FileInfo fileInfo,
        CancellationToken ct)
    {
        using var client = new TcpClient { NoDelay = true };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(4));
        await client.ConnectAsync(ip, port, connectCts.Token).ConfigureAwait(false);

        using var stream = client.GetStream();
        await stream.WriteAsync(DirectMagic, ct).ConfigureAwait(false);

        var headerJson = JsonSerializer.SerializeToUtf8Bytes(new DirectFileHeader
        {
            TransferId = transferId,
            FileName = fileInfo.Name,
            TotalBytes = fileInfo.Length,
        });
        await WriteEncryptedFrameAsync(stream, sessionKey, headerJson, ct).ConfigureAwait(false);

        await StreamEncryptedFileAsync(stream, sessionKey, transferId, fileInfo, ct).ConfigureAwait(false);
    }

    private async Task SendFileViaEncryptedPipeAsync(
        string sessionTopic,
        byte[] sessionKey,
        string transferId,
        FileInfo fileInfo,
        CancellationToken ct)
    {
        var pipeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var pipeUrl = $"{PipeBaseUrl}/ipastudio-{pipeId}";

        // Notify receiver to open GET on the ephemeral pipe.
        var offer = new SignalEnvelope
        {
            Type = "file_offer",
            SenderId = _localSenderId,
            TransferId = transferId,
            FileName = fileInfo.Name,
            TotalBytes = fileInfo.Length,
            PipeId = pipeId,
        };
        await PublishSignalAsync(sessionTopic, sessionKey, offer, ct).ConfigureAwait(false);

        using var content = new EncryptedFileStreamContent(this, sessionKey, transferId, fileInfo, ct);
        using var req = new HttpRequestMessage(HttpMethod.Put, pipeUrl) { Content = content };
        using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    private async Task ReceiveFileViaEncryptedPipeAsync(
        byte[] sessionKey,
        string transferId,
        string fileName,
        long totalBytes,
        string pipeId,
        CancellationToken ct)
    {
        var pipeUrl = $"{PipeBaseUrl}/ipastudio-{pipeId}";
        try
        {
            using var resp = await _streamHttp.GetAsync(pipeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await ReceiveEncryptedStreamToDiskAsync(stream, sessionKey, transferId, fileName, totalBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, fileName, DataTransferDirection.Incoming,
                0, totalBytes, 0, DataTransferState.Cancelled));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"PeerTransfer: relay receive failed ({ex.Message})");
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, fileName, DataTransferDirection.Incoming,
                0, totalBytes, 0, DataTransferState.Failed, null, ex.Message));
        }
    }

    private async Task StreamEncryptedFileAsync(
        Stream targetStream,
        byte[] sessionKey,
        string transferId,
        FileInfo fileInfo,
        CancellationToken ct)
    {
        var total = fileInfo.Length;
        var sw = Stopwatch.StartNew();
        long sent = 0;
        long lastReportMs = 0;

        var sourceDev = _deviceName;
        var targetDev = _connectedPeerName ?? "Второй ПК";
        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            transferId, fileInfo.Name, DataTransferDirection.Outgoing,
            0, total, 0, DataTransferState.InProgress, fileInfo.FullName, null, sourceDev, targetDev));

        try
        {
            await using var fs = new FileStream(
                fileInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                ChunkPlainBytes, useAsync: true);

            var plainBuf = new byte[ChunkPlainBytes];
            while (true)
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                var read = await fs.ReadAsync(plainBuf, ct).ConfigureAwait(false);
                if (read <= 0) break;

                await WriteEncryptedFrameAsync(targetStream, sessionKey, plainBuf.AsMemory(0, read), ct).ConfigureAwait(false);
                sent += read;

                var nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 150)
                {
                    lastReportMs = nowMs;
                    var bps = nowMs > 0 ? sent * 1000.0 / nowMs : 0;
                    TransferUpdated?.Invoke(new DataTransferProgressEvent(
                        transferId, fileInfo.Name, DataTransferDirection.Outgoing,
                        sent, total, bps, DataTransferState.InProgress, fileInfo.FullName, null, sourceDev, targetDev));
                }
            }

            // End-of-stream zero-length frame
            var eof = new byte[4];
            await targetStream.WriteAsync(eof, ct).ConfigureAwait(false);
            await targetStream.FlushAsync(ct).ConfigureAwait(false);

            var finalBps = sw.Elapsed.TotalSeconds > 0.01 ? sent / sw.Elapsed.TotalSeconds : sent;
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, fileInfo.Name, DataTransferDirection.Outgoing,
                sent, total, finalBps, DataTransferState.Completed, fileInfo.FullName, null, sourceDev, targetDev));
        }
        catch (OperationCanceledException)
        {
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, fileInfo.Name, DataTransferDirection.Outgoing,
                sent, total, 0, DataTransferState.Cancelled, fileInfo.FullName));
            throw;
        }
        catch (Exception ex)
        {
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, fileInfo.Name, DataTransferDirection.Outgoing,
                sent, total, 0, DataTransferState.Failed, fileInfo.FullName, ex.Message));
            throw;
        }
    }

    private async Task ReceiveEncryptedStreamToDiskAsync(
        Stream sourceStream,
        byte[] sessionKey,
        string transferId,
        string rawFileName,
        long totalBytes,
        CancellationToken ct)
    {
        var safeName = LocalWebTransferService.SanitizeFileName(rawFileName);
        Directory.CreateDirectory(_saveDirectory);
        var finalPath = LocalWebTransferService.GetUniqueFilePath(_saveDirectory, safeName);
        var partPath = finalPath + ".part";

        var sw = Stopwatch.StartNew();
        long received = 0;
        long lastReportMs = 0;

        var sourceDev = _connectedPeerName ?? "Второй ПК";
        var targetDev = _deviceName;
        TransferUpdated?.Invoke(new DataTransferProgressEvent(
            transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
            0, totalBytes, 0, DataTransferState.InProgress, finalPath, null, sourceDev, targetDev));

        using var linkedCts = CreateLinkedTransferCts(ct);
        var receiveCt = linkedCts.Token;

        try
        {
            await using (var fs = new FileStream(
                partPath, FileMode.Create, FileAccess.Write, FileShare.None,
                ChunkPlainBytes, useAsync: true))
            {
                while (true)
                {
                    await WaitIfPausedAsync(receiveCt).ConfigureAwait(false);
                    var plain = await ReadEncryptedFrameAsync(sourceStream, sessionKey, receiveCt).ConfigureAwait(false);
                    if (plain is null) break; // clean EOF frame

                    await fs.WriteAsync(plain, receiveCt).ConfigureAwait(false);
                    received += plain.Length;

                    var nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150)
                    {
                        lastReportMs = nowMs;
                        var bps = nowMs > 0 ? received * 1000.0 / nowMs : 0;
                        TransferUpdated?.Invoke(new DataTransferProgressEvent(
                            transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                            received, totalBytes, bps, DataTransferState.InProgress, finalPath, null, sourceDev, targetDev));
                    }
                }

                await fs.FlushAsync(receiveCt).ConfigureAwait(false);
            }

            File.Move(partPath, finalPath, overwrite: true);
            var finalBps = sw.Elapsed.TotalSeconds > 0.01 ? received / sw.Elapsed.TotalSeconds : received;
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, totalBytes, finalBps, DataTransferState.Completed, finalPath, null, sourceDev, targetDev));
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, totalBytes, 0, DataTransferState.Cancelled, finalPath, null, sourceDev, targetDev));
        }
        catch (Exception ex)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            TransferUpdated?.Invoke(new DataTransferProgressEvent(
                transferId, Path.GetFileName(finalPath), DataTransferDirection.Incoming,
                received, totalBytes, 0, DataTransferState.Failed, finalPath, ex.Message, sourceDev, targetDev));
            throw;
        }
    }

    private async Task ListenSseLoopAsync(
        string topic,
        byte[] key,
        bool isOwnInbox,
        TaskCompletionSource? onOpened,
        CancellationToken ct)
    {
        // Note: ntfy.sh /sse defaults to streaming new live messages; '?since=now' is rejected with HTTP 400.
        var url = $"{NtfyBaseUrl}/{topic}/sse";
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.ParseAdd("text/event-stream");
                using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                    var json = line["data:".Length..].Trim();
                    if (string.IsNullOrEmpty(json)) continue;

                    HandleSseJson(json, key, isOwnInbox, onOpened, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Info($"PeerTransfer: SSE reconnect ({ex.Message})");
                try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private void HandleSseJson(string json, byte[] key, bool isOwnInbox, TaskCompletionSource? onOpened, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("event", out var evProp))
                return;

            var evType = evProp.GetString();
            if (string.Equals(evType, "open", StringComparison.Ordinal))
            {
                onOpened?.TrySetResult();
                return;
            }
            if (!string.Equals(evType, "message", StringComparison.Ordinal))
                return;

            if (!doc.RootElement.TryGetProperty("message", out var msgProp))
                return;

            var b64 = msgProp.GetString();
            if (string.IsNullOrWhiteSpace(b64)) return;

            var plainBytes = DecryptPayload(Convert.FromBase64String(b64), key);
            var env = JsonSerializer.Deserialize<SignalEnvelope>(plainBytes);
            if (env is null || string.Equals(env.SenderId, _localSenderId, StringComparison.Ordinal))
                return;

            if (isOwnInbox && env.Type == "hello" &&
                !string.IsNullOrWhiteSpace(env.SessionTopic) &&
                !string.IsNullOrWhiteSpace(env.SessionKeyB64))
            {
                var req = new PeerConnectionRequest(
                    RequestId: Guid.NewGuid().ToString("N")[..10],
                    PeerName: string.IsNullOrWhiteSpace(env.Name) ? "Windows PC" : env.Name,
                    SessionTopic: env.SessionTopic,
                    SessionKey: Convert.FromBase64String(env.SessionKeyB64),
                    PeerLanIps: env.LanIps ?? new List<string>(),
                    PeerTcpPort: env.TcpPort,
                    PeerId: env.PeerId ?? string.Empty,
                    PeerCode: NormalizeCode(env.PeerCode));

                var peerCode = NormalizeCode(env.PeerCode);
                var autoApprove = ShouldAutoApproveIncoming?.Invoke(env.PeerId, peerCode) == true;
                lock (_lock)
                {
                    _pendingRequest = autoApprove ? null : req;
                    _connectedPeerId = env.PeerId;
                    _connectedPeerCode = peerCode;
                    if (!autoApprove)
                        SetStateLocked(PeerConnectionState.AwaitingApproval, req.PeerName, PeerTransportMode.None);
                }

                if (autoApprove)
                {
                    AppLog.Info($"PeerTransfer: auto-approving trusted saved peer '{req.PeerName}'.");
                    StatusMessage?.Invoke($"Автоматическое подключение от «{req.PeerName}»…");
                    _ = Task.Run(async () =>
                    {
                        try { await ApproveIncomingAsync(req, ct).ConfigureAwait(false); }
                        catch (Exception ex) { AppLog.Warn($"PeerTransfer: auto-approve failed: {ex.Message}"); }
                    }, ct);
                    return;
                }

                IncomingConnectionRequested?.Invoke(req);
                return;
            }

            if (!isOwnInbox && env.Type == "accept")
            {
                var peerName = string.IsNullOrWhiteSpace(env.Name) ? "Windows PC" : env.Name;
                var peerId = env.PeerId;
                var peerCode = NormalizeCode(env.PeerCode);
                var lanIps = env.LanIps ?? new List<string>();
                var tcpPort = env.TcpPort;

                _ = Task.Run(async () =>
                {
                    var direct = await ProbeDirectTcpAsync(lanIps, tcpPort, ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (_activeSessionKey is null) return;
                        _connectedPeerName = peerName;
                        if (!string.IsNullOrWhiteSpace(peerId))
                            _connectedPeerId = peerId;
                        if (!string.IsNullOrWhiteSpace(peerCode))
                            _connectedPeerCode = peerCode;
                        _peerDirectIp = direct?.Ip;
                        _peerDirectPort = direct?.Port ?? 0;
                        var mode = direct is not null ? PeerTransportMode.DirectTcp : PeerTransportMode.EncryptedRelay;
                        SetStateLocked(PeerConnectionState.Connected, peerName, mode);
                    }
                }, ct);
                return;
            }

            if (!isOwnInbox && env.Type == "reject")
            {
                StatusMessage?.Invoke("Второй ПК отклонил запрос на подключение.");
                DisconnectSession(notifyPeer: false);
                return;
            }

            if (!isOwnInbox && env.Type == "bye")
            {
                StatusMessage?.Invoke("Второй ПК завершил соединение.");
                DisconnectSession(notifyPeer: false);
                return;
            }

            if (!isOwnInbox && env.Type == "text_msg" && !string.IsNullOrWhiteSpace(env.Text))
            {
                var transferId = string.IsNullOrWhiteSpace(env.TransferId)
                    ? Guid.NewGuid().ToString("N")[..12]
                    : env.TransferId;
                var text = env.Text!;
                var bytes = Encoding.UTF8.GetByteCount(text);
                var sourceDev = _connectedPeerName ?? "Второй ПК";
                TransferUpdated?.Invoke(new DataTransferProgressEvent(
                    transferId, LocalWebTransferService.BuildTextTitle(text), DataTransferDirection.Incoming,
                    bytes, bytes, bytes, DataTransferState.Completed,
                    SavedPath: null, ErrorMessage: null, SourceDevice: sourceDev, TargetDevice: _deviceName, TextContent: text));
                return;
            }

            if (!isOwnInbox && env.Type is "rc_request" or "rc_approve" or "rc_reject" or "rc_stop")
            {
                var rcSignal = new RemoteControlSignal(
                    Type: env.Type,
                    RequestId: env.TransferId ?? string.Empty,
                    FromPeerId: env.PeerId ?? string.Empty,
                    FromName: string.IsNullOrWhiteSpace(env.Name) ? (_connectedPeerName ?? "Второй ПК") : env.Name!,
                    Mode: string.IsNullOrWhiteSpace(env.FileName) ? "control" : env.FileName!,
                    HostToViewerTopic: env.PipeId ?? string.Empty,
                    ViewerToHostTopic: env.Text ?? string.Empty,
                    DirectPort: env.TcpPort,
                    Reason: env.SessionTopic);
                RemoteControlSignalReceived?.Invoke(rcSignal);
                return;
            }

            if (!isOwnInbox && env.Type == "file_offer" &&
                !string.IsNullOrWhiteSpace(env.PipeId) &&
                !string.IsNullOrWhiteSpace(env.FileName))
            {
                var sessionKey = _activeSessionKey;
                if (sessionKey is null) return;
                var transferId = string.IsNullOrWhiteSpace(env.TransferId)
                    ? Guid.NewGuid().ToString("N")[..12]
                    : env.TransferId;

                _ = Task.Run(() => ReceiveFileViaEncryptedPipeAsync(
                    sessionKey, transferId, env.FileName, env.TotalBytes, env.PipeId, ct), ct);
            }
        }
        catch
        {
            // Ignore malformed or wrong-key messages on public signaling topic.
        }
    }

    private async Task PublishSignalAsync(string topic, byte[] key, SignalEnvelope env, CancellationToken ct)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(env);
        var encrypted = EncryptPayload(plain, key);
        var b64 = Convert.ToBase64String(encrypted);

        using var content = new StringContent(b64, Encoding.UTF8, "text/plain");
        using var resp = await _http.PostAsync($"{NtfyBaseUrl}/{topic}", content, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    private static async Task<(string Ip, int Port)?> ProbeDirectTcpAsync(
        IReadOnlyList<string> ips,
        int port,
        CancellationToken ct)
    {
        if (port <= 0 || ips.Count == 0) return null;

        var candidates = ips.Where(ip => !string.IsNullOrWhiteSpace(ip)).Distinct(StringComparer.Ordinal).Take(6).ToList();
        if (candidates.Count == 0) return null;

        using var winnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        winnerCts.CancelAfter(TimeSpan.FromMilliseconds(1400));

        var tasks = candidates.Select(async ip =>
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(ip, port, winnerCts.Token).ConfigureAwait(false);
                return ((string Ip, int Port)?)(ip, port);
            }
            catch
            {
                return null;
            }
        }).ToList();

        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            var result = await finished.ConfigureAwait(false);
            if (result is not null)
            {
                winnerCts.Cancel();
                return result;
            }
        }

        return null;
    }

    private void SetStateLocked(PeerConnectionState state, string? peerName, PeerTransportMode mode)
    {
        State = state;
        _connectedPeerName = peerName ?? string.Empty;
        TransportMode = mode;
        StateChanged?.Invoke(state, peerName, mode);
    }

    internal static string DeriveCodeTopic(string normalizedCode)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ipastudio-p2p-v1:" + normalizedCode));
        return "ipastudio-p2p-" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    internal static byte[] DeriveCodeKey(string normalizedCode)
        => SHA256.HashData(Encoding.UTF8.GetBytes("ipastudio-sig-key-v1:" + normalizedCode));

    internal static byte[] EncryptPayload(ReadOnlySpan<byte> plaintext, byte[] key)
    {
        var output = new byte[NonceBytes + TagBytes + plaintext.Length];
        var nonce = output.AsSpan(0, NonceBytes);
        var tag = output.AsSpan(NonceBytes, TagBytes);
        var cipher = output.AsSpan(NonceBytes + TagBytes);

        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return output;
    }

    internal static byte[] DecryptPayload(ReadOnlySpan<byte> encrypted, byte[] key)
    {
        if (encrypted.Length < NonceBytes + TagBytes)
            throw new CryptographicException("Encrypted payload too short.");

        var nonce = encrypted[..NonceBytes];
        var tag = encrypted.Slice(NonceBytes, TagBytes);
        var cipher = encrypted[(NonceBytes + TagBytes)..];
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }

    private static async Task WriteEncryptedFrameAsync(
        Stream stream,
        byte[] key,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken ct)
    {
        var enc = EncryptPayload(plaintext.Span, key);
        var lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenPrefix, enc.Length);
        await stream.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(enc, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadEncryptedFrameAsync(
        Stream stream,
        byte[] key,
        CancellationToken ct)
    {
        var lenPrefix = new byte[4];
        if (!await ReadExactAsync(stream, lenPrefix, ct).ConfigureAwait(false))
            return null;

        var frameLen = BinaryPrimitives.ReadInt32BigEndian(lenPrefix);
        if (frameLen == 0) return null; // clean EOF
        if (frameLen < NonceBytes + TagBytes || frameLen > 4 * 1024 * 1024)
            throw new InvalidDataException($"Invalid encrypted frame length: {frameLen}");

        var buf = new byte[frameLen];
        if (!await ReadExactAsync(stream, buf, ct).ConfigureAwait(false))
            throw new EndOfStreamException("Unexpected end of encrypted transfer stream.");

        return DecryptPayload(buf, key);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                if (offset == 0) return false;
                throw new EndOfStreamException("Stream ended mid-frame.");
            }
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        StopListening();
        _http.Dispose();
        _streamHttp.Dispose();
    }

    private sealed class EncryptedFileStreamContent : HttpContent
    {
        private readonly PeerTransferService _owner;
        private readonly byte[] _key;
        private readonly string _transferId;
        private readonly FileInfo _fileInfo;
        private readonly CancellationToken _ct;

        public EncryptedFileStreamContent(
            PeerTransferService owner,
            byte[] key,
            string transferId,
            FileInfo fileInfo,
            CancellationToken ct)
        {
            _owner = owner;
            _key = key;
            _transferId = transferId;
            _fileInfo = fileInfo;
            _ct = ct;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => _owner.StreamEncryptedFileAsync(stream, _key, _transferId, _fileInfo, _ct);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class SignalEnvelope
    {
        public string Type { get; set; } = string.Empty;
        public string SenderId { get; set; } = string.Empty;
        public string? PeerId { get; set; }
        public string? Name { get; set; }
        public string? PeerCode { get; set; }
        public string? SessionTopic { get; set; }
        public string? SessionKeyB64 { get; set; }
        public List<string>? LanIps { get; set; }
        public int TcpPort { get; set; }
        public string? TransferId { get; set; }
        public string? FileName { get; set; }
        public long TotalBytes { get; set; }
        public string? PipeId { get; set; }
        public string? Text { get; set; }
    }

    private sealed class DirectFileHeader
    {
        public string TransferId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long TotalBytes { get; set; }
    }
}
