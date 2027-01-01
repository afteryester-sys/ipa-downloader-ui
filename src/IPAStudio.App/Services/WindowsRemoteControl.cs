using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Services;

/// <summary>
/// Pure Win32 GDI + WPF JpegBitmapEncoder screen capturer with multi-monitor support,
/// cursor overlay, fast static-frame hashing, and zero external dependencies.
/// </summary>
public sealed class WindowsScreenCapturer : IDeltaScreenCapturer
{
    private const int TileSize = 64;
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const int CURSOR_SHOWING = 0x00000001;
    private const int DI_NORMAL = 0x0003;
    private const int MONITORINFOF_PRIMARY = 0x00000001;
    private const int DIB_RGB_COLORS = 0;
    private const int BI_RGB = 0;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int COLORONCOLOR = 3;
    private const int HALFTONE = 4;

    private static IReadOnlyList<RemoteMonitorInfo>? _cachedMonitors;
    private static long _monitorsCacheTick;
    private static readonly object _monitorsLock = new();

    private byte[]? _pixelBuf;
    private ulong[]? _prevTileHashes;
    private ulong[]? _currTileHashes;
    private int _prevEncW;
    private int _prevEncH;
    private int _prevMonitorIndex = -1;

    // Cached GDI resources to avoid per-frame kernel bitmap/DC allocation overhead.
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldObj;
    private int _gdiW;
    private int _gdiH;

    private readonly MemoryStream _jpegMs = new(64 * 1024);
    private bool _disposed;

    public IReadOnlyList<RemoteMonitorInfo> GetMonitors() => EnumerateMonitors();

