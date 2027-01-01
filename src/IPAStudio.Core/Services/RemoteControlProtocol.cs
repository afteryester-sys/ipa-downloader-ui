using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IPAStudio.Core.Services;

/// <summary>Quality and bandwidth profile for in-app PC-to-PC remote control.</summary>
public enum RemoteControlQuality
{
    /// <summary>Optimized for mobile tethering / CGNAT (72% scale, JPEG Q55, up to 30 FPS).</summary>
    Economy = 0,

    /// <summary>Balanced sharpness and traffic (88% scale, JPEG Q70, up to 45 FPS).</summary>
    Balanced = 1,

    /// <summary>Full resolution for LAN / fast broadband (100% scale, JPEG Q82, up to 60 FPS).</summary>
    Sharp = 2,

    /// <summary>Automatic adaptive quality, resolution, and FPS up to 60 FPS.</summary>
    Auto = 3,
}

/// <summary>Permission granted to a paired peer for a remote control session.</summary>
public enum RemoteControlAccessMode
{
    ViewOnly = 0,
    FullControl = 1,
}

/// <summary>Saved consent entry when the user selects "Remember for this PC".</summary>
public sealed class TrustedRemoteControlPeer
{
    public string PeerId { get; set; } = string.Empty;
    public string PeerName { get; set; } = string.Empty;
    public bool AllowFullControl { get; set; }
    public DateTimeOffset RememberedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Saved PC entry for one-click reconnection in Data Transfer → Internet.</summary>
public sealed class SavedRemotePeer
{
    public string PeerId { get; set; } = string.Empty;
    public string PeerName { get; set; } = string.Empty;
    public string PairingCode { get; set; } = string.Empty;
    public DateTimeOffset LastConnectedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool AutoApprove { get; set; }
}

public sealed record RemoteControlQualityProfile(double Scale, int JpegQuality, int MaxFps, int MaxWidth)
{
    /// <summary>Target capture interval in milliseconds (clamped to ~60 FPS minimum of 16ms).</summary>
    public int FrameIntervalMs => Math.Max(16, 1000 / Math.Max(1, MaxFps));

    public static RemoteControlQualityProfile For(RemoteControlQuality quality) => quality switch
    {
        RemoteControlQuality.Sharp => new(1.0, 82, 60, 1920),
        RemoteControlQuality.Balanced => new(0.88, 70, 45, 1600),
        RemoteControlQuality.Auto => new(0.88, 70, 60, 1600),
        _ => new(0.72, 55, 30, 1280),
    };
}

public sealed record RemoteMonitorInfo(int Index, string Name, int Left, int Top, int Width, int Height, bool IsPrimary);

public sealed record CapturedScreenFrame(
    int MonitorIndex,
    int MonitorCount,
    int SourceWidth,
    int SourceHeight,
    int EncodedWidth,
    int EncodedHeight,
    byte[] JpegBytes,
    ulong ContentHash);

public sealed record RemoteControlDeltaPatch(int X, int Y, int Width, int Height, byte[] JpegBytes);

public sealed record CapturedDeltaFrame(
    int MonitorIndex,
    int MonitorCount,
    int SourceWidth,
    int SourceHeight,
    int EncodedWidth,
    int EncodedHeight,
    IReadOnlyList<RemoteControlDeltaPatch> Patches);

public readonly record struct DirtyRect(int X, int Y, int Width, int Height);

public interface IScreenCapturer : IDisposable
{
    IReadOnlyList<RemoteMonitorInfo> GetMonitors();
    CapturedScreenFrame? Capture(int monitorIndex, RemoteControlQuality quality);
}

public interface IDeltaScreenCapturer : IScreenCapturer
{
    /// <summary>
    /// Captures either a full keyframe, a compact delta frame containing only changed
    /// tile strips, or null when the screen is completely unchanged.
    /// </summary>
    (CapturedScreenFrame? FullFrame, CapturedDeltaFrame? DeltaFrame) CaptureAdaptive(
        int monitorIndex,
        RemoteControlQuality quality,
        int jpegQualityOverride,
        bool forceKeyframe);

