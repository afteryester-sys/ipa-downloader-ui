using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Views;

public partial class RemoteControlViewerWindow : Window
{
    private readonly RemoteControlViewerSession _session;
    private readonly Action<RemoteControlQuality>? _onQualityChanged;
    private readonly Action<int>? _onMonitorChanged;
    private int _currentMonitorIndex;
    private int _monitorCount = 1;
    private bool _initializing = true;
    private long _lastMoveTick;
    private readonly object _fbLock = new();
    private byte[]? _framebuffer;
    private int _fbWidth;
    private int _fbHeight;
    private int _fbStride;
    private bool _fbDirtyFull;
    private readonly List<DirtyRect> _dirtyQueue = new();
    private WriteableBitmap? _displayBitmap;
    private int _pendingMonitorIndex;
    private int _pendingMonitorCount = 1;
    private int _frameRenderQueued;

    public RemoteControlViewerWindow(
        RemoteControlViewerSession session,
        RemoteControlQuality initialQuality,
        int initialMonitorIndex,
        Action<RemoteControlQuality>? onQualityChanged = null,
        Action<int>? onMonitorChanged = null)
    {
        InitializeComponent();
        _session = session;
        _currentMonitorIndex = Math.Max(0, initialMonitorIndex);
        _onQualityChanged = onQualityChanged;
        _onMonitorChanged = onMonitorChanged;

        Title = Loc.Format("L.RC.Viewer.WindowTitle", session.PeerName);
        PeerTitleText.Text = session.PeerName;
        TransportBadgeText.Text = session.TransportMode == PeerTransportMode.DirectTcp
            ? Loc.Get("L.DataTransfer.Peer.ModeDirect")
            : Loc.Get("L.DataTransfer.Peer.ModeEncrypted");

        if (session.AccessMode == RemoteControlAccessMode.ViewOnly)
        {
            ViewOnlyBadge.Visibility = Visibility.Visible;
            PushClipboardBtn.Visibility = Visibility.Collapsed;
        }

        QualityCombo.SelectedIndex = Math.Clamp((int)initialQuality, 0, 3);
        _initializing = false;

        _session.FrameReceived += OnFrameReceived;
        _session.DeltaFrameReceived += OnDeltaFrameReceived;
        _session.StatsUpdated += OnStatsUpdated;
        _session.ClipboardReceived += OnClipboardReceived;
        _session.SessionEnded += OnSessionEnded;

        PreviewKeyDown += OnViewerPreviewKeyDown;
        PreviewKeyUp += OnViewerPreviewKeyUp;
        Closed += OnViewerClosed;

        if (_currentMonitorIndex > 0)
            _ = _session.SwitchMonitorAsync(_currentMonitorIndex);
    }

    private void OnFrameReceived(CapturedScreenFrame frame)
    {
        try
        {
            var bmp = DecodeJpegBgr32(frame.JpegBytes);
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int stride = w * 4;
            int size = stride * h;

            lock (_fbLock)
            {
                if (_framebuffer is null || _fbWidth != w || _fbHeight != h)
                {
                    _framebuffer = new byte[size];
                    _fbWidth = w;
                    _fbHeight = h;
                    _fbStride = stride;
                }
                bmp.CopyPixels(_framebuffer, stride, 0);
                _fbDirtyFull = true;
                _dirtyQueue.Clear();
                _pendingMonitorIndex = frame.MonitorIndex;
                _pendingMonitorCount = frame.MonitorCount;
            }

            QueueRender();
        }
        catch { }
    }

    private void OnDeltaFrameReceived(CapturedDeltaFrame frame)
    {
        if (frame.Patches.Count == 0) return;
        try
        {
            lock (_fbLock)
            {
                if (_framebuffer is null || _fbWidth != frame.EncodedWidth || _fbHeight != frame.EncodedHeight)
                    return; // Wait for next full keyframe if dimensions don't match.
            }

            var decodedPatches = new List<(DirtyRect Rect, byte[] Pixels, int Stride)>(frame.Patches.Count);
            foreach (var p in frame.Patches)
            {
                var bmp = DecodeJpegBgr32(p.JpegBytes);
                int pw = bmp.PixelWidth;
                int ph = bmp.PixelHeight;
                int pStride = pw * 4;
                var pixels = new byte[pStride * ph];
                bmp.CopyPixels(pixels, pStride, 0);
                decodedPatches.Add((new DirtyRect(p.X, p.Y, pw, ph), pixels, pStride));
            }

            lock (_fbLock)
            {
                if (_framebuffer is null || _fbWidth != frame.EncodedWidth || _fbHeight != frame.EncodedHeight)
                    return;

                foreach (var (rect, pixels, pStride) in decodedPatches)
                {
                    int copyW = Math.Min(rect.Width, _fbWidth - rect.X);
                    int copyH = Math.Min(rect.Height, _fbHeight - rect.Y);
                    if (copyW <= 0 || copyH <= 0 || rect.X < 0 || rect.Y < 0) continue;

                    int rowBytes = copyW * 4;
                    for (int y = 0; y < copyH; y++)
                    {
                        int dstOffset = (rect.Y + y) * _fbStride + rect.X * 4;
                        int srcOffset = y * pStride;
                        Buffer.BlockCopy(pixels, srcOffset, _framebuffer, dstOffset, rowBytes);
                    }
                    if (!_fbDirtyFull)
                        _dirtyQueue.Add(new DirtyRect(rect.X, rect.Y, copyW, copyH));
                }

                _pendingMonitorIndex = frame.MonitorIndex;
                _pendingMonitorCount = frame.MonitorCount;
            }

            QueueRender();
        }
        catch { }
    }