    public static IReadOnlyList<RemoteMonitorInfo> EnumerateMonitors(bool forceRefresh = false)
    {
        var now = Environment.TickCount64;
        lock (_monitorsLock)
        {
            if (!forceRefresh && _cachedMonitors is not null && (now - _monitorsCacheTick) < 2500)
                return _cachedMonitors;
        }

        var list = new List<RemoteMonitorInfo>();
        MonitorEnumProc callback = (IntPtr hMon, IntPtr hdc, ref RECT lprc, IntPtr data) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref info))
            {
                int idx = list.Count;
                bool isPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
                int w = info.rcMonitor.Right - info.rcMonitor.Left;
                int h = info.rcMonitor.Bottom - info.rcMonitor.Top;
                list.Add(new RemoteMonitorInfo(
                    idx,
                    isPrimary ? $"Монитор {idx + 1} (основной)" : $"Монитор {idx + 1}",
                    info.rcMonitor.Left,
                    info.rcMonitor.Top,
                    w,
                    h,
                    isPrimary));
            }
            return true;
        };

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        if (list.Count == 0)
        {
            list.Add(new RemoteMonitorInfo(0, "Монитор 1",
                0, 0,
                Math.Max(1, GetSystemMetrics(0)),
                Math.Max(1, GetSystemMetrics(1)),
                true));
        }
        lock (_monitorsLock)
        {
            _cachedMonitors = list;
            _monitorsCacheTick = now;
        }
        return list;
    }

    public (CapturedScreenFrame? FullFrame, CapturedDeltaFrame? DeltaFrame) CaptureAdaptive(
        int monitorIndex,
        RemoteControlQuality quality,
        int jpegQualityOverride,
        bool forceKeyframe)
    {
        var profile = RemoteControlQualityProfile.For(quality) with { JpegQuality = Math.Clamp(jpegQualityOverride, 30, 95) };
        return CaptureAdaptiveProfile(monitorIndex, profile, forceKeyframe);
    }

    public (CapturedScreenFrame? FullFrame, CapturedDeltaFrame? DeltaFrame) CaptureAdaptiveProfile(
        int monitorIndex,
        RemoteControlQualityProfile profile,
        bool forceKeyframe)
    {
        if (_disposed) return (null, null);

        var raw = CaptureIntoBuffer(monitorIndex, profile);
        if (raw is null) return (null, null);

        var (mon, monCount, srcW, srcH, encW, encH, stride) = raw.Value;
        int cols = (encW + TileSize - 1) / TileSize;
        int rows = (encH + TileSize - 1) / TileSize;
        int totalTiles = cols * rows;

        if (_currTileHashes is null || _currTileHashes.Length != totalTiles)
            _currTileHashes = new ulong[totalTiles];

        ComputeTileHashes(_pixelBuf!, encW, encH, stride, cols, rows, _currTileHashes);

        bool reset = forceKeyframe
                     || _prevTileHashes is null
                     || _prevTileHashes.Length != totalTiles
                     || _prevEncW != encW
                     || _prevEncH != encH
                     || _prevMonitorIndex != mon.Index;

        List<DirtyRect> dirtyRects;
        bool sendFull;
        if (reset)
        {
            sendFull = true;
            dirtyRects = new List<DirtyRect>();
        }
        else
        {
            dirtyRects = RemoteControlProtocol.ComputeDirtyRectangles(
                _prevTileHashes!, _currTileHashes, cols, rows, TileSize, encW, encH, out sendFull);
            if (!sendFull && dirtyRects.Count == 0)
                return (null, null); // Screen completely unchanged — zero encode, zero traffic!
        }

        // Swap hash buffers in-place (zero allocation).
        if (_prevTileHashes is null || _prevTileHashes.Length != totalTiles)
            _prevTileHashes = new ulong[totalTiles];
        Array.Copy(_currTileHashes, _prevTileHashes, totalTiles);
        _prevEncW = encW;
        _prevEncH = encH;
        _prevMonitorIndex = mon.Index;

        var src = BitmapSource.Create(encW, encH, 96, 96, PixelFormats.Bgr32, null, _pixelBuf!, stride);
        src.Freeze();

        int q = Math.Clamp(profile.JpegQuality, 30, 95);
        if (sendFull)
        {
            _jpegMs.SetLength(0);
            var encoder = new JpegBitmapEncoder { QualityLevel = q };
            encoder.Frames.Add(BitmapFrame.Create(src));
            encoder.Save(_jpegMs);

            var full = new CapturedScreenFrame(
                mon.Index, monCount, srcW, srcH, encW, encH, _jpegMs.ToArray(),
                RemoteControlProtocol.ComputeFastContentHash(_pixelBuf!));
            return (full, null);
        }

        var patches = new List<RemoteControlDeltaPatch>(dirtyRects.Count);
        foreach (var r in dirtyRects)
        {
            var cropped = new CroppedBitmap(src, new Int32Rect(r.X, r.Y, r.Width, r.Height));
            cropped.Freeze();
            _jpegMs.SetLength(0);
            var encoder = new JpegBitmapEncoder { QualityLevel = q };
            encoder.Frames.Add(BitmapFrame.Create(cropped));
            encoder.Save(_jpegMs);
            patches.Add(new RemoteControlDeltaPatch(r.X, r.Y, r.Width, r.Height, _jpegMs.ToArray()));
        }

        var delta = new CapturedDeltaFrame(mon.Index, monCount, srcW, srcH, encW, encH, patches);
        return (null, delta);
    }

    public CapturedScreenFrame? Capture(int monitorIndex, RemoteControlQuality quality)
    {
        if (_disposed) return null;
        var profile = RemoteControlQualityProfile.For(quality);
        var (full, _) = CaptureAdaptive(monitorIndex, quality, profile.JpegQuality, forceKeyframe: true);
        return full;
    }

    private (RemoteMonitorInfo Mon, int MonCount, int SrcW, int SrcH, int EncW, int EncH, int Stride)? CaptureIntoBuffer(
        int monitorIndex, RemoteControlQualityProfile profile)
    {
        var monitors = EnumerateMonitors();
        var mon = monitorIndex >= 0 && monitorIndex < monitors.Count
            ? monitors[monitorIndex]
            : monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];

        if (mon.Width <= 0 || mon.Height <= 0) return null;

        int srcW = mon.Width;
        int srcH = mon.Height;

        double scale = profile.Scale;
        if (srcW * scale > profile.MaxWidth)
            scale = (double)profile.MaxWidth / srcW;
        scale = Math.Clamp(scale, 0.25, 1.0);

        int encW = Math.Max(320, (int)Math.Round(srcW * scale));
        int encH = Math.Max(180, (int)Math.Round(srcH * scale));
        int stride = encW * 4;
        int byteCount = stride * encH;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;

        try
        {
            EnsureGdiBuffers(screenDc, encW, encH);
            if (_memDc == IntPtr.Zero || _hBitmap == IntPtr.Zero) return null;

            if (encW == srcW && encH == srcH)
            {
                if (!BitBlt(_memDc, 0, 0, srcW, srcH, screenDc, mon.Left, mon.Top, SRCCOPY | CAPTUREBLT))
                    return null;
            }
            else
            {
                SetStretchBltMode(_memDc, HALFTONE);
                SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
                if (!StretchBlt(_memDc, 0, 0, encW, encH, screenDc, mon.Left, mon.Top, srcW, srcH, SRCCOPY | CAPTUREBLT))
                    return null;
            }

            // Draw live mouse cursor scaled onto the captured frame.
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero)
            {
                int cx = (int)Math.Round((ci.ptScreenPos.X - mon.Left) * ((double)encW / srcW));
                int cy = (int)Math.Round((ci.ptScreenPos.Y - mon.Top) * ((double)encH / srcH));
                int iconSize = Math.Max(12, (int)Math.Round(32 * ((double)encW / srcW)));
                if (cx >= -iconSize && cy >= -iconSize && cx <= encW + iconSize && cy <= encH + iconSize)
                    DrawIconEx(_memDc, cx, cy, ci.hCursor, iconSize, iconSize, 0, IntPtr.Zero, DI_NORMAL);
            }

            if (_pixelBuf is null || _pixelBuf.Length != byteCount)
                _pixelBuf = new byte[byteCount];

            var bi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = encW,
                    biHeight = -encH, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB,
                }
            };

            int lines = GetDIBits(_memDc, _hBitmap, 0, (uint)encH, _pixelBuf, ref bi, DIB_RGB_COLORS);
            if (lines <= 0) return null;

            return (mon, monitors.Count, srcW, srcH, encW, encH, stride);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void EnsureGdiBuffers(IntPtr screenDc, int encW, int encH)
    {
        if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero && _gdiW == encW && _gdiH == encH)
            return;

        ReleaseGdiBuffers();
        _memDc = CreateCompatibleDC(screenDc);
        _hBitmap = CreateCompatibleBitmap(screenDc, encW, encH);
        if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero)
        {
            _oldObj = SelectObject(_memDc, _hBitmap);
            _gdiW = encW;
            _gdiH = encH;
        }
        else
        {
            ReleaseGdiBuffers();
        }
    }

    private void ReleaseGdiBuffers()
    {
        if (_oldObj != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _oldObj);
        if (_hBitmap != IntPtr.Zero) DeleteObject(_hBitmap);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        _oldObj = IntPtr.Zero;
        _hBitmap = IntPtr.Zero;
        _memDc = IntPtr.Zero;
        _gdiW = 0;
        _gdiH = 0;
    }

    private static void ComputeTileHashes(byte[] pixels, int width, int height, int stride, int cols, int rows, ulong[] outHashes)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        for (int row = 0; row < rows; row++)
        {
            int y0 = row * TileSize;
            int y1 = Math.Min(height, y0 + TileSize);
            for (int col = 0; col < cols; col++)
            {
                int x0 = col * TileSize;
                int x1 = Math.Min(width, x0 + TileSize);
                ulong h = offset;

                // Hash every pixel (8 bytes = 2 Bgr32 pixels per step) so 1px carets and thin typed glyphs are never missed.
                for (int y = y0; y < y1; y++)
                {
                    int rowOffset = y * stride;
                    var rowSpan = pixels.AsSpan(rowOffset + x0 * 4, (x1 - x0) * 4);
                    var ulongSpan = MemoryMarshal.Cast<byte, ulong>(rowSpan);
                    for (int i = 0; i < ulongSpan.Length; i++)
                    {
                        h ^= ulongSpan[i];
                        h *= prime;
                    }
                    if ((rowSpan.Length & 4) != 0)
                    {
                        h ^= BitConverter.ToUInt32(rowSpan.Slice(rowSpan.Length - 4, 4));
                        h *= prime;
                    }
                }
                outHashes[row * cols + col] = h;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseGdiBuffers();
        _pixelBuf = null;
        _prevTileHashes = null;
        _currTileHashes = null;
        _jpegMs.Dispose();
    }

    internal static (int X, int Y, int Width, int Height) GetVirtualScreenBounds() => (
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
        Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)));

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int iStretchMode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint start, uint lines,
        byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon,
        int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }
}