    /// <summary>
    /// Captures using an explicit adaptive profile (scale, maxWidth, jpegQuality).
    /// Defaults to <see cref="CaptureAdaptive"/> so existing implementations remain compatible.
    /// </summary>
    (CapturedScreenFrame? FullFrame, CapturedDeltaFrame? DeltaFrame) CaptureAdaptiveProfile(
        int monitorIndex,
        RemoteControlQualityProfile profile,
        bool forceKeyframe)
    {
        var approx = profile.MaxWidth >= 1800
            ? RemoteControlQuality.Sharp
            : profile.MaxWidth >= 1500
                ? RemoteControlQuality.Balanced
                : RemoteControlQuality.Economy;
        return CaptureAdaptive(monitorIndex, approx, profile.JpegQuality, forceKeyframe);
    }
}

public interface IInputInjector
{
    void MoveMouse(int monitorIndex, double normalizedX, double normalizedY);
    void MouseButton(int monitorIndex, byte button, bool isDown, double normalizedX, double normalizedY);
    void MouseWheel(int delta);
    void KeyEvent(ushort virtualKey, bool isDown, bool isExtended);
    string? ReadClipboardText();
    void WriteClipboardText(string text);
}

public enum RemoteControlMsgType : byte
{
    Frame = 1,
    MouseMove = 2,
    MouseButton = 3,
    MouseWheel = 4,
    Key = 5,
    SwitchMonitor = 6,
    SetQuality = 7,
    ClipboardPush = 8,
    ClipboardRequest = 9,
    ClipboardData = 10,
    Heartbeat = 11,
    Stop = 12,
    DeltaFrame = 13,
}

public sealed record RemoteControlSignal(
    string Type,
    string RequestId,
    string FromPeerId,
    string FromName,
    string Mode,
    string HostToViewerTopic,
    string ViewerToHostTopic,
    int DirectPort,
    string? Reason = null);

public sealed record RemoteControlIncomingRequest(
    string RequestId,
    string PeerId,
    string PeerName,
    RemoteControlAccessMode RequestedMode,
    string HostToViewerTopic,
    string ViewerToHostTopic,
    int PeerDirectPort);

public sealed record RemoteControlSessionInfo(
    string RequestId,
    string PeerId,
    string PeerName,
    RemoteControlAccessMode Mode,
    PeerTransportMode Transport,
    string HostToViewerTopic,
    string ViewerToHostTopic,
    string? DirectIp,
    int DirectPort);

/// <summary>
/// Shared binary framing + AES-256-GCM transport helpers for bidirectional
/// in-app remote desktop (works identically over Direct TCP and ppng.io Relay).
/// </summary>
public static class RemoteControlProtocol
{
    public static readonly byte[] DirectMagic = "IPARC1\0\0"u8.ToArray();
    public const int MaxFramePayloadBytes = 8 * 1024 * 1024;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public static byte[] EncodeFramePayload(CapturedScreenFrame frame)
    {
        var full = new byte[18 + frame.JpegBytes.Length];
        full[0] = (byte)Math.Clamp(frame.MonitorIndex, 0, 255);
        full[1] = (byte)Math.Clamp(frame.MonitorCount, 1, 255);
        BinaryPrimitives.WriteInt32LittleEndian(full.AsSpan(2, 4), frame.SourceWidth);
        BinaryPrimitives.WriteInt32LittleEndian(full.AsSpan(6, 4), frame.SourceHeight);
        BinaryPrimitives.WriteInt32LittleEndian(full.AsSpan(10, 4), frame.EncodedWidth);
        BinaryPrimitives.WriteInt32LittleEndian(full.AsSpan(14, 4), frame.EncodedHeight);
        Buffer.BlockCopy(frame.JpegBytes, 0, full, 18, frame.JpegBytes.Length);
        return full;
    }