    private static FormatConvertedBitmap DecodeJpegBgr32(byte[] jpegBytes)
    {
        using var ms = new MemoryStream(jpegBytes, writable: false);
        var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var converted = new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgr32, null, 0);
        converted.Freeze();
        return converted;
    }

    private volatile bool _windowClosed;

    private void QueueRender()
    {
        if (_windowClosed) return;
        if (Interlocked.CompareExchange(ref _frameRenderQueued, 1, 0) != 0)
            return;

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
        {
            Interlocked.Exchange(ref _frameRenderQueued, 0);
            if (_windowClosed) return;

            int monIdx;
            int monCount;
            lock (_fbLock)
            {
                if (_framebuffer is null || _fbWidth <= 0 || _fbHeight <= 0)
                    return;

                if (_displayBitmap is null || _displayBitmap.PixelWidth != _fbWidth || _displayBitmap.PixelHeight != _fbHeight)
                {
                    _displayBitmap = new WriteableBitmap(
                        _fbWidth, _fbHeight, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null);
                    ScreenImage.Source = _displayBitmap;
                    _fbDirtyFull = true;
                }

                if (_fbDirtyFull)
                {
                    _displayBitmap.WritePixels(new Int32Rect(0, 0, _fbWidth, _fbHeight), _framebuffer, _fbStride, 0);
                    _fbDirtyFull = false;
                    _dirtyQueue.Clear();
                }
                else if (_dirtyQueue.Count > 0)
                {
                    _displayBitmap.Lock();
                    try
                    {
                        foreach (var r in _dirtyQueue)
                        {
                            var rect = new Int32Rect(r.X, r.Y, r.Width, r.Height);
                            int offset = r.Y * _fbStride + r.X * 4;
                            _displayBitmap.WritePixels(rect, _framebuffer, _fbStride, offset);
                        }
                    }
                    finally
                    {
                        _displayBitmap.Unlock();
                    }
                    _dirtyQueue.Clear();
                }

                monIdx = _pendingMonitorIndex;
                monCount = _pendingMonitorCount;
            }

            WaitingText.Visibility = Visibility.Collapsed;
            _currentMonitorIndex = monIdx;
            if (monCount != _monitorCount)
            {
                _monitorCount = monCount;
                UpdateMonitorCombo();
            }
        });
    }

    private void UpdateMonitorCombo()
    {
        if (_monitorCount <= 1)
        {
            MonitorCombo.Visibility = Visibility.Collapsed;
            return;
        }
        _initializing = true;
        MonitorCombo.Items.Clear();
        for (int i = 0; i < _monitorCount; i++)
            MonitorCombo.Items.Add(Loc.Format("L.RC.MonitorLabel", i + 1));
        MonitorCombo.SelectedIndex = Math.Clamp(_currentMonitorIndex, 0, _monitorCount - 1);
        MonitorCombo.Visibility = Visibility.Visible;
        _initializing = false;
    }

    private void OnStatsUpdated(double fps, double kbps)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatsText.Text = $"{fps:F1} FPS · {kbps:F0} КБ/с";
        });
    }

    private void OnClipboardReceived(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (!string.IsNullOrEmpty(text))
                    Clipboard.SetText(text);
                StatsText.Text = Loc.Get("L.RC.Clipboard.Copied");
            }
            catch { }
        });
    }

    private void OnSessionEnded(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded)
            {
                WaitingText.Text = reason;
                WaitingText.Visibility = Visibility.Visible;
                Close();
            }
        });
    }

    private (double Nx, double Ny)? TryGetNormalizedPoint(MouseEventArgs e)
    {
        var w = ScreenImage.ActualWidth;
        var h = ScreenImage.ActualHeight;
        if (w <= 1 || h <= 1) return null;
        var pos = e.GetPosition(ScreenImage);
        return (Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));
    }

    private void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        if (_session.AccessMode != RemoteControlAccessMode.FullControl) return;
        var now = Environment.TickCount64;
        if (now - _lastMoveTick < 16) return; // ~60 Hz cap with relay coalescing for crisp control
        _lastMoveTick = now;

        var pt = TryGetNormalizedPoint(e);
        if (pt is null) return;
        _ = _session.SendMouseMoveAsync(_currentMonitorIndex, pt.Value.Nx, pt.Value.Ny);
    }

    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        ScreenImage.Focus();
        if (_session.AccessMode != RemoteControlAccessMode.FullControl) return;
        var pt = TryGetNormalizedPoint(e);
        if (pt is null) return;
        byte btn = e.ChangedButton switch
        {
            System.Windows.Input.MouseButton.Right => 1,
            System.Windows.Input.MouseButton.Middle => 2,
            _ => 0,
        };
        _ = _session.SendMouseButtonAsync(_currentMonitorIndex, btn, true, pt.Value.Nx, pt.Value.Ny);
    }

    private void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_session.AccessMode != RemoteControlAccessMode.FullControl) return;
        var pt = TryGetNormalizedPoint(e);
        if (pt is null) return;
        byte btn = e.ChangedButton switch
        {
            System.Windows.Input.MouseButton.Right => 1,
            System.Windows.Input.MouseButton.Middle => 2,
            _ => 0,
        };
        _ = _session.SendMouseButtonAsync(_currentMonitorIndex, btn, false, pt.Value.Nx, pt.Value.Ny);
    }

    private void OnScreenMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_session.AccessMode != RemoteControlAccessMode.FullControl) return;
        _ = _session.SendMouseWheelAsync(e.Delta);
    }

    private void OnViewerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Emergency local close: Ctrl+Alt+Shift+Esc
        if (e.Key == Key.Escape &&
            Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift))
        {
            Close();
            e.Handled = true;
            return;
        }

        if (_session.AccessMode != RemoteControlAccessMode.FullControl) return;
        if (MonitorCombo.IsKeyboardFocusWithin || QualityCombo.IsKeyboardFocusWithin) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        bool ext = IsExtendedKey(key);
        _ = _session.SendKeyAsync(vk, true, ext);
        e.Handled = true;
    }

    private void OnViewerPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_session.AccessMode != RemoteControlAccessMode.FullControl) return;
        if (MonitorCombo.IsKeyboardFocusWithin || QualityCombo.IsKeyboardFocusWithin) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        bool ext = IsExtendedKey(key);
        _ = _session.SendKeyAsync(vk, false, ext);
        e.Handled = true;
    }

    private static bool IsExtendedKey(Key key) => key is
        Key.Insert or Key.Delete or Key.Home or Key.End or Key.PageUp or Key.PageDown or
        Key.Left or Key.Right or Key.Up or Key.Down or Key.RightCtrl or Key.RightAlt or
        Key.LWin or Key.RWin or Key.Divide;

    private void OnMonitorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || MonitorCombo.SelectedIndex < 0) return;
        _currentMonitorIndex = MonitorCombo.SelectedIndex;
        _onMonitorChanged?.Invoke(_currentMonitorIndex);
        _ = _session.SwitchMonitorAsync(_currentMonitorIndex);
    }

    private void OnQualitySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || QualityCombo.SelectedIndex < 0) return;
        var quality = (RemoteControlQuality)Math.Clamp(QualityCombo.SelectedIndex, 0, 3);
        _onQualityChanged?.Invoke(quality);
        _ = _session.SetQualityAsync(quality);
    }

    private void OnPullClipboardClick(object sender, RoutedEventArgs e) =>
        _ = _session.RequestClipboardAsync();

    private void OnPushClipboardClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                _ = _session.PushClipboardAsync(Clipboard.GetText());
                StatsText.Text = Loc.Get("L.RC.Clipboard.Sent");
            }
        }
        catch { }
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => Close();

    private async void OnViewerClosed(object? sender, EventArgs e)
    {
        _windowClosed = true;
        _session.FrameReceived -= OnFrameReceived;
        _session.DeltaFrameReceived -= OnDeltaFrameReceived;
        _session.StatsUpdated -= OnStatsUpdated;
        _session.ClipboardReceived -= OnClipboardReceived;
        _session.SessionEnded -= OnSessionEnded;
        await _session.StopAsync(notifyPeer: true);
    }
}
