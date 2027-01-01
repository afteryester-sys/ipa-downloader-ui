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
    private readonly Channel<(RemoteControlMsgType Type, byte[] Payload)> _controlQueue =
        Channel.CreateUnbounded<(RemoteControlMsgType, byte[])>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _slotLock = new();
    private (RemoteControlMsgType Type, byte[] Payload)? _pendingMouseMove;
    private (RemoteControlMsgType Type, byte[] Payload)? _pendingFrame;
    private volatile bool _closed;

    private long _lastWriteMs;
    private double _estimatedBytesPerSec = 128 * 1024; // optimistic start

    private Task? _sendTask;
    private Stream? _recvStream;
    private readonly SemaphoreSlim _recvLock = new(1, 1);

    /// <summary>Latest measured relay send duration in milliseconds.</summary>
    public long LastWriteMs => Interlocked.Read(ref _lastWriteMs);

    /// <summary>Smoothed effective relay throughput in bytes/sec.</summary>
    public double EstimatedBytesPerSec => Volatile.Read(ref _estimatedBytesPerSec);

    /// <summary>True while an encoded video frame or delta patch is still waiting in the send slot.</summary>
    public bool HasPendingFrame
    {
        get
        {
            lock (_slotLock)
                return _pendingFrame is not null;
        }
    }

    /// <summary>Returns a consistent snapshot of relay backpressure metrics for adaptive encoding.</summary>
    public (long LastWriteMs, double EstimatedBytesPerSec, bool HasPendingFrame) GetRelayStats()
        => (LastWriteMs, EstimatedBytesPerSec, HasPendingFrame);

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
        if (_cts.IsCancellationRequested || _closed)
            return ValueTask.CompletedTask;

        // Video frames: never overwrite an unsent full keyframe with a delta patch (prevents viewer corruption).
        if (type is RemoteControlMsgType.Frame or RemoteControlMsgType.DeltaFrame)
        {
            bool shouldRelease;
            lock (_slotLock)
            {
                if (_pendingFrame is { Type: RemoteControlMsgType.Frame } && type == RemoteControlMsgType.DeltaFrame)
                    return ValueTask.CompletedTask;

                shouldRelease = _pendingFrame is null;
                _pendingFrame = (type, payload);
            }
            if (shouldRelease) _signal.Release();
            return ValueTask.CompletedTask;
        }

        // Latest-value coalescing for mouse moves so cursor always jumps to the newest spot immediately.
        if (type == RemoteControlMsgType.MouseMove)
        {
            bool shouldRelease;
            lock (_slotLock)
            {
                shouldRelease = _pendingMouseMove is null;
                _pendingMouseMove = (type, payload);
            }
            if (shouldRelease) _signal.Release();
            return ValueTask.CompletedTask;
        }

        // Control messages (mouse button, key, wheel, stop, clipboard) always take top priority.
        if (_controlQueue.Writer.TryWrite((type, payload)))
            _signal.Release();
        return ValueTask.CompletedTask;
    }

    private bool TryDequeueNext(out (RemoteControlMsgType Type, byte[] Payload) item)
    {
        // Priority 1: Reliable control & input events (clicks, keys, wheel, stop, monitor switch).
        if (_controlQueue.Reader.TryRead(out item))
            return true;

        // Priority 2: Freshest mouse position.
        lock (_slotLock)
        {
            if (_pendingMouseMove is { } move)
            {
                _pendingMouseMove = null;
                item = move;
                return true;
            }

            // Priority 3: Freshest video frame or delta patch.
            if (_pendingFrame is { } frame)
            {
                _pendingFrame = null;
                item = frame;
                return true;
            }
        }

        item = default;
        return false;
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
                catch (Exception ex) when (transientRetries < 3)
                {
                    transientRetries++;
                    AppLog.Info($"RemoteControl relay receive retry {transientRetries}/3: {ex.Message}");
                    try { _recvStream?.Dispose(); } catch { }
                    _recvStream = null;
                    await Task.Delay(300 * transientRetries, ct).ConfigureAwait(false);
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
        var transientRetries = 0;
        while (!_cts.IsCancellationRequested && !_closed)
        {
            try
            {
                using var content = new RelayStreamContent(this, _key, _cts.Token);
                using var resp = await _streamHttp.PostAsync($"{_pipeBaseUrl}/{_sendTopic}", content, _cts.Token).ConfigureAwait(false);
                if (_closed || _cts.IsCancellationRequested) break;
                transientRetries = 0;
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested || _closed)
            {
                break;
            }
            catch (Exception ex) when (transientRetries < 3 && !_closed && !_cts.IsCancellationRequested)
            {
                transientRetries++;
                AppLog.Info($"RemoteControl relay send retry {transientRetries}/3: {ex.Message}");
                try
                {
                    await Task.Delay(300 * transientRetries, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                AppLog.Info($"RemoteControl relay send loop ended: {ex.Message}");
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closed = true;
        _controlQueue.Writer.TryComplete();
        try { _signal.Release(); } catch { }
        try { _cts.Cancel(); } catch { }
        try { _recvStream?.Dispose(); } catch { }
        if (_sendTask is not null)
        {
            try { await _sendTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        try { _cts.Dispose(); } catch { }
        try { _recvLock.Dispose(); } catch { }
        try { _signal.Dispose(); } catch { }
    }

    private sealed class RelayStreamContent : HttpContent
    {
        private readonly RemoteControlRelayTransport _owner;
        private readonly byte[] _key;
        private readonly CancellationToken _ct;

        public RelayStreamContent(
            RemoteControlRelayTransport owner,
            byte[] key,
            CancellationToken ct)
        {
            _owner = owner;
            _key = key;
            _ct = ct;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            while (!_ct.IsCancellationRequested)
            {
                if (!_owner.TryDequeueNext(out var msg))
                {
                    if (_owner._closed) break;
                    await _owner._signal.WaitAsync(_ct).ConfigureAwait(false);
                    continue;
                }

                var sw = Stopwatch.StartNew();
                await RemoteControlProtocol.WriteMessageAsync(stream, _key, msg.Type, msg.Payload, writeLock: null, _ct).ConfigureAwait(false);
                sw.Stop();

                if (msg.Type is RemoteControlMsgType.Frame or RemoteControlMsgType.DeltaFrame)
                {
                    var elapsedMs = Math.Max(0.5, sw.Elapsed.TotalMilliseconds);
                    Interlocked.Exchange(ref _owner._lastWriteMs, Math.Max(1L, (long)Math.Round(elapsedMs)));

                    // Include framing overhead (4 len + 12 nonce + 16 tag + 1 type = 33 bytes).
                    var wireBytes = msg.Payload.Length + 33;
                    var sampleBps = wireBytes * 1000.0 / elapsedMs;
                    var prev = Volatile.Read(ref _owner._estimatedBytesPerSec);
                    if (msg.Payload.Length >= 512 || elapsedMs > 25)
                    {
                        // Real throughput sample from a meaningful payload or a visibly slow write.
                        var smoothed = prev * 0.65 + sampleBps * 0.35;
                        Volatile.Write(ref _owner._estimatedBytesPerSec, Math.Clamp(smoothed, 4096, 10 * 1024 * 1024));
                    }
                    else
                    {
                        // Fast tiny delta (< 512 B, <= 25 ms): do not artificially multiply prev upward
                        // or claim gigabit bandwidth from buffered cursor patches; blend gently capped by actual sampleBps.
                        var cappedSample = Math.Min(sampleBps, 256 * 1024);
                        var refreshed = prev * 0.90 + cappedSample * 0.10;
                        Volatile.Write(ref _owner._estimatedBytesPerSec, Math.Clamp(refreshed, 4096, 10 * 1024 * 1024));
                    }
                }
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
/// Smooth EWMA + AIMD adaptive quality controller with hysteresis for Remote Control "Auto" mode.
/// Scales resolution, JPEG quality, and target FPS up to 60 FPS without oscillating.
/// </summary>
public sealed class RemoteControlAdaptiveController
{
    public static readonly RemoteControlQualityProfile[] Rungs =
    {
        new(0.55, 40, 20, 960),   // 0: Ultra-low / congested mobile CGNAT
        new(0.72, 52, 30, 1280),  // 1: Low / typical relay
        new(0.82, 64, 45, 1440),  // 2: Medium / good relay
        new(0.90, 74, 60, 1600),  // 3: High / fast relay / Wi-Fi
        new(1.00, 82, 60, 1920),  // 4: Sharp / LAN / Direct TCP
    };

    private int _level;
    private long _lastChangeMs;
    private double _smoothedBps;
    private double _smoothedWriteMs;
    private bool _initialized;

    public int Level => _level;
    public double SmoothedBytesPerSec => _smoothedBps;
    public double SmoothedWriteMs => _smoothedWriteMs;
    public RemoteControlQualityProfile CurrentProfile => Rungs[_level];

    public RemoteControlAdaptiveController(bool isRelay)
    {
        _level = isRelay ? 1 : 3;
        _smoothedBps = isRelay ? 96 * 1024 : 512 * 1024;
        _smoothedWriteMs = isRelay ? 60 : 8;
    }

    public void Reset(long nowMs, bool isRelay)
    {
        _level = isRelay ? 1 : 3;
        _smoothedBps = isRelay ? 96 * 1024 : 512 * 1024;
        _smoothedWriteMs = isRelay ? 60 : 8;
        _lastChangeMs = nowMs;
        _initialized = false;
    }

    /// <summary>
    /// Updates the controller with live throughput/latency observations.
    /// Returns true if the active quality rung changed (caller may force a keyframe).
    /// </summary>
    public bool Update(
        long nowMs,
        double throughputBps,
        long lastWriteMs,
        bool hadPendingBackpressure,
        bool isRelay)
    {
        var clampedBps = Math.Clamp(throughputBps > 0 ? throughputBps : _smoothedBps, 4096, 20 * 1024 * 1024);
        var clampedWriteMs = Math.Clamp(lastWriteMs >= 0 ? lastWriteMs : _smoothedWriteMs, 1, 5000);

        if (!_initialized)
        {
            _smoothedBps = clampedBps;
            _smoothedWriteMs = clampedWriteMs;
            _lastChangeMs = nowMs;
            _initialized = true;
        }
        else
        {
            _smoothedBps = _smoothedBps * 0.70 + clampedBps * 0.30;
            _smoothedWriteMs = _smoothedWriteMs * 0.70 + clampedWriteMs * 0.30;
        }

        var elapsedSinceChange = nowMs - _lastChangeMs;
        var prevLevel = _level;

        // Fast downward reaction (multiplicative decrease on congestion / backpressure).
        bool severeCongestion = hadPendingBackpressure || _smoothedWriteMs > 300 || _smoothedBps < 35 * 1024;
        bool moderateCongestion = _smoothedWriteMs > 150 || _smoothedBps < 70 * 1024;

        if (severeCongestion && _level > 0 && elapsedSinceChange >= 600)
        {
            _level--;
            _lastChangeMs = nowMs;
        }
        else if (moderateCongestion && _level > 1 && elapsedSinceChange >= 900)
        {
            _level--;
            _lastChangeMs = nowMs;
        }
        else if (!hadPendingBackpressure && _level < Rungs.Length - 1)
        {
            // Gradual upward ramp with cooldown & hysteresis margins to prevent oscillation.
            var upCooldown = isRelay ? 2500 : 1500;
            if (elapsedSinceChange >= upCooldown && CanStepUp(_level + 1))
            {
                _level++;
                _lastChangeMs = nowMs;
            }
        }

        return _level != prevLevel;
    }

    private bool CanStepUp(int targetLevel) => targetLevel switch
    {
        1 => _smoothedBps >= 45 * 1024 && _smoothedWriteMs <= 180,
        2 => _smoothedBps >= 100 * 1024 && _smoothedWriteMs <= 110,
        3 => _smoothedBps >= 220 * 1024 && _smoothedWriteMs <= 65,
        4 => _smoothedBps >= 450 * 1024 && _smoothedWriteMs <= 35,
        _ => false,
    };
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
    private readonly Func<(long LastWriteMs, double EstimatedBytesPerSec, bool HasPendingFrame)>? _relayStatsProvider;
    private readonly RemoteControlAdaptiveController _adaptive;
    private readonly CancellationTokenSource _cts = new();

    private volatile RemoteControlAccessMode _accessMode;
    private volatile int _monitorIndex;
    private volatile RemoteControlQuality _quality;
    private volatile bool _forceKeyframeNext = true;
    private ulong _lastFrameHash;
    private long _lastFrameSentTick;
    private long _lastHeartbeatTick;
    private long _lastSendDurationMs;
    private long _pendingBackpressureStartMs;
    private bool _hasNewFrameMeasurement;
    private Task? _captureTask;
    private Task? _recvTask;
    private int _disposed;

    public string PeerName { get; }
    public PeerTransportMode TransportMode { get; }
    public RemoteControlAccessMode AccessMode => _accessMode;
    public int AdaptiveLevel => _adaptive.Level;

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
        Func<CancellationToken, Task<(RemoteControlMsgType Type, byte[] Payload)?>> receive,
        Func<(long LastWriteMs, double EstimatedBytesPerSec, bool HasPendingFrame)>? relayStatsProvider = null)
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
        _relayStatsProvider = relayStatsProvider;
        _adaptive = new RemoteControlAdaptiveController(transportMode == PeerTransportMode.EncryptedRelay);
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
        var deltaCapturer = _capturer as IDeltaScreenCapturer;
        var isRelay = TransportMode == PeerTransportMode.EncryptedRelay;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var sw = Stopwatch.StartNew();
                var quality = _quality;
                var now = Environment.TickCount64;
                var sendMs = Interlocked.Read(ref _lastSendDurationMs);
                double relayBps = isRelay ? 128 * 1024 : 2 * 1024 * 1024;
                bool hadPendingBackpressure = false;

                if (isRelay && _relayStatsProvider is not null)
                {
                    var stats = _relayStatsProvider();
                    if (stats.HasPendingFrame)
                    {
                        if (_pendingBackpressureStartMs == 0)
                            _pendingBackpressureStartMs = now;

                        var pendingMs = now - _pendingBackpressureStartMs;
                        var backpressureThresholdMs = Math.Max(120, _adaptive.CurrentProfile.FrameIntervalMs * 3);
                        if (pendingMs >= backpressureThresholdMs)
                        {
                            hadPendingBackpressure = true;
                            if (quality == RemoteControlQuality.Auto &&
                                _adaptive.Update(now, stats.EstimatedBytesPerSec, Math.Max(stats.LastWriteMs, sendMs), true, true))
                            {
                                _forceKeyframeNext = true;
                            }
                        }

                        // Backpressure gate: wait briefly until the previous frame/delta is picked up
                        // by the relay writer so stateful delta frames are never overwritten or dropped.
                        await Task.Delay(4, ct).ConfigureAwait(false);
                        continue;
                    }
                    _pendingBackpressureStartMs = 0;
                    if (stats.LastWriteMs > 0)
                        sendMs = stats.LastWriteMs;
                    relayBps = stats.EstimatedBytesPerSec;
                }

                RemoteControlQualityProfile profile;
                if (quality == RemoteControlQuality.Auto)
                {
                    if (_hasNewFrameMeasurement)
                    {
                        _hasNewFrameMeasurement = false;
                        var effectiveBps = isRelay ? relayBps : EstimateDirectThroughput(sendMs);
                        if (_adaptive.Update(now, effectiveBps, sendMs, hadPendingBackpressure, isRelay))
                            _forceKeyframeNext = true;
                    }
                    profile = _adaptive.CurrentProfile;
                }
                else
                {
                    profile = RemoteControlQualityProfile.For(quality);
                    // Adaptive JPEG quality safety clamp on slow relay / mobile CGNAT links.
                    if (isRelay)
                    {
                        var jpegQuality = profile.JpegQuality;
                        if (sendMs > 450 || relayBps < 30 * 1024)
                            jpegQuality = Math.Min(jpegQuality, 42);
                        else if (sendMs > 200 || relayBps < 60 * 1024)
                            jpegQuality = Math.Min(jpegQuality, 52);
                        else if (relayBps < 120 * 1024)
                            jpegQuality = Math.Min(jpegQuality, 62);
                        else if (quality == RemoteControlQuality.Sharp)
                            jpegQuality = Math.Min(jpegQuality, 70);
                        profile = profile with { JpegQuality = jpegQuality };
                    }
                }

                bool sentAnything = false;
                if (deltaCapturer is not null)
                {
                    var forceKf = _forceKeyframeNext;
                    _forceKeyframeNext = false;

                    var (fullFrame, deltaFrame) = deltaCapturer.CaptureAdaptiveProfile(_monitorIndex, profile, forceKf);
                    if (fullFrame is not null)
                    {
                        var payload = RemoteControlProtocol.EncodeFramePayload(fullFrame);
                        var sendSw = Stopwatch.StartNew();
                        await _send(RemoteControlMsgType.Frame, payload, ct).ConfigureAwait(false);
                        sendSw.Stop();
                        Interlocked.Exchange(ref _lastSendDurationMs, Math.Max(1L, sendSw.ElapsedMilliseconds));
                        _lastFrameSentTick = now;
                        _lastHeartbeatTick = now;
                        _hasNewFrameMeasurement = true;
                        sentAnything = true;
                    }
                    else if (deltaFrame is not null && deltaFrame.Patches.Count > 0)
                    {
                        var payload = RemoteControlProtocol.EncodeDeltaFramePayload(deltaFrame);
                        var sendSw = Stopwatch.StartNew();
                        await _send(RemoteControlMsgType.DeltaFrame, payload, ct).ConfigureAwait(false);
                        sendSw.Stop();
                        Interlocked.Exchange(ref _lastSendDurationMs, Math.Max(1L, sendSw.ElapsedMilliseconds));
                        _lastFrameSentTick = now;
                        _lastHeartbeatTick = now;
                        _hasNewFrameMeasurement = true;
                        sentAnything = true;
                    }
                }
                else
                {
                    var captureQuality = quality == RemoteControlQuality.Auto
                        ? (profile.MaxWidth >= 1800 ? RemoteControlQuality.Sharp : profile.MaxWidth >= 1500 ? RemoteControlQuality.Balanced : RemoteControlQuality.Economy)
                        : quality;
                    var frame = _capturer.Capture(_monitorIndex, captureQuality);
                    if (frame is not null)
                    {
                        var forceKeyframe = _forceKeyframeNext || (!isRelay && (now - _lastFrameSentTick) > 8000);
                        if (forceKeyframe || frame.ContentHash != _lastFrameHash)
                        {
                            _forceKeyframeNext = false;
                            _lastFrameHash = frame.ContentHash;
                            _lastFrameSentTick = now;
                            _lastHeartbeatTick = now;
                            var payload = RemoteControlProtocol.EncodeFramePayload(frame);
                            var sendSw = Stopwatch.StartNew();
                            await _send(RemoteControlMsgType.Frame, payload, ct).ConfigureAwait(false);
                            sendSw.Stop();
                            Interlocked.Exchange(ref _lastSendDurationMs, Math.Max(1L, sendSw.ElapsedMilliseconds));
                            _hasNewFrameMeasurement = true;
                            sentAnything = true;
                        }
                    }
                }

                // Send lightweight 0-byte heartbeat when idle so static screens consume ~0 KB/s
                // and NAT/relay proxies never drop the connection.
                if (!sentAnything && (now - _lastHeartbeatTick) > 5000)
                {
                    _lastHeartbeatTick = now;
                    await _send(RemoteControlMsgType.Heartbeat, Array.Empty<byte>(), ct).ConfigureAwait(false);
                }

                var targetInterval = profile.FrameIntervalMs;
                if (isRelay && sendMs > targetInterval)
                    targetInterval = (int)Math.Min(350, sendMs + 12);

                await PacedDelayAsync(targetInterval - sw.Elapsed.TotalMilliseconds, targetInterval <= 20, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Info($"RemoteControl host capture ended: {ex.Message}");
            EndSession("Соединение закрыто.");
        }
    }

    private static double EstimateDirectThroughput(long sendMs)
    {
        if (sendMs <= 10) return 2 * 1024 * 1024;
        if (sendMs <= 25) return 800 * 1024;
        if (sendMs <= 60) return 300 * 1024;
        return 100 * 1024;
    }

    private static async Task PacedDelayAsync(double remainingMs, bool highFps, CancellationToken ct)
    {
        if (remainingMs >= 2.0)
        {
            var sleepMs = highFps ? Math.Max(1, (int)(remainingMs - 1.0)) : Math.Max(1, (int)Math.Round(remainingMs));
            await Task.Delay(sleepMs, ct).ConfigureAwait(false);
        }
        else if (remainingMs > 0.25 && highFps)
        {
            await Task.Yield();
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
                            _forceKeyframeNext = true;
                        }
                        break;

                    case RemoteControlMsgType.SetQuality:
                        if (payload.Length >= 1 && Enum.IsDefined(typeof(RemoteControlQuality), (int)payload[0]))
                        {
                            var nextQuality = (RemoteControlQuality)payload[0];
                            _quality = nextQuality;
                            if (nextQuality == RemoteControlQuality.Auto)
                            {
                                _adaptive.Reset(Environment.TickCount64, TransportMode == PeerTransportMode.EncryptedRelay);
                                _pendingBackpressureStartMs = 0;
                                _hasNewFrameMeasurement = false;
                            }
                            _lastFrameHash = 0;
                            _forceKeyframeNext = true;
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
    private Task? _keepaliveTask;
    private int _disposed;
    private long _lastSendTick = Environment.TickCount64;

    private long _windowStartTick = Environment.TickCount64;
    private int _windowFrames;
    private long _windowBytes;

    public string PeerName { get; }
    public PeerTransportMode TransportMode { get; }
    public RemoteControlAccessMode AccessMode { get; }

    public event Action<CapturedScreenFrame>? FrameReceived;
    public event Action<CapturedDeltaFrame>? DeltaFrameReceived;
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

    public void Start()
    {
        _recvTask = Task.Run(ReceiveLoopAsync, _cts.Token);
        _keepaliveTask = Task.Run(KeepaliveLoopAsync, _cts.Token);
    }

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
        try
        {
            await _send(type, payload, _cts.Token).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastSendTick, Environment.TickCount64);
        }
        catch { }
    }

    private async Task KeepaliveLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(5000, ct).ConfigureAwait(false);
                if (Environment.TickCount64 - Interlocked.Read(ref _lastSendTick) >= 15000)
                    await SafeSendAsync(RemoteControlMsgType.Heartbeat, Array.Empty<byte>()).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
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
                            RecordFrameStats(payload.Length);
                            FrameReceived?.Invoke(frame);
                        }
                        break;

                    case RemoteControlMsgType.DeltaFrame:
                        if (RemoteControlProtocol.TryDecodeDeltaFramePayload(payload, out var deltaFrame))
                        {
                            RecordFrameStats(payload.Length);
                            DeltaFrameReceived?.Invoke(deltaFrame);
                        }
                        break;

                    case RemoteControlMsgType.Heartbeat:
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

    private void RecordFrameStats(int payloadLength)
    {
        _windowFrames++;
        _windowBytes += payloadLength;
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