    public static bool TryDecodeFramePayload(ReadOnlySpan<byte> payload, out CapturedScreenFrame frame)
    {
        frame = null!;
        if (payload.Length < 19) return false;
        int monIdx = payload[0];
        int monCount = Math.Max(1, (int)payload[1]);
        int srcW = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(2, 4));
        int srcH = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(6, 4));
        int encW = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(10, 4));
        int encH = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(14, 4));
        var jpeg = payload[18..].ToArray();
        frame = new CapturedScreenFrame(monIdx, monCount, srcW, srcH, encW, encH, jpeg, 0);
        return true;
    }

    public static byte[] EncodeDeltaFramePayload(CapturedDeltaFrame frame)
    {
        var patchCount = Math.Clamp(frame.Patches.Count, 0, ushort.MaxValue);
        var totalSize = 20;
        for (int i = 0; i < patchCount; i++)
            totalSize += 12 + frame.Patches[i].JpegBytes.Length;

        var buf = new byte[totalSize];
        buf[0] = (byte)Math.Clamp(frame.MonitorIndex, 0, 255);
        buf[1] = (byte)Math.Clamp(frame.MonitorCount, 1, 255);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(2, 4), frame.SourceWidth);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(6, 4), frame.SourceHeight);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(10, 4), frame.EncodedWidth);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(14, 4), frame.EncodedHeight);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), (ushort)patchCount);

        int offset = 20;
        for (int i = 0; i < patchCount; i++)
        {
            var p = frame.Patches[i];
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)Math.Clamp(p.X, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset + 2, 2), (ushort)Math.Clamp(p.Y, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset + 4, 2), (ushort)Math.Clamp(p.Width, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset + 6, 2), (ushort)Math.Clamp(p.Height, 0, ushort.MaxValue));
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset + 8, 4), p.JpegBytes.Length);
            Buffer.BlockCopy(p.JpegBytes, 0, buf, offset + 12, p.JpegBytes.Length);
            offset += 12 + p.JpegBytes.Length;
        }
        return buf;
    }

    public static bool TryDecodeDeltaFramePayload(ReadOnlySpan<byte> payload, out CapturedDeltaFrame frame)
    {
        frame = null!;
        if (payload.Length < 20) return false;
        int monIdx = payload[0];
        int monCount = Math.Max(1, (int)payload[1]);
        int srcW = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(2, 4));
        int srcH = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(6, 4));
        int encW = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(10, 4));
        int encH = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(14, 4));
        int patchCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(18, 2));

        var patches = new List<RemoteControlDeltaPatch>(patchCount);
        int offset = 20;
        for (int i = 0; i < patchCount; i++)
        {
            if (offset + 12 > payload.Length) return false;
            int x = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            int y = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + 2, 2));
            int w = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + 4, 2));
            int h = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + 6, 2));
            int len = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset + 8, 4));
            if (len <= 0 || offset + 12 + len > payload.Length) return false;
            var jpeg = payload.Slice(offset + 12, len).ToArray();
            patches.Add(new RemoteControlDeltaPatch(x, y, w, h, jpeg));
            offset += 12 + len;
        }

        frame = new CapturedDeltaFrame(monIdx, monCount, srcW, srcH, encW, encH, patches);
        return true;
    }

    /// <summary>
    /// Computes merged horizontal dirty rectangles from per-tile content hashes.
    /// Sets <paramref name="shouldSendFullFrame"/> when more than 45% of tiles changed.
    /// </summary>
    public static List<DirtyRect> ComputeDirtyRectangles(
        ReadOnlySpan<ulong> prevHashes,
        ReadOnlySpan<ulong> currHashes,
        int cols,
        int rows,
        int tileSize,
        int frameWidth,
        int frameHeight,
        out bool shouldSendFullFrame)
    {
        shouldSendFullFrame = false;
        int totalTiles = cols * rows;
        if (prevHashes.Length != totalTiles || currHashes.Length != totalTiles || totalTiles <= 0)
        {
            shouldSendFullFrame = true;
            return new List<DirtyRect>();
        }

        int changedTiles = 0;
        var rects = new List<DirtyRect>();
        for (int row = 0; row < rows; row++)
        {
            int y = row * tileSize;
            int h = Math.Min(tileSize, frameHeight - y);
            if (h <= 0) continue;

            int runStart = -1;
            for (int col = 0; col < cols; col++)
            {
                int idx = row * cols + col;
                bool dirty = prevHashes[idx] != currHashes[idx];
                if (dirty)
                {
                    changedTiles++;
                    if (runStart < 0) runStart = col;
                }
                else if (runStart >= 0)
                {
                    int x = runStart * tileSize;
                    int right = Math.Min(col * tileSize, frameWidth);
                    if (right > x)
                        rects.Add(new DirtyRect(x, y, right - x, h));
                    runStart = -1;
                }
            }

            if (runStart >= 0)
            {
                int x = runStart * tileSize;
                int right = frameWidth;
                if (right > x)
                    rects.Add(new DirtyRect(x, y, right - x, h));
            }
        }

        if (changedTiles == 0)
            return rects;

        if (changedTiles * 100 > totalTiles * 45 || rects.Count > 24)
        {
            shouldSendFullFrame = true;
            rects.Clear();
        }
        return rects;
    }

    public static byte[] EncodeMouseMove(int monitorIndex, double nx, double ny)
    {
        var buf = new byte[9];
        buf[0] = (byte)Math.Clamp(monitorIndex, 0, 255);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(1, 4), (float)Math.Clamp(nx, 0, 1));
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(5, 4), (float)Math.Clamp(ny, 0, 1));
        return buf;
    }

    public static (int MonitorIndex, double Nx, double Ny) DecodeMouseMove(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 9) return (0, 0, 0);
        return (payload[0],
            Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(1, 4)), 0, 1),
            Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(5, 4)), 0, 1));
    }

    public static byte[] EncodeMouseButton(int monitorIndex, byte button, bool isDown, double nx, double ny)
    {
        var buf = new byte[11];
        buf[0] = (byte)Math.Clamp(monitorIndex, 0, 255);
        buf[1] = button;
        buf[2] = isDown ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(3, 4), (float)Math.Clamp(nx, 0, 1));
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(7, 4), (float)Math.Clamp(ny, 0, 1));
        return buf;
    }

    public static (int MonitorIndex, byte Button, bool IsDown, double Nx, double Ny) DecodeMouseButton(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 11) return (0, 0, false, 0, 0);
        return (payload[0], payload[1], payload[2] != 0,
            Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(3, 4)), 0, 1),
            Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(7, 4)), 0, 1));
    }

    public static byte[] EncodeMouseWheel(int delta)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, delta);
        return buf;
    }

    public static int DecodeMouseWheel(ReadOnlySpan<byte> payload) =>
        payload.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(payload) : 0;

    public static byte[] EncodeKey(ushort vk, bool isDown, bool isExtended)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), vk);
        buf[2] = isDown ? (byte)1 : (byte)0;
        buf[3] = isExtended ? (byte)1 : (byte)0;
        return buf;
    }

    public static (ushort Vk, bool IsDown, bool IsExtended) DecodeKey(ReadOnlySpan<byte> payload) =>
        payload.Length >= 4
            ? (BinaryPrimitives.ReadUInt16LittleEndian(payload[..2]), payload[2] != 0, payload[3] != 0)
            : ((ushort)0, false, false);

    public static ulong ComputeFastContentHash(ReadOnlySpan<byte> bytes)
    {
        // Fast FNV-1a stride sample for static-screen skipping (zero alloc, ~0.05ms per frame).
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset ^ (ulong)bytes.Length;
        int stride = Math.Max(1, bytes.Length / 1024);
        for (int i = 0; i < bytes.Length; i += stride)
        {
            hash ^= bytes[i];
            hash *= prime;
        }
        return hash;
    }

    public static async Task WriteMessageAsync(
        Stream stream, byte[] key, RemoteControlMsgType type, ReadOnlyMemory<byte> payload,
        SemaphoreSlim? writeLock = null, CancellationToken ct = default)
    {
        var plainLen = 1 + payload.Length;
        var plain = new byte[plainLen];
        plain[0] = (byte)type;
        if (!payload.IsEmpty)
            payload.Span.CopyTo(plain.AsSpan(1));

        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        var cipher = new byte[plain.Length];

        using (var aes = new AesGcm(key, TagBytes))
            aes.Encrypt(nonce, plain, cipher, tag);

        var header = new byte[4 + NonceBytes + TagBytes];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), cipher.Length);
        nonce.CopyTo(header.AsSpan(4, NonceBytes));
        tag.CopyTo(header.AsSpan(4 + NonceBytes, TagBytes));

        if (writeLock is not null)
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(cipher, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock?.Release();
        }
    }

    public static async Task<(RemoteControlMsgType Type, byte[] Payload)?> ReadMessageAsync(
        Stream stream, byte[] key, CancellationToken ct = default)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
            return null;

        var cipherLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (cipherLen <= 0 || cipherLen > MaxFramePayloadBytes)
            return null;

        var nonce = new byte[NonceBytes];
        var tag = new byte[TagBytes];
        var cipher = new byte[cipherLen];

        if (!await ReadExactAsync(stream, nonce, ct).ConfigureAwait(false)) return null;
        if (!await ReadExactAsync(stream, tag, ct).ConfigureAwait(false)) return null;
        if (!await ReadExactAsync(stream, cipher, ct).ConfigureAwait(false)) return null;

        var plain = new byte[cipherLen];
        using (var aes = new AesGcm(key, TagBytes))
            aes.Decrypt(nonce, cipher, tag, plain);

        if (plain.Length < 1) return null;
        var type = (RemoteControlMsgType)plain[0];
        var payload = plain.Length > 1 ? plain[1..] : Array.Empty<byte>();
        return (type, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    public static string GeneratePipeTopic(string prefix) =>
        $"{prefix}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant()}";
}