/// <summary>
/// Pure Win32 SendInput injector with accurate multi-monitor virtual desktop mapping
/// and safe STA clipboard access.
/// </summary>
public sealed class WindowsInputInjector : IInputInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    public void MoveMouse(int monitorIndex, double normalizedX, double normalizedY)
    {
        var (ax, ay) = MapToAbsolute(monitorIndex, normalizedX, normalizedY);
        SendMouseInput(ax, ay, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
    }

    public void MouseButton(int monitorIndex, byte button, bool isDown, double normalizedX, double normalizedY)
    {
        var (ax, ay) = MapToAbsolute(monitorIndex, normalizedX, normalizedY);
        uint flag = (button, isDown) switch
        {
            (0, true) => MOUSEEVENTF_LEFTDOWN,
            (0, false) => MOUSEEVENTF_LEFTUP,
            (1, true) => MOUSEEVENTF_RIGHTDOWN,
            (1, false) => MOUSEEVENTF_RIGHTUP,
            (2, true) => MOUSEEVENTF_MIDDLEDOWN,
            (2, false) => MOUSEEVENTF_MIDDLEUP,
            _ => 0,
        };
        if (flag == 0) return;
        SendMouseInput(ax, ay, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | flag, 0);
    }

    public void MouseWheel(int delta)
    {
        if (delta == 0) return;
        SendMouseInput(0, 0, MOUSEEVENTF_WHEEL, unchecked((uint)delta));
    }

    public void KeyEvent(ushort virtualKey, bool isDown, bool isExtended)
    {
        if (virtualKey == 0) return;
        uint flags = 0;
        if (isExtended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (!isDown) flags |= KEYEVENTF_KEYUP;

        var scan = (ushort)MapVirtualKey(virtualKey, 0);
        var inputs = new INPUT[1];
        inputs[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                }
            }
        };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    public string? ReadClipboardText()
    {
        string? result = null;
        Application.Current?.Dispatcher.Invoke(() =>
        {
            try
            {
                if (Clipboard.ContainsText())
                    result = Clipboard.GetText();
            }
            catch { }
        });
        return result;
    }

    public void WriteClipboardText(string text)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            try { Clipboard.SetText(text ?? string.Empty); }
            catch { }
        });
    }

    private static (int AbsX, int AbsY) MapToAbsolute(int monitorIndex, double nx, double ny)
    {
        var monitors = WindowsScreenCapturer.EnumerateMonitors();
        var mon = monitorIndex >= 0 && monitorIndex < monitors.Count
            ? monitors[monitorIndex]
            : monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];

        var (vx, vy, vw, vh) = WindowsScreenCapturer.GetVirtualScreenBounds();
        double px = mon.Left + Math.Clamp(nx, 0, 1) * Math.Max(1, mon.Width - 1);
        double py = mon.Top + Math.Clamp(ny, 0, 1) * Math.Max(1, mon.Height - 1);

        int ax = (int)Math.Round((px - vx) * 65535.0 / Math.Max(1, vw - 1));
        int ay = (int)Math.Round((py - vy) * 65535.0 / Math.Max(1, vh - 1));
        return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
    }

    private static void SendMouseInput(int dx, int dy, uint flags, uint mouseData)
    {
        var inputs = new INPUT[1];
        inputs[0] = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = mouseData,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                }
            }
        };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
