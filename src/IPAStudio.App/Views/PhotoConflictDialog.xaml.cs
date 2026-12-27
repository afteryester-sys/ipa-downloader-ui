using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using IPAStudio.App.Services;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Views;

/// <summary>
/// Displays side-by-side thumbnails and metadata when exporting a photo or video from the
/// connected iOS device would collide with an existing local file of the same name.
/// </summary>
public partial class PhotoConflictDialog : Window
{
    private const int PreviewDecodeWidth = 360;

    /// <summary>Defaults to KeepBoth so dismissing the dialog never destroys existing files.</summary>
    public PhotoConflictAction Action { get; private set; } = PhotoConflictAction.KeepBoth;

    /// <summary>True when the chosen action should apply to all remaining conflicts in this batch.</summary>
    public bool ApplyToAll => ApplyToAllBox.IsChecked == true;

    public PhotoConflictDialog(
        PhotoConflictRequest request,
        byte[]? incomingThumbnailBytes,
        string? ffmpegPath = null,
        byte[]? existingVideoThumbnailBytes = null)
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                e.Handled = true;
                DialogResult = false;
            }
        };

        var existingName = Path.GetFileName(request.ExistingLocalPath);
        SubtitleLine.Text = Loc.Format("L.PhotoConflict.Subtitle", request.TargetFileName);

        // ── Existing file on PC ──
        ExistingFileNameLine.Text = existingName;
        var existingFi = new FileInfo(request.ExistingLocalPath);
        var existingSize = existingFi.Exists ? existingFi.Length : 0;
        var existingDate = existingFi.Exists
            ? existingFi.LastWriteTime.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture)
            : "—";

        int existingW = 0, existingH = 0;
        var existingBmp = existingVideoThumbnailBytes is not null
            ? TryDecodeBytes(existingVideoThumbnailBytes, out existingW, out existingH)
            : TryLoadLocalPreview(request.ExistingLocalPath, request.Item.IsVideo, ffmpegPath, out existingW, out existingH);
        if (existingBmp is not null)
        {
            ExistingImage.Source = existingBmp;
            ExistingPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            ExistingImage.Source = null;
            ExistingPlaceholderGlyph.Text = request.Item.IsVideo ? "\uE714" : "\uEB9F";
            ExistingPlaceholder.Visibility = Visibility.Visible;
        }

        ExistingMetaLine.Text = FormatDimensionsAndSize(existingW, existingH, existingSize);
        ExistingDateLine.Text = existingDate;

        // ── Incoming file on device ──
        IncomingFileNameLine.Text = request.Item.FileName;
        var incomingDate = request.Item.ModifiedUtc?.LocalDateTime.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture) ?? "—";

        var incomingBmp = TryDecodeBytes(incomingThumbnailBytes, out var incomingW, out var incomingH);
        if (incomingBmp is not null)
        {
            IncomingImage.Source = incomingBmp;
            IncomingPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            IncomingImage.Source = null;
            IncomingPlaceholderGlyph.Text = request.Item.IsVideo ? "\uE714" : "\uEB9F";
            IncomingPlaceholder.Visibility = Visibility.Visible;
        }

        IncomingMetaLine.Text = FormatDimensionsAndSize(incomingW, incomingH, request.Item.SizeBytes);
        IncomingDateLine.Text = incomingDate;
    }

    private void OnKeepBoth(object sender, RoutedEventArgs e) => CloseWith(PhotoConflictAction.KeepBoth);
    private void OnReplace(object sender, RoutedEventArgs e) => CloseWith(PhotoConflictAction.Replace);
    private void OnSkip(object sender, RoutedEventArgs e) => CloseWith(PhotoConflictAction.Skip);

    private void CloseWith(PhotoConflictAction action)
    {
        Action = action;
        DialogResult = true;
    }

    private static BitmapImage? TryLoadLocalPreview(
        string localPath,
        bool isVideo,
        string? ffmpegPath,
        out int width,
        out int height)
    {
        width = 0;
        height = 0;

        if (!File.Exists(localPath)) return null;

        if (isVideo || MediaConverterService.IsVideo(localPath))
        {
            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                return null;

            var frameBytes = TryExtractVideoFrame(ffmpegPath, localPath);
            return TryDecodeBytes(frameBytes, out width, out height);
        }

        try
        {
            // Read native dimensions via BitmapDecoder without keeping the file locked.
            using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    width = decoder.Frames[0].PixelWidth;
                    height = decoder.Frames[0].PixelHeight;
                }
            }
            catch { }

            stream.Position = 0;
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = PreviewDecodeWidth;
            img.StreamSource = stream;
            img.EndInit();
            img.Freeze();

            if (width == 0) width = img.PixelWidth;
            if (height == 0) height = img.PixelHeight;
            return img;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? TryDecodeBytes(byte[]? bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes is null || bytes.Length == 0) return null;

        try
        {
            using var ms = new MemoryStream(bytes);
            try
            {
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    width = decoder.Frames[0].PixelWidth;
                    height = decoder.Frames[0].PixelHeight;
                }
            }
            catch { }

            ms.Position = 0;
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = PreviewDecodeWidth;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();

            if (width == 0) width = img.PixelWidth;
            if (height == 0) height = img.PixelHeight;
            return img;
        }
        catch
        {
            return null;
        }
    }

    internal static byte[]? TryExtractVideoFrame(string ffmpegPath, string videoPath)
    {
        // Try 0.5s first to skip black lead-in frames; fall back to frame 0 for very short clips.
        return TryExtractVideoFrameAt(ffmpegPath, videoPath, "0.5")
            ?? TryExtractVideoFrameAt(ffmpegPath, videoPath, "0");
    }

    private static byte[]? TryExtractVideoFrameAt(string ffmpegPath, string videoPath, string seekSeconds)
    {
        var tempJpg = Path.Combine(Path.GetTempPath(), $"ipastudio_conflict_thumb_{Guid.NewGuid():N}.jpg");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"-y -loglevel error -ss {seekSeconds} -i \"{videoPath}\" -frames:v 1 -vf \"scale=360:-1\" -q:v 5 \"{tempJpg}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                // Do not redirect stdout/stderr without draining them (avoids OS pipe buffer deadlocks).
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            if (!proc.WaitForExit(3500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (File.Exists(tempJpg) && new FileInfo(tempJpg).Length > 0)
                return File.ReadAllBytes(tempJpg);
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempJpg)) File.Delete(tempJpg); } catch { }
        }
    }

    private static string FormatDimensionsAndSize(int width, int height, long bytes)
    {
        var sizeText = FormatBytes(bytes);
        if (width > 0 && height > 0)
            return $"{width}×{height} · {sizeText}";
        return sizeText;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return Loc.Get("L.Conflict.SizeUnknown");
        string[] units =
        [
            Loc.Get("L.Unit.B"), Loc.Get("L.Unit.KB"),
            Loc.Get("L.Unit.MB"), Loc.Get("L.Unit.GB"),
        ];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return string.Format(CultureInfo.CurrentCulture, "{0:0.#} {1}", value, units[unit]);
    }
}
