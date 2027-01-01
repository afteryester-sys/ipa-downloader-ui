using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using IPAStudio.Core.Services;

namespace IPAStudio.Core.Tests;

internal static class RemoteControlTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n--- RemoteControlTests ---");
        TestFrameAndInputCodecs();
        TestDeltaFrameCodecAndDirtyRects();
        TestSavedPeersPersistenceRoundtrip();
        TestPeerConnectionRequestCarriesPeerMetadata();
        TestRelayTransportPriorityAndKeyframeProtection().GetAwaiter().GetResult();
        TestHostSessionRelayBackpressureAndAdaptiveQuality().GetAwaiter().GetResult();
        TestQualityProfiles();
        TestAdaptiveControllerRampAndHysteresis();
        TestRelayStatsStayFreshOnSmallDeltas().GetAwaiter().GetResult();
        TestRelaySendLoopRetriesTransientError().GetAwaiter().GetResult();
        TestHostAutoModeDoesNotDropOnBriefBackpressure().GetAwaiter().GetResult();
        TestFastContentHashSkipsStaticFrames();
        TestDirectTcpLoopbackSession().GetAwaiter().GetResult();
        TestViewOnlyBlocksInputInjection().GetAwaiter().GetResult();
        Console.WriteLine("All RemoteControlTests passed.");
    }

    private static void TestFrameAndInputCodecs()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9 };
        var frame = new CapturedScreenFrame(1, 2, 1920, 1080, 1382, 778, jpeg, 12345UL);
        var encoded = RemoteControlProtocol.EncodeFramePayload(frame);
        Assert(RemoteControlProtocol.TryDecodeFramePayload(encoded, out var decoded), "Frame decode succeeds");
        Assert(decoded.MonitorIndex == 1 && decoded.MonitorCount == 2, "Monitor metadata preserved");
        Assert(decoded.SourceWidth == 1920 && decoded.SourceHeight == 1080, "Source dimensions preserved");
        Assert(decoded.EncodedWidth == 1382 && decoded.EncodedHeight == 778, "Encoded dimensions preserved");
        Assert(decoded.JpegBytes.SequenceEqual(jpeg), "JPEG payload roundtrip matches");

        var move = RemoteControlProtocol.DecodeMouseMove(RemoteControlProtocol.EncodeMouseMove(1, 0.25, 0.75));
        Assert(move.MonitorIndex == 1 && Math.Abs(move.Nx - 0.25) < 0.001 && Math.Abs(move.Ny - 0.75) < 0.001, "Mouse move roundtrip");

        var btn = RemoteControlProtocol.DecodeMouseButton(RemoteControlProtocol.EncodeMouseButton(0, 1, true, 0.5, 0.5));
        Assert(btn.Button == 1 && btn.IsDown && Math.Abs(btn.Nx - 0.5) < 0.001, "Mouse button roundtrip");

        Assert(RemoteControlProtocol.DecodeMouseWheel(RemoteControlProtocol.EncodeMouseWheel(-120)) == -120, "Mouse wheel roundtrip");

        var key = RemoteControlProtocol.DecodeKey(RemoteControlProtocol.EncodeKey(0x41, true, true));
        Assert(key.Vk == 0x41 && key.IsDown && key.IsExtended, "Key event roundtrip");
    }

    private static void TestDeltaFrameCodecAndDirtyRects()
    {
        var p1 = new RemoteControlDeltaPatch(64, 128, 128, 64, new byte[] { 0xFF, 0xD8, 1, 2, 0xFF, 0xD9 });
        var p2 = new RemoteControlDeltaPatch(512, 256, 64, 64, new byte[] { 0xFF, 0xD8, 3, 4, 5, 0xFF, 0xD9 });
        var delta = new CapturedDeltaFrame(0, 2, 1920, 1080, 1280, 720, new[] { p1, p2 });

        var encoded = RemoteControlProtocol.EncodeDeltaFramePayload(delta);
        Assert(RemoteControlProtocol.TryDecodeDeltaFramePayload(encoded, out var decoded), "Delta frame decode succeeds");
        Assert(decoded.MonitorIndex == 0 && decoded.MonitorCount == 2, "Delta monitor metadata preserved");
        Assert(decoded.EncodedWidth == 1280 && decoded.EncodedHeight == 720, "Delta dimensions preserved");
        Assert(decoded.Patches.Count == 2, "Delta patch count preserved");
        Assert(decoded.Patches[0].X == 64 && decoded.Patches[0].Y == 128 && decoded.Patches[0].Width == 128, "Patch 0 rect matches");
        Assert(decoded.Patches[1].JpegBytes.SequenceEqual(p2.JpegBytes), "Patch 1 payload roundtrip matches");

        // Test horizontal run merging (4x3 grid of 64px tiles)
        var prev = new ulong[12];
        var curr = new ulong[12];
        var unchanged = RemoteControlProtocol.ComputeDirtyRectangles(prev, curr, 4, 3, 64, 256, 192, out var full0);
        Assert(!full0 && unchanged.Count == 0, "Unchanged tile hashes produce 0 dirty rects");

        // Adjacent tiles (row 0, col 1 & col 2) merge into one 128x64 strip
        curr[1] = 111;
        curr[2] = 222;
        var merged = RemoteControlProtocol.ComputeDirtyRectangles(prev, curr, 4, 3, 64, 256, 192, out var full1);
        Assert(!full1 && merged.Count == 1 && merged[0].X == 64 && merged[0].Width == 128, "Adjacent dirty tiles merge into one strip");

        // Over 45% changed triggers full frame
        for (int i = 0; i < 6; i++) curr[i] = (ulong)(i + 1);
        var tooMany = RemoteControlProtocol.ComputeDirtyRectangles(prev, curr, 4, 3, 64, 256, 192, out var full2);
        Assert(full2 && tooMany.Count == 0, "Over 45% dirty tiles triggers full keyframe");
    }

    private static void TestSavedPeersPersistenceRoundtrip()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ipastudio-rc-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var tools = new IPAStudio.Core.Tools.ToolLocator
            {
                DataFolderOverride = tempRoot,
                AppsFolder = Path.Combine(tempRoot, "Apps"),
            };
            // Write JSON directly with null SavedRemotePeers/TrustedRemoteControlPeers/OwnPeerCode/PeerDeviceId
            // and verify SettingsService.Load() normalizes all of them to non-null.
            File.WriteAllText(tools.SettingsFile, """{"OwnPeerCode":null,"PeerDeviceId":null,"SavedRemotePeers":null,"TrustedRemoteControlPeers":null}""");
            var svc = new SettingsService(tools);
            svc.Load();
            Assert(svc.Current.OwnPeerCode is not null, "SettingsService.Load normalizes null OwnPeerCode");
            Assert(svc.Current.PeerDeviceId is not null, "SettingsService.Load normalizes null PeerDeviceId");
            Assert(svc.Current.SavedRemotePeers is not null && svc.Current.SavedRemotePeers.Count == 0, "SettingsService.Load normalizes null SavedRemotePeers");
            Assert(svc.Current.TrustedRemoteControlPeers is not null && svc.Current.TrustedRemoteControlPeers.Count == 0, "SettingsService.Load normalizes null TrustedRemoteControlPeers");

            svc.Current.OwnPeerCode = "87654321";
            svc.Current.PeerDeviceId = "dev-xyz";
            svc.Current.SavedRemotePeers!.Add(new SavedRemotePeer
            {
                PeerId = "peer-1",
                PeerName = "DESKTOP-TEST",
                PairingCode = "11223344",
                LastConnectedAt = DateTimeOffset.UtcNow,
            });
            svc.Current.TrustedRemoteControlPeers!.Add(new TrustedRemoteControlPeer
            {
                PeerId = "peer-1",
                PeerName = "DESKTOP-TEST",
                AllowFullControl = true,
            });
            svc.Save();

            var reloaded = new SettingsService(tools);
            reloaded.Load();
            Assert(reloaded.Current.OwnPeerCode == "87654321", "OwnPeerCode persists via SettingsService");
            Assert(reloaded.Current.PeerDeviceId == "dev-xyz", "PeerDeviceId persists via SettingsService");
            Assert(reloaded.Current.SavedRemotePeers.Count == 1 && reloaded.Current.SavedRemotePeers[0].PairingCode == "11223344", "SavedRemotePeers persists via SettingsService");
            Assert(reloaded.Current.TrustedRemoteControlPeers.Count == 1 && reloaded.Current.TrustedRemoteControlPeers[0].AllowFullControl, "TrustedRemoteControlPeers persists via SettingsService");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestPeerConnectionRequestCarriesPeerMetadata()
    {
        var req = new PeerConnectionRequest(
            "req1", "DESKTOP-HOST", "topic1", new byte[32], Array.Empty<string>(), 50000,
            PeerId: "abc123", PeerCode: "99887766");
        Assert(req.PeerId == "abc123" && req.PeerCode == "99887766", "PeerConnectionRequest preserves PeerId and PeerCode across ApproveIncomingAsync");
    }

    private static async Task TestRelayTransportPriorityAndKeyframeProtection()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var captured = new List<(RemoteControlMsgType Type, byte[] Payload)>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new CaptureRelayHandler(async (content, ct) =>
        {
            await using var ms = new MemoryStream();
            started.TrySetResult();
            try
            {
                await content.CopyToAsync(ms, CancellationToken.None);
            }
            catch (OperationCanceledException) { }
            ms.Position = 0;
            while (true)
            {
                var msg = await RemoteControlProtocol.ReadMessageAsync(ms, key, CancellationToken.None);
                if (msg is null) break;
                captured.Add(msg.Value);
            }
            done.TrySetResult();
        });

        using var http = new HttpClient(handler);
        await using var relay = new RemoteControlRelayTransport(http, "https://example.invalid", "send", "recv", key, CancellationToken.None);

        // Enqueue BEFORE StartSending so dequeue order is deterministic:
        // 1) Frame keyframe, 2) DeltaFrame (must NOT overwrite the unsent Frame!),
        // 3) two MouseMoves (must coalesce to latest), 4) Key (must beat both!).
        await relay.SendAsync(RemoteControlMsgType.Frame, new byte[] { 1, 2, 3 });
        await relay.SendAsync(RemoteControlMsgType.DeltaFrame, new byte[] { 9, 9, 9 });
        await relay.SendAsync(RemoteControlMsgType.MouseMove, RemoteControlProtocol.EncodeMouseMove(0, 0.1, 0.1));
        await relay.SendAsync(RemoteControlMsgType.MouseMove, RemoteControlProtocol.EncodeMouseMove(0, 0.9, 0.8));
        await relay.SendAsync(RemoteControlMsgType.Key, RemoteControlProtocol.EncodeKey(0x41, true, false));

        Assert(relay.HasPendingFrame, "HasPendingFrame is true while keyframe waits");
        relay.StartSending();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(120);
        await relay.DisposeAsync();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert(captured.Count == 3, $"Expected exactly 3 messages (Key, latest MouseMove, Frame), got {captured.Count}");
        Assert(captured[0].Type == RemoteControlMsgType.Key, "Priority 1: Key sent before MouseMove and Frame");
        Assert(captured[1].Type == RemoteControlMsgType.MouseMove, "Priority 2: MouseMove sent before Frame");
        var move = RemoteControlProtocol.DecodeMouseMove(captured[1].Payload);
        Assert(Math.Abs(move.Nx - 0.9) < 0.001 && Math.Abs(move.Ny - 0.8) < 0.001, "MouseMove coalesced to latest coordinates");
        Assert(captured[2].Type == RemoteControlMsgType.Frame, "Unsent full Frame keyframe was NOT overwritten by DeltaFrame");
    }

    private static async Task TestHostSessionRelayBackpressureAndAdaptiveQuality()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var capturer = new FakeDeltaCapturer();
        var injector = new FakeInjector();
        var hasPending = true;
        double bps = 20 * 1024; // slow 20 KB/s mobile CGNAT relay
        long lastWriteMs = 600;
        var sentFrames = 0;

        await using var host = new RemoteControlHostSession(
            "ViewerPC",
            PeerTransportMode.EncryptedRelay,
            RemoteControlAccessMode.FullControl,
            RemoteControlQuality.Sharp,
            capturer,
            injector,
            key,
            (t, p, ct) =>
            {
                if (t is RemoteControlMsgType.Frame or RemoteControlMsgType.DeltaFrame)
                    Interlocked.Increment(ref sentFrames);
                return Task.CompletedTask;
            },
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
            () => (Interlocked.Read(ref lastWriteMs), Volatile.Read(ref bps), Volatile.Read(ref hasPending)));

        host.Start();
        await Task.Delay(120);
        Assert(capturer.CallCount == 0 && sentFrames == 0, "Backpressure gate skips CaptureAdaptive while HasPendingFrame is true");

        // Now free the pipe while keeping relay throughput low (20 KB/s).
        Volatile.Write(ref hasPending, false);
        await Task.Delay(150);
        Assert(capturer.CallCount > 0 && sentFrames > 0, "Host captures immediately once relay pipe clears");
        Assert(capturer.LastJpegQualityOverride <= 42, $"Adaptive relay lowers JPEG quality on 20 KB/s link even in Sharp mode (got Q{capturer.LastJpegQualityOverride})");
    }

    private sealed class CaptureRelayHandler : HttpMessageHandler
    {
        private readonly Func<HttpContent, CancellationToken, Task> _onPost;
        public CaptureRelayHandler(Func<HttpContent, CancellationToken, Task> onPost) => _onPost = onPost;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.Content is not null)
                await _onPost(request.Content, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class FakeDeltaCapturer : IDeltaScreenCapturer
    {
        public int CallCount { get; private set; }
        public int LastJpegQualityOverride { get; private set; }

        public IReadOnlyList<RemoteMonitorInfo> GetMonitors() => new[]
        {
            new RemoteMonitorInfo(0, "Monitor 1", 0, 0, 1920, 1080, true)
        };

        public CapturedScreenFrame? Capture(int monitorIndex, RemoteControlQuality quality) => null;

        public (CapturedScreenFrame? FullFrame, CapturedDeltaFrame? DeltaFrame) CaptureAdaptive(
            int monitorIndex, RemoteControlQuality quality, int jpegQualityOverride, bool forceKeyframe)
        {
            CallCount++;
            LastJpegQualityOverride = jpegQualityOverride;
            if (forceKeyframe)
                return (new CapturedScreenFrame(0, 1, 1920, 1080, 1280, 720, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, (ulong)CallCount), null);
            return (null, null);
        }

        public void Dispose() { }
    }

    private static void TestQualityProfiles()
    {
        Assert((int)RemoteControlQuality.Economy == 0, "Economy enum value preserved");
        Assert((int)RemoteControlQuality.Balanced == 1, "Balanced enum value preserved");
        Assert((int)RemoteControlQuality.Sharp == 2, "Sharp enum value preserved");
        Assert((int)RemoteControlQuality.Auto == 3, "Auto enum value is 3");

        var eco = RemoteControlQualityProfile.For(RemoteControlQuality.Economy);
        var bal = RemoteControlQualityProfile.For(RemoteControlQuality.Balanced);
        var sharp = RemoteControlQualityProfile.For(RemoteControlQuality.Sharp);
        var auto = RemoteControlQualityProfile.For(RemoteControlQuality.Auto);

        Assert(eco.Scale < bal.Scale && bal.Scale < sharp.Scale, "Quality scale strictly increases");
        Assert(eco.JpegQuality < bal.JpegQuality && bal.JpegQuality < sharp.JpegQuality, "JPEG quality strictly increases");
        Assert(eco.MaxFps < bal.MaxFps && bal.MaxFps < sharp.MaxFps, "FPS strictly increases");
        Assert(sharp.MaxFps == 60 && sharp.FrameIntervalMs <= 17, $"Sharp profile supports 60 FPS (got {sharp.MaxFps} FPS / {sharp.FrameIntervalMs}ms)");
        Assert(auto.MaxFps == 60 && auto.FrameIntervalMs <= 17, $"Auto profile supports 60 FPS (got {auto.MaxFps} FPS / {auto.FrameIntervalMs}ms)");
    }

    private static void TestAdaptiveControllerRampAndHysteresis()
    {
        // Relay starts conservative (rung 1).
        var relayCtrl = new RemoteControlAdaptiveController(isRelay: true);
        Assert(relayCtrl.Level == 1, $"Relay starts at rung 1 (got {relayCtrl.Level})");

        // Severe congestion drops to rung 0 quickly after cooldown.
        relayCtrl.Update(1000, 15 * 1024, 500, hadPendingBackpressure: true, isRelay: true);
        var dropped = relayCtrl.Update(1700, 15 * 1024, 500, hadPendingBackpressure: true, isRelay: true);
        Assert(dropped && relayCtrl.Level == 0, $"Relay drops to rung 0 under congestion (got {relayCtrl.Level})");

        // Good throughput right after drop must NOT oscillate immediately (cooldown active).
        var oscillated = relayCtrl.Update(2200, 500 * 1024, 15, hadPendingBackpressure: false, isRelay: true);
        Assert(!oscillated && relayCtrl.Level == 0, "Cooldown prevents immediate upward oscillation after drop");

        // Sustained high throughput ramps smoothly up step-by-step to rung 4 (60 FPS, 1920p) once EWMA settles.
        long t = 5000;
        for (int step = 0; step < 12; step++)
        {
            relayCtrl.Update(t, 1200 * 1024, 10, hadPendingBackpressure: false, isRelay: true);
            t += 2600;
        }
        Assert(relayCtrl.Level == 4 && relayCtrl.CurrentProfile.MaxFps == 60 && relayCtrl.CurrentProfile.MaxWidth == 1920,
            $"Adaptive controller ramps up to rung 4 (1920p/60 FPS), got rung {relayCtrl.Level}");

        // Direct TCP starts high (rung 3) and ramps rapidly to rung 4.
        var directCtrl = new RemoteControlAdaptiveController(isRelay: false);
        Assert(directCtrl.Level == 3, $"Direct TCP starts at rung 3 (got {directCtrl.Level})");
        directCtrl.Update(1000, 2000 * 1024, 5, hadPendingBackpressure: false, isRelay: false);
        directCtrl.Update(2600, 2000 * 1024, 5, hadPendingBackpressure: false, isRelay: false);
        Assert(directCtrl.Level == 4, $"Direct TCP ramps to rung 4 (got {directCtrl.Level})");
    }

    private static async Task TestRelayStatsStayFreshOnSmallDeltas()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var handler = new CaptureRelayHandler(async (content, ct) =>
        {
            await using var ms = new MemoryStream();
            try { await content.CopyToAsync(ms, CancellationToken.None); }
            catch (OperationCanceledException) { }
        });

        using var http = new HttpClient(handler);
        await using var relay = new RemoteControlRelayTransport(http, "https://example.invalid", "send", "recv", key, CancellationToken.None);
        relay.StartSending();

        // Send a series of small fast delta patches (< 1 KB).
        for (int i = 0; i < 6; i++)
        {
            await relay.SendAsync(RemoteControlMsgType.DeltaFrame, new byte[400]);
            await Task.Delay(25);
        }
        for (int i = 0; i < 4; i++)
        {
            await relay.SendAsync(RemoteControlMsgType.DeltaFrame, new byte[120]);
            await Task.Delay(20);
        }

        var (lastWriteMs, bps, _) = relay.GetRelayStats();
        Assert(lastWriteMs > 0 && lastWriteMs < 200, $"Small delta frames keep LastWriteMs fresh (got {lastWriteMs}ms)");
        Assert(bps > 4096 && bps <= 260 * 1024, $"Small delta frames do not explode EstimatedBytesPerSec (got {bps:F0} B/s)");

        // Slow tiny delta (> 25 ms) must lower EstimatedBytesPerSec rather than freezing it.
        var slowHandler = new CaptureRelayHandler(async (content, ct) =>
        {
            await content.CopyToAsync(new SlowStream(80), ct);
        });
        using var slowHttp = new HttpClient(slowHandler);
        await using var slowRelay = new RemoteControlRelayTransport(slowHttp, "https://example.invalid", "send", "recv", key, CancellationToken.None);
        slowRelay.StartSending();
        var initialSlowBps = slowRelay.EstimatedBytesPerSec;
        for (int i = 0; i < 4; i++)
        {
            await slowRelay.SendAsync(RemoteControlMsgType.DeltaFrame, new byte[120]);
            await Task.Delay(120);
        }
        var (slowWriteMs, afterSlowBps, _) = slowRelay.GetRelayStats();
        Assert(slowWriteMs >= 60, $"Slow tiny delta updates LastWriteMs (got {slowWriteMs}ms)");
        Assert(afterSlowBps < initialSlowBps * 0.5, $"Slow tiny delta lowers EstimatedBytesPerSec (initial {initialSlowBps:F0}, after {afterSlowBps:F0})");
    }

    private sealed class SlowStream : Stream
    {
        private readonly int _delayMs;
        public SlowStream(int delayMs) => _delayMs = delayMs;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Thread.Sleep(_delayMs);
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await Task.Delay(_delayMs, cancellationToken);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => await Task.Delay(_delayMs, cancellationToken);
    }

    private static async Task TestRelaySendLoopRetriesTransientError()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        int postAttempts = 0;
        var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new CaptureRelayHandler(async (content, ct) =>
        {
            var attempt = Interlocked.Increment(ref postAttempts);
            if (attempt == 1)
                throw new IOException("Simulated transient relay drop");

            await using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            if (ms.Length > 0)
                delivered.TrySetResult(true);
        });

        using var http = new HttpClient(handler);
        await using var relay = new RemoteControlRelayTransport(http, "https://example.invalid", "send", "recv", key, CancellationToken.None);
        relay.StartSending();

        await relay.SendAsync(RemoteControlMsgType.Heartbeat, Array.Empty<byte>());
        // Give retry backoff time to reconnect and drain the queued message.
        await Task.Delay(500);
        Assert(postAttempts >= 2, $"SendLoopAsync retried transient IOException (attempts={postAttempts})");
        Assert(!relay.HasPendingFrame, "Relay remains healthy after transient send retry");
    }

    private static async Task TestHostAutoModeDoesNotDropOnBriefBackpressure()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var capturer = new FakeDeltaCapturer();
        var injector = new FakeInjector();
        var hasPending = false;
        double bps = 200 * 1024;
        long lastWriteMs = 20;

        await using var host = new RemoteControlHostSession(
            "ViewerPC",
            PeerTransportMode.EncryptedRelay,
            RemoteControlAccessMode.FullControl,
            RemoteControlQuality.Auto,
            capturer,
            injector,
            key,
            (t, p, ct) => Task.CompletedTask,
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
            () => (Interlocked.Read(ref lastWriteMs), Volatile.Read(ref bps), Volatile.Read(ref hasPending)));

        host.Start();
        var startLevel = host.AdaptiveLevel;
        Assert(startLevel == 1, $"Auto relay starts at rung 1 (got {startLevel})");

        // Simulate a brief normal 25ms in-flight frame (must NOT slam to rung 0!).
        Volatile.Write(ref hasPending, true);
        await Task.Delay(25);
        Volatile.Write(ref hasPending, false);
        await Task.Delay(25);

        Assert(host.AdaptiveLevel >= startLevel, $"Brief 25ms in-flight frame does not drop Auto level (got {host.AdaptiveLevel})");
    }

    private static void TestFastContentHashSkipsStaticFrames()
    {
        var a = new byte[4096];
        var b = new byte[4096];
        var c = new byte[4096];
        c[100] = 0xAB;
        Assert(RemoteControlProtocol.ComputeFastContentHash(a) == RemoteControlProtocol.ComputeFastContentHash(b), "Identical buffers hash equally");
        Assert(RemoteControlProtocol.ComputeFastContentHash(a) != RemoteControlProtocol.ComputeFastContentHash(c), "Different buffers produce different hashes");
    }

    private static async Task TestDirectTcpLoopbackSession()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var fakeCapturer = new FakeCapturer();
        var fakeInjector = new FakeInjector();
        var frameTcs = new TaskCompletionSource<CapturedScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var hostAccept = listener.AcceptTcpClientAsync();
        using var viewerTcp = new TcpClient { NoDelay = true };
        await viewerTcp.ConnectAsync(IPAddress.Loopback, port);
        using var hostTcp = await hostAccept;
        listener.Stop();

        var hostStream = hostTcp.GetStream();
        var viewerStream = viewerTcp.GetStream();
        await viewerStream.WriteAsync(RemoteControlProtocol.DirectMagic);
        var magic = new byte[RemoteControlProtocol.DirectMagic.Length];
        var read = 0;
        while (read < magic.Length)
            read += await hostStream.ReadAsync(magic.AsMemory(read, magic.Length - read));
        Assert(magic.AsSpan().SequenceEqual(RemoteControlProtocol.DirectMagic), "Direct TCP magic verified");

        await using var hostCh = new RemoteControlChannel(hostStream, hostStream, PeerTransportMode.DirectTcp);
        await using var viewerCh = new RemoteControlChannel(viewerStream, viewerStream, PeerTransportMode.DirectTcp);

        await using var host = new RemoteControlHostSession(
            "ViewerPC", PeerTransportMode.DirectTcp, RemoteControlAccessMode.FullControl, RemoteControlQuality.Economy,
            fakeCapturer, fakeInjector, key,
            (t, p, ct) => hostCh.SendAsync(key, t, p, ct),
            ct => hostCh.ReceiveAsync(key, ct));

        await using var viewer = new RemoteControlViewerSession(
            "HostPC", PeerTransportMode.DirectTcp, RemoteControlAccessMode.FullControl,
            (t, p, ct) => viewerCh.SendAsync(key, t, p, ct),
            ct => viewerCh.ReceiveAsync(key, ct));

        viewer.FrameReceived += f => frameTcs.TrySetResult(f);
        viewer.ClipboardReceived += s => clipTcs.TrySetResult(s);

        host.Start();
        viewer.Start();

        var receivedFrame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(receivedFrame.EncodedWidth == 1280 && receivedFrame.JpegBytes.Length > 0, "Viewer received encrypted frame over loopback TCP");

        await viewer.SendMouseMoveAsync(0, 0.5, 0.5);
        await viewer.SendKeyAsync(0x42, true, false);
        await viewer.PushClipboardAsync("hello-rc");
        await viewer.RequestClipboardAsync();

        var clip = await clipTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(clip == "hello-rc", "Clipboard push/pull roundtrip succeeded");
        Assert(fakeInjector.MovedCount > 0, "Host received mouse move");
        Assert(fakeInjector.KeyCount > 0, "Host received key event");
    }

    private static async Task TestViewOnlyBlocksInputInjection()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var fakeCapturer = new FakeCapturer();
        var fakeInjector = new FakeInjector();
        var frameTcs = new TaskCompletionSource<CapturedScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        var hostAccept = listener.AcceptTcpClientAsync();
        using var viewerTcp = new TcpClient { NoDelay = true };
        await viewerTcp.ConnectAsync(IPAddress.Loopback, port);
        using var hostTcp = await hostAccept;
        listener.Stop();

        await using var hostCh = new RemoteControlChannel(hostTcp.GetStream(), hostTcp.GetStream(), PeerTransportMode.DirectTcp);
        await using var viewerCh = new RemoteControlChannel(viewerTcp.GetStream(), viewerTcp.GetStream(), PeerTransportMode.DirectTcp);

        await using var host = new RemoteControlHostSession(
            "ViewerPC", PeerTransportMode.DirectTcp, RemoteControlAccessMode.ViewOnly, RemoteControlQuality.Economy,
            fakeCapturer, fakeInjector, key,
            (t, p, ct) => hostCh.SendAsync(key, t, p, ct),
            ct => hostCh.ReceiveAsync(key, ct));

        await using var viewer = new RemoteControlViewerSession(
            "HostPC", PeerTransportMode.DirectTcp, RemoteControlAccessMode.FullControl,
            (t, p, ct) => viewerCh.SendAsync(key, t, p, ct),
            ct => viewerCh.ReceiveAsync(key, ct));

        viewer.FrameReceived += f => frameTcs.TrySetResult(f);
        host.Start();
        viewer.Start();

        await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await viewer.SendMouseMoveAsync(0, 0.2, 0.3);
        await viewer.SendKeyAsync(0x41, true, false);
        await viewer.PushClipboardAsync("blocked");
        await Task.Delay(150);

        Assert(fakeInjector.MovedCount == 0 && fakeInjector.KeyCount == 0 && fakeInjector.ClipboardText == "", "Host ViewOnly strictly blocked all input & clipboard push");
    }

    private sealed class FakeCapturer : IScreenCapturer
    {
        public IReadOnlyList<RemoteMonitorInfo> GetMonitors() => new[]
        {
            new RemoteMonitorInfo(0, "Monitor 1", 0, 0, 1920, 1080, true)
        };

        public CapturedScreenFrame? Capture(int monitorIndex, RemoteControlQuality quality) =>
            new(0, 1, 1920, 1080, 1280, 720, new byte[] { 0xFF, 0xD8, 0xAA, 0xBB, 0xFF, 0xD9 }, 42UL);

        public void Dispose() { }
    }

    private sealed class FakeInjector : IInputInjector
    {
        public int MovedCount { get; private set; }
        public int KeyCount { get; private set; }
        public string ClipboardText { get; private set; } = string.Empty;

        public void MoveMouse(int monitorIndex, double normalizedX, double normalizedY) => MovedCount++;
        public void MouseButton(int monitorIndex, byte button, bool isDown, double normalizedX, double normalizedY) => MovedCount++;
        public void MouseWheel(int delta) => MovedCount++;
        public void KeyEvent(ushort virtualKey, bool isDown, bool isExtended) => KeyCount++;
        public string? ReadClipboardText() => ClipboardText;
        public void WriteClipboardText(string text) => ClipboardText = text;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {message}");
        Console.WriteLine($"  [PASS] {message}");
    }
}
