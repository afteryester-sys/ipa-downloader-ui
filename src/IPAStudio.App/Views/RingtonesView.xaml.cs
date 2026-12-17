using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class RingtonesView : UserControl
{
    private enum DragMode { None, LeftHandle, RightHandle, MoveWindow }

    private RingtonesViewModel? _vm;
    private DragMode _dragMode = DragMode.None;
    private double _dragStartX;
    private double _dragOrigStart;
    private double _dragOrigEnd;

    public RingtonesView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
            _vm.WaveformVisualChanged -= RedrawWaveform;

        _vm = e.NewValue as RingtonesViewModel;
        if (_vm is not null)
        {
            _vm.WaveformVisualChanged += RedrawWaveform;
            Dispatcher.BeginInvoke(RedrawWaveform);
        }
    }

    private void DropBorder_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && FindAncestor<Button>(fe) is not null)
            return;
        _vm?.PickFileCommand.Execute(null);
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        if (hasFiles && DropDashedBorder is not null)
        {
            DropDashedBorder.Stroke = TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue;
            DropDashedBorder.Fill = TryFindResource("Brush.AccentSoft") as Brush ?? Brushes.Transparent;
        }
        e.Handled = true;
    }

    private void OnFileDragLeave(object sender, DragEventArgs e)
    {
        ResetDropHighlight();
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        ResetDropHighlight();
        if (_vm is null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            _ = _vm.LoadMediaFileAsync(files[0]);
        }
    }

    private void ResetDropHighlight()
    {
        if (DropDashedBorder is null) return;
        DropDashedBorder.Stroke = TryFindResource("Brush.Border") as Brush ?? Brushes.Gray;
        DropDashedBorder.Fill = Brushes.Transparent;
    }

    private void WaveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawWaveform();

    private void RedrawWaveform()
    {
        WaveCanvas.Children.Clear();
        if (_vm?.LoadedTrack is not { } track) return;

        var w = WaveCanvas.ActualWidth;
        var h = WaveCanvas.ActualHeight;
        if (w < 20 || h < 20) return;

        var dur = Math.Max(0.1, track.DurationSeconds);
        var startFrac = Math.Clamp(_vm.TrimStartSeconds / dur, 0, 1);
        var endFrac = Math.Clamp(_vm.TrimEndSeconds / dur, 0, 1);
        var curFrac = Math.Clamp(_vm.CursorSeconds / dur, 0, 1);

        var accentBrush = TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue;
        var textBrush = TryFindResource("Brush.Text") as Brush ?? Brushes.Black;
        var mutedBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x7A, 0x82, 0x90));
        var maskBrush = new SolidColorBrush(Color.FromArgb(0x16, 0x0F, 0x17, 0x2A));
        var selFillBrush = new SolidColorBrush(Color.FromArgb(0x12, 0x00, 0x71, 0xE3));
        var axisBrush = new SolidColorBrush(Color.FromArgb(0x22, 0x7A, 0x82, 0x90));

        // 0. Subtle center baseline
        var axis = new Rectangle { Width = w, Height = 1, Fill = axisBrush, IsHitTestVisible = false };
        Canvas.SetTop(axis, Math.Round(h / 2.0));
        WaveCanvas.Children.Add(axis);

        // 1. Waveform bars with visual Fade In / Fade Out / Normalize envelope
        var peaks = track.Peaks;
        var count = peaks.Length;
        const double gap = 2.0;
        var barW = Math.Max(2.0, (w - gap * (count - 1)) / count);

        for (var i = 0; i < count; i++)
        {
            var frac = (i + 0.5) / count;
            var inSel = frac >= startFrac && frac <= endFrac;
            var amp = peaks[i];

            if (inSel)
            {
                if (_vm.NormalizeVolume) amp = Math.Min(0.98f, amp * 1.25f);
                var tSec = frac * dur;
                if (_vm.FadeIn && tSec - _vm.TrimStartSeconds < 1.5)
                    amp *= (float)Math.Max(0.18, (tSec - _vm.TrimStartSeconds) / 1.5);
                if (_vm.FadeOut && _vm.TrimEndSeconds - tSec < 2.0)
                    amp *= (float)Math.Max(0.18, (_vm.TrimEndSeconds - tSec) / 2.0);
            }

            var barH = Math.Max(6.0, amp * (h - 22.0));
            var rect = new Rectangle
            {
                Width = barW,
                Height = barH,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = inSel ? accentBrush : mutedBrush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(rect, i * (barW + gap));
            Canvas.SetTop(rect, (h - barH) / 2.0);
            WaveCanvas.Children.Add(rect);
        }

        // 2. Dimmed masks outside selection
        var leftX = startFrac * w;
        var rightX = endFrac * w;

        if (leftX > 0)
        {
            var leftMask = new Rectangle { Width = leftX, Height = h, Fill = maskBrush, IsHitTestVisible = false };
            WaveCanvas.Children.Add(leftMask);
        }
        if (rightX < w)
        {
            var rightMask = new Rectangle { Width = w - rightX, Height = h, Fill = maskBrush, IsHitTestVisible = false };
            Canvas.SetLeft(rightMask, rightX);
            WaveCanvas.Children.Add(rightMask);
        }

        // 3. Selection frame
        var selBox = new Border
        {
            Width = Math.Max(4, rightX - leftX),
            Height = h,
            Background = selFillBrush,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(0, 2, 0, 2),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(selBox, leftX);
        WaveCanvas.Children.Add(selBox);

        // 4. Left & right drag handles
        AddHandle(leftX - 6, h, accentBrush, isLeft: true);
        AddHandle(rightX - 6, h, accentBrush, isLeft: false);

        // 5. Playhead marker
        var playX = curFrac * w;
        var playLine = new Rectangle
        {
            Width = 2,
            Height = h,
            Fill = textBrush,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(playLine, Math.Clamp(playX - 1, 0, w - 2));
        WaveCanvas.Children.Add(playLine);

        var playDot = new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = textBrush,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(playDot, Math.Clamp(playX - 4.5, 0, w - 9));
        Canvas.SetTop(playDot, 0);
        WaveCanvas.Children.Add(playDot);
    }

    private void AddHandle(double x, double h, Brush accentBrush, bool isLeft)
    {
        var handle = new Border
        {
            Width = 12,
            Height = h,
            Background = accentBrush,
            CornerRadius = isLeft ? new CornerRadius(5, 0, 0, 5) : new CornerRadius(0, 5, 5, 0),
            IsHitTestVisible = false,
            Child = new Rectangle
            {
                Width = 2,
                Height = 24,
                RadiusX = 1,
                RadiusY = 1,
                Fill = Brushes.White,
                Opacity = 0.9,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Canvas.SetLeft(handle, Math.Clamp(x, 0, Math.Max(0, WaveCanvas.ActualWidth - 12)));
        WaveCanvas.Children.Add(handle);
    }

    private void WaveCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.LoadedTrack is not { } track || WaveCanvas.ActualWidth <= 0) return;

        var pos = e.GetPosition(WaveCanvas);
        var w = WaveCanvas.ActualWidth;
        var dur = Math.Max(0.1, track.DurationSeconds);
        var leftX = (_vm.TrimStartSeconds / dur) * w;
        var rightX = (_vm.TrimEndSeconds / dur) * w;

        _dragStartX = pos.X;
        _dragOrigStart = _vm.TrimStartSeconds;
        _dragOrigEnd = _vm.TrimEndSeconds;

        if (Math.Abs(pos.X - leftX) <= 14)
        {
            _dragMode = DragMode.LeftHandle;
        }
        else if (Math.Abs(pos.X - rightX) <= 14)
        {
            _dragMode = DragMode.RightHandle;
        }
        else if (pos.X > leftX && pos.X < rightX)
        {
            _dragMode = DragMode.MoveWindow;
        }
        else
        {
            var clickedSec = Math.Clamp(pos.X / w, 0, 1) * dur;
            _vm.UpdateTrimRange(_vm.TrimStartSeconds, _vm.TrimEndSeconds, clickedSec);
            return;
        }

        WaveCanvas.CaptureMouse();
    }

    private void WaveCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_vm?.LoadedTrack is not { } track || WaveCanvas.ActualWidth <= 0) return;
        var pos = e.GetPosition(WaveCanvas);
        var w = WaveCanvas.ActualWidth;
        var dur = Math.Max(0.1, track.DurationSeconds);

        if (_dragMode == DragMode.None)
        {
            var leftX = (_vm.TrimStartSeconds / dur) * w;
            var rightX = (_vm.TrimEndSeconds / dur) * w;
            if (Math.Abs(pos.X - leftX) <= 14 || Math.Abs(pos.X - rightX) <= 14)
                WaveCanvas.Cursor = Cursors.SizeWE;
            else if (pos.X > leftX && pos.X < rightX)
                WaveCanvas.Cursor = Cursors.Hand;
            else
                WaveCanvas.Cursor = Cursors.Arrow;
            return;
        }

        var deltaSec = ((pos.X - _dragStartX) / w) * dur;
        var maxSec = _vm.MaxAllowedSeconds;
        const double minDur = 1.0;

        if (_dragMode == DragMode.LeftHandle)
        {
            var nextStart = Math.Clamp(_dragOrigStart + deltaSec, 0, _dragOrigEnd - minDur);
            if (_dragOrigEnd - nextStart > maxSec) nextStart = _dragOrigEnd - maxSec;
            _vm.UpdateTrimRange(nextStart, _dragOrigEnd, nextStart);
        }
        else if (_dragMode == DragMode.RightHandle)
        {
            var nextEnd = Math.Clamp(_dragOrigEnd + deltaSec, _dragOrigStart + minDur, dur);
            if (nextEnd - _dragOrigStart > maxSec) nextEnd = _dragOrigStart + maxSec;
            _vm.UpdateTrimRange(_dragOrigStart, nextEnd);
        }
        else if (_dragMode == DragMode.MoveWindow)
        {
            var len = _dragOrigEnd - _dragOrigStart;
            var nextStart = Math.Clamp(_dragOrigStart + deltaSec, 0, Math.Max(0, dur - len));
            _vm.UpdateTrimRange(nextStart, nextStart + len, nextStart);
        }
    }

    private void WaveCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            WaveCanvas.ReleaseMouseCapture();
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
