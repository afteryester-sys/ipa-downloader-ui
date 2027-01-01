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
        TestQualityProfiles();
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

    private static void TestQualityProfiles()
    {
        var eco = RemoteControlQualityProfile.For(RemoteControlQuality.Economy);
        var bal = RemoteControlQualityProfile.For(RemoteControlQuality.Balanced);
        var sharp = RemoteControlQualityProfile.For(RemoteControlQuality.Sharp);

        Assert(eco.Scale < bal.Scale && bal.Scale < sharp.Scale, "Quality scale strictly increases");
        Assert(eco.JpegQuality < bal.JpegQuality && bal.JpegQuality < sharp.JpegQuality, "JPEG quality strictly increases");
        Assert(eco.MaxFps < bal.MaxFps && bal.MaxFps < sharp.MaxFps, "FPS strictly increases");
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