/// <summary>
/// Writable stream that buffers encrypted remote-control frames and pushes them over
/// HTTPS POST to a ppng.io simplex pipe (works behind mobile CGNAT without port forwarding).
/// Uses a clean streaming PushStreamContent-like wrapper with zero extra dependencies.
/// </summary>
public sealed class RelayPushStream : Stream
{
    private readonly Stream _inner;
    private readonly CancellationToken _ct;

    public RelayPushStream(Stream inner, CancellationToken ct)
    {
        _inner = inner;
        _ct = ct;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        _inner.WriteAsync(buffer, cancellationToken == CancellationToken.None ? _ct : cancellationToken);
}

/// <summary>
/// Minimal duplex abstraction over either a Direct TCP socket or a pair of ppng.io relay pipes.
/// </summary>
public sealed class RemoteControlChannel : IAsyncDisposable
{
    public Stream ReadStream { get; }
    public Stream WriteStream { get; }
    public PeerTransportMode TransportMode { get; }
    public SemaphoreSlim WriteLock { get; } = new(1, 1);
    private readonly IDisposable[] _owned;

    public RemoteControlChannel(Stream readStream, Stream writeStream, PeerTransportMode mode, params IDisposable[] owned)
    {
        ReadStream = readStream;
        WriteStream = writeStream;
        TransportMode = mode;
        _owned = owned;
    }

    public Task SendAsync(byte[] key, RemoteControlMsgType type, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        RemoteControlProtocol.WriteMessageAsync(WriteStream, key, type, payload, WriteLock, ct);

    public Task<(RemoteControlMsgType Type, byte[] Payload)?> ReceiveAsync(byte[] key, CancellationToken ct) =>
        RemoteControlProtocol.ReadMessageAsync(ReadStream, key, ct);

    public ValueTask DisposeAsync()
    {
        foreach (var d in _owned)
        {
            try { d.Dispose(); } catch { }
        }
        try { WriteLock.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }
}
