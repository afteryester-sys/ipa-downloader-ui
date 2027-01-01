using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using IPAStudio.Core.Diagnostics;

namespace IPAStudio.Core.Services;

/// <summary>
/// Full-duplex encrypted internet relay transport backed by two simplex HTTPS streaming
/// pipes (ppng.io). Works across different networks and mobile CGNAT without port forwarding.
/// </summary>
public sealed class RemoteControlRelayTransport : IAsyncDisposable
{
    private readonly HttpClient _streamHttp;
    private readonly string _pipeBaseUrl;
    private readonly string _sendTopic;
    private readonly string _recvTopic;
    private readonly byte[] _key;
    private readonly CancellationTokenSource _cts;
    private readonly Channel<(RemoteControlMsgType Type, byte[] Payload)> _outbound =
        Channel.CreateBounded<(RemoteControlMsgType, byte[])>(new BoundedChannelOptions(12)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    private Task? _sendTask;
    private Stream? _recvStream;
    private readonly SemaphoreSlim _recvLock = new(1, 1);

    public RemoteControlRelayTransport(
        HttpClient streamHttp,
        string pipeBaseUrl,
        string sendTopic,
        string recvTopic,
        byte[] key,
        CancellationToken outerCt)
    {
        _streamHttp = streamHttp;
        _pipeBaseUrl = pipeBaseUrl.TrimEnd('/');
        _sendTopic = sendTopic;
        _recvTopic = recvTopic;
        _key = key;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
    }

    public PeerTransportMode TransportMode => PeerTransportMode.EncryptedRelay;

    public void StartSending()
    {
        if (_sendTask is not null) return;
        _sendTask = Task.Run(SendLoopAsync, _cts.Token);
    }

    public ValueTask SendAsync(RemoteControlMsgType type, byte[] payload, CancellationToken ct = default)
    {
        if (_cts.IsCancellationRequested)
            return ValueTask.CompletedTask;

        // Drop oldest frames and mouse moves automatically when mobile bandwidth is tight so latency stays low.
        if (type is RemoteControlMsgType.Frame or RemoteControlMsgType.MouseMove)
        {
            _outbound.Writer.TryWrite((type, payload));
            return ValueTask.CompletedTask;
        }

        // Control messages (mouse button, key, stop, clipboard) write reliably.
        return _outbound.Writer.WriteAsync((type, payload), ct);
    }

    public async Task<(RemoteControlMsgType Type, byte[] Payload)?> ReceiveAsync(CancellationToken ct = default)
    {
        await _recvLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var transientRetries = 0;
            while (!ct.IsCancellationRequested && !_cts.IsCancellationRequested)
            {
                try
                {
                    if (_recvStream is null)
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
                        var req = new HttpRequestMessage(HttpMethod.Get, $"{_pipeBaseUrl}/{_recvTopic}");
                        var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                        resp.EnsureSuccessStatusCode();
                        _recvStream = await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
                    }

                    var msg = await RemoteControlProtocol.ReadMessageAsync(_recvStream, _key, ct).ConfigureAwait(false);
                    if (msg is not null)
                    {
                        transientRetries = 0;
                        return msg;
                    }

                    // Clean pipe EOF (sender closed or relay cycled) — exit gracefully.
                    return null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _cts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (transientRetries < 2)
                {
                    transientRetries++;
                    AppLog.Info($"RemoteControl relay receive retry {transientRetries}/2: {ex.Message}");
                    try { _recvStream?.Dispose(); } catch { }
                    _recvStream = null;
                    await Task.Delay(350 * transientRetries, ct).ConfigureAwait(false);
                }
            }
            return null;
        }
        finally
        {
            _recvLock.Release();
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            using var content = new RelayStreamContent(_outbound.Reader, _key, _cts.Token);
            using var resp = await _streamHttp.PostAsync($"{_pipeBaseUrl}/{_sendTopic}", content, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Info($"RemoteControl relay send loop ended: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _outbound.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { _recvStream?.Dispose(); } catch { }
        if (_sendTask is not null)
        {
            try { await _sendTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        try { _cts.Dispose(); } catch { }
        try { _recvLock.Dispose(); } catch { }
    }

    private sealed class RelayStreamContent : HttpContent
    {
        private readonly ChannelReader<(RemoteControlMsgType Type, byte[] Payload)> _reader;
        private readonly byte[] _key;
        private readonly CancellationToken _ct;

        public RelayStreamContent(
            ChannelReader<(RemoteControlMsgType Type, byte[] Payload)> reader,
            byte[] key,
            CancellationToken ct)
        {
            _reader = reader;
            _key = key;
            _ct = ct;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await foreach (var (type, payload) in _reader.ReadAllAsync(_ct).ConfigureAwait(false))
            {
                await RemoteControlProtocol.WriteMessageAsync(stream, _key, type, payload, writeLock: null, _ct).ConfigureAwait(false);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}

/// <summary>
/// Runs on the controlled PC: captures screen frames at the active quality preset,
/// skips unchanged frames to save mobile data, and executes authorized input commands.
/// </summary>
public sealed class RemoteControlHostSession : IAsyncDisposable
{
    private readonly IScreenCapturer _capturer;
    private readonly IInputInjector _injector;
    private readonly byte[] _sessionKey;
    private readonly Func<RemoteControlMsgType, byte[], CancellationToken, Task> _send;
    private readonly Func<CancellationToken, Task<(RemoteControlMsgType Type, byte[] Payload)?>> _receive;
    private readonly CancellationTokenSource _cts = new();

    private volatile RemoteControlAccessMode _accessMode;
    private volatile int _monitorIndex;
    private volatile RemoteControlQuality _quality;
    private ulong _lastFrameHash;
    private long _lastFrameSentTick;
    private Task? _captureTask;
    private Task? _recvTask;
    private int _disposed;

    public string PeerName { get; }
    public PeerTransportMode TransportMode { get; }
    public RemoteControlAccessMode AccessMode => _accessMode;

    public event Action<string>? SessionEnded;

    public RemoteControlHostSession(
        string peerName,
        PeerTransportMode transportMode,
        RemoteControlAccessMode accessMode,
        RemoteControlQuality initialQuality,
        IScreenCapturer capturer,
        IInputInjector injector,
        byte[] sessionKey,
        Func<RemoteControlMsgType, byte[], CancellationToken, Task> send,
        Func<CancellationToken, Task<(RemoteControlMsgType Type, byte[] Payload)?>> receive)
    {
        PeerName = peerName;
        TransportMode = transportMode;
        _accessMode = accessMode;
        _quality = initialQuality;
        _capturer = capturer;
        _injector = injector;
        _sessionKey = sessionKey;
        _send = send;
        _receive = receive;
    }

    public void Start()
    {
        _captureTask = Task.Run(CaptureLoopAsync, _cts.Token);
        _recvTask = Task.Run(ReceiveLoopAsync, _cts.Token);
    }

    public void SetAccessMode(RemoteControlAccessMode mode) => _accessMode = mode;

    private async Task CaptureLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var sw = Stopwatch.StartNew();
                var profile = RemoteControlQualityProfile.For(_quality);
                var frame = _capturer.Capture(_monitorIndex, _quality);
                if (frame is not null)
                {
                    var now = Environment.TickCount64;
                    var forceKeyframe = (now - _lastFrameSentTick) > 2500;
                    if (forceKeyframe || frame.ContentHash != _lastFrameHash)
                    {
                        _lastFrameHash = frame.ContentHash;
                        _lastFrameSentTick = now;
                        var payload = RemoteControlProtocol.EncodeFramePayload(frame);
                        await _send(RemoteControlMsgType.Frame, payload, ct).ConfigureAwait(false);
                    }
                }

                var delay = Math.Max(15, profile.FrameIntervalMs - (int)sw.ElapsedMilliseconds);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Info($"RemoteControl host capture ended: {ex.Message}");
            EndSession("Соединение закрыто.");
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await _receive(ct).ConfigureAwait(false);
                if (msg is null)
                {
                    EndSession("Второй ПК отключился.");
                    return;
                }

                var (type, payload) = msg.Value;
                switch (type)
                {
                    case RemoteControlMsgType.Stop:
                        EndSession("Второй ПК остановил управление.");
                        return;

                    case RemoteControlMsgType.SwitchMonitor:
                        if (payload.Length >= 1)
                        {
                            _monitorIndex = payload[0];
                            _lastFrameHash = 0; // force immediate frame
                        }
                        break;

                    case RemoteControlMsgType.SetQuality:
                        if (payload.Length >= 1 && Enum.IsDefined(typeof(RemoteControlQuality), (int)payload[0]))
                        {
                            _quality = (RemoteControlQuality)payload[0];
                            _lastFrameHash = 0;
                        }
                        break;

                    case RemoteControlMsgType.ClipboardRequest:
                    {
                        var text = _injector.ReadClipboardText() ?? string.Empty;
                        var bytes = Encoding.UTF8.GetBytes(text);
                        await _send(RemoteControlMsgType.ClipboardData, bytes, ct).ConfigureAwait(false);
                        break;
                    }

                    case RemoteControlMsgType.ClipboardPush:
                        if (_accessMode == RemoteControlAccessMode.FullControl)
                        {
                            var text = Encoding.UTF8.GetString(payload);
                            _injector.WriteClipboardText(text);
                        }
                        break;

                    case RemoteControlMsgType.MouseMove:
                        if (_accessMode == RemoteControlAccessMode.FullControl)
                        {
                            var (mon, nx, ny) = RemoteControlProtocol.DecodeMouseMove(payload);
                            _injector.MoveMouse(mon, nx, ny);
                        }
                        break;

                    case RemoteControlMsgType.MouseButton:
                        if (_accessMode == RemoteControlAccessMode.FullControl)
                        {
                            var (mon, btn, isDown, nx, ny) = RemoteControlProtocol.DecodeMouseButton(payload);
                            _injector.MouseButton(mon, btn, isDown, nx, ny);
                        }
                        break;

                    case RemoteControlMsgType.MouseWheel:
                        if (_accessMode == RemoteControlAccessMode.FullControl)
                        {
                            var delta = RemoteControlProtocol.DecodeMouseWheel(payload);
                            _injector.MouseWheel(delta);
                        }
                        break;

                    case RemoteControlMsgType.Key:
                        if (_accessMode == RemoteControlAccessMode.FullControl)
                        {
                            var (vk, isDown, ext) = RemoteControlProtocol.DecodeKey(payload);
                            _injector.KeyEvent(vk, isDown, ext);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Info($"RemoteControl host receive ended: {ex.Message}");
            EndSession("Связь с удалённым ПК прервана.");
        }
    }

    public async Task StopAsync(bool notifyPeer = true)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (notifyPeer)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await _send(RemoteControlMsgType.Stop, Array.Empty<byte>(), stopCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        try { _cts.Cancel(); } catch { }
        try { _capturer.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    private void EndSession(string reason)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _capturer.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
        SessionEnded?.Invoke(reason);
    }

    public async ValueTask DisposeAsync() => await StopAsync(notifyPeer: true).ConfigureAwait(false);
}

/// <summary>
/// Runs on the controlling PC: receives encoded frames, tracks live FPS / KB/s,
/// and forwards user input & clipboard actions.
/// </summary>
public sealed class RemoteControlViewerSession : IAsyncDisposable
{
    private readonly Func<RemoteControlMsgType, byte[], CancellationToken, Task> _send;
    private readonly Func<CancellationToken, Task<(RemoteControlMsgType Type, byte[] Payload)?>> _receive;
    private readonly CancellationTokenSource _cts = new();
    private Task? _recvTask;
    private int _disposed;

    private long _windowStartTick = Environment.TickCount64;
    private int _windowFrames;
    private long _windowBytes;

    public string PeerName { get; }
    public PeerTransportMode TransportMode { get; }
    public RemoteControlAccessMode AccessMode { get; }

    public event Action<CapturedScreenFrame>? FrameReceived;
    public event Action<double, double>? StatsUpdated; // (fps, kbPerSec)
    public event Action<string>? ClipboardReceived;
    public event Action<string>? SessionEnded;

    public RemoteControlViewerSession(
        string peerName,
        PeerTransportMode transportMode,
        RemoteControlAccessMode accessMode,
        Func<RemoteControlMsgType, byte[], CancellationToken, Task> send,
        Func<CancellationToken, Task<(RemoteControlMsgType Type, byte[] Payload)?>> receive)
    {
        PeerName = peerName;
        TransportMode = transportMode;
        AccessMode = accessMode;
        _send = send;
        _receive = receive;
    }

    public void Start() => _recvTask = Task.Run(ReceiveLoopAsync, _cts.Token);

    public Task SendMouseMoveAsync(int monitorIndex, double nx, double ny) =>
        AccessMode == RemoteControlAccessMode.FullControl
            ? SafeSendAsync(RemoteControlMsgType.MouseMove, RemoteControlProtocol.EncodeMouseMove(monitorIndex, nx, ny))
            : Task.CompletedTask;

    public Task SendMouseButtonAsync(int monitorIndex, byte button, bool isDown, double nx, double ny) =>
        AccessMode == RemoteControlAccessMode.FullControl
            ? SafeSendAsync(RemoteControlMsgType.MouseButton, RemoteControlProtocol.EncodeMouseButton(monitorIndex, button, isDown, nx, ny))
            : Task.CompletedTask;

    public Task SendMouseWheelAsync(int delta) =>
        AccessMode == RemoteControlAccessMode.FullControl
            ? SafeSendAsync(RemoteControlMsgType.MouseWheel, RemoteControlProtocol.EncodeMouseWheel(delta))
            : Task.CompletedTask;

    public Task SendKeyAsync(ushort vk, bool isDown, bool isExtended) =>
        AccessMode == RemoteControlAccessMode.FullControl
            ? SafeSendAsync(RemoteControlMsgType.Key, RemoteControlProtocol.EncodeKey(vk, isDown, isExtended))
            : Task.CompletedTask;

    public Task SwitchMonitorAsync(int monitorIndex) =>
        SafeSendAsync(RemoteControlMsgType.SwitchMonitor, new[] { (byte)Math.Clamp(monitorIndex, 0, 255) });

    public Task SetQualityAsync(RemoteControlQuality quality) =>
        SafeSendAsync(RemoteControlMsgType.SetQuality, new[] { (byte)quality });

    public Task PushClipboardAsync(string text) =>
        AccessMode == RemoteControlAccessMode.FullControl
            ? SafeSendAsync(RemoteControlMsgType.ClipboardPush, Encoding.UTF8.GetBytes(text ?? string.Empty))
            : Task.CompletedTask;

    public Task RequestClipboardAsync() =>
        SafeSendAsync(RemoteControlMsgType.ClipboardRequest, Array.Empty<byte>());

    private async Task SafeSendAsync(RemoteControlMsgType type, byte[] payload)
    {
        if (_disposed != 0 || _cts.IsCancellationRequested) return;
        try { await _send(type, payload, _cts.Token).ConfigureAwait(false); }
        catch { }
    }

    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await _receive(ct).ConfigureAwait(false);
                if (msg is null)
                {
                    EndSession("Второй ПК завершил демонстрацию.");
                    return;
                }

                var (type, payload) = msg.Value;
                switch (type)
                {
                    case RemoteControlMsgType.Frame:
                        if (RemoteControlProtocol.TryDecodeFramePayload(payload, out var frame))
                        {
                            _windowFrames++;
                            _windowBytes += payload.Length;
                            var elapsed = Environment.TickCount64 - _windowStartTick;
                            if (elapsed >= 1000)
                            {
                                var fps = _windowFrames * 1000.0 / elapsed;
                                var kbps = (_windowBytes / 1024.0) * 1000.0 / elapsed;
                                _windowFrames = 0;
                                _windowBytes = 0;
                                _windowStartTick = Environment.TickCount64;
                                StatsUpdated?.Invoke(fps, kbps);
                            }
                            FrameReceived?.Invoke(frame);
                        }
                        break;

                    case RemoteControlMsgType.ClipboardData:
                        ClipboardReceived?.Invoke(Encoding.UTF8.GetString(payload));
                        break;

                    case RemoteControlMsgType.Stop:
                        EndSession("Удалённый ПК остановил управление.");
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Info($"RemoteControl viewer receive ended: {ex.Message}");
            EndSession("Связь с удалённым ПК прервана.");
        }
    }

    public async Task StopAsync(bool notifyPeer = true)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (notifyPeer)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await _send(RemoteControlMsgType.Stop, Array.Empty<byte>(), stopCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    private void EndSession(string reason)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
        SessionEnded?.Invoke(reason);
    }

    public async ValueTask DisposeAsync() => await StopAsync(notifyPeer: true).ConfigureAwait(false);
}
