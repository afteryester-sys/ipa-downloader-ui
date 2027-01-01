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
    private BitmapImage? _pendingFrame;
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

        QualityCombo.SelectedIndex = Math.Clamp((int)initialQuality, 0, 2);
        _initializing = false;

        _session.FrameReceived += OnFrameReceived;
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
        BitmapImage? bmp = null;
        try
        {
            using var ms = new MemoryStream(frame.JpegBytes, writable: false);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            bmp = img;
        }
        catch { return; }

        Interlocked.Exchange(ref _pendingFrame, bmp);
        _pendingMonitorIndex = frame.MonitorIndex;
        _pendingMonitorCount = frame.MonitorCount;

        if (Interlocked.CompareExchange(ref _frameRenderQueued, 1, 0) != 0)
            return;

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
        {
            Interlocked.Exchange(ref _frameRenderQueued, 0);
            var latest = Interlocked.Exchange(ref _pendingFrame, null);
            if (latest is null) return;

            WaitingText.Visibility = Visibility.Collapsed;
            ScreenImage.Source = latest;
            _currentMonitorIndex = _pendingMonitorIndex;

            if (_pendingMonitorCount != _monitorCount)
            {
                _monitorCount = _pendingMonitorCount;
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
        if (now - _lastMoveTick < 33) return; // ~30 Hz cap for smooth, low-traffic control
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
        var quality = (RemoteControlQuality)Math.Clamp(QualityCombo.SelectedIndex, 0, 2);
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
        _session.FrameReceived -= OnFrameReceived;
        _session.StatsUpdated -= OnStatsUpdated;
        _session.ClipboardReceived -= OnClipboardReceived;
        _session.SessionEnded -= OnSessionEnded;
        await _session.StopAsync(notifyPeer: true);
    }
}
