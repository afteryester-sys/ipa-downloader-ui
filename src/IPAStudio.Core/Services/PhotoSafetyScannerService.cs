using ImageMagick;
using IPAStudio.Core.Diagnostics;

namespace IPAStudio.Core.Services;

public enum PhotoSafetySensitivity
{
    Strict = 0,
    Balanced = 1,
    Sensitive = 2,
}

public sealed record PhotoSafetyResult(
    bool IsFlagged,
    double Confidence,
    double SkinRatio,
    double LargestBlobRatio,
    string Reason);

/// <summary>
/// Local, offline algorithmic content filter for Camera Roll photos and video thumbnails.
/// Uses YCbCr + HSV skin-locus segmentation, 4-connected region geometry, texture
/// smoothness filtering, and portrait/screenshot suppression without any neural network
/// or external model downloads.
/// </summary>
public sealed class PhotoSafetyScannerService
{
    private const int AnalysisSize = 160;

    /// <summary>
    /// Evaluates encoded image bytes (JPEG, PNG, HEIC, HEIF, WEBP, BMP, etc.) locally
    /// and returns whether the frame crosses the selected sensitivity threshold.
    /// </summary>
    public PhotoSafetyResult AnalyzeImageBytes(
        byte[]? imageBytes,
        PhotoSafetySensitivity sensitivity = PhotoSafetySensitivity.Balanced)
    {
        if (imageBytes is null || imageBytes.Length < 64)
            return new PhotoSafetyResult(false, 0, 0, 0, "empty");

        try
        {
            using var image = new MagickImage(imageBytes);
            if (image.Width < 16 || image.Height < 16)
                return new PhotoSafetyResult(false, 0, 0, 0, "too-small");

            image.AutoOrient();
            image.ColorSpace = ColorSpace.sRGB;
            image.Resize(new MagickGeometry(AnalysisSize, AnalysisSize)
            {
                IgnoreAspectRatio = true,
            });

            using var pixels = image.GetPixels();
            var rgb = pixels.ToByteArray(PixelMapping.RGB);
            if (rgb is null || rgb.Length < AnalysisSize * AnalysisSize * 3)
                return new PhotoSafetyResult(false, 0, 0, 0, "decode-empty");

            return AnalyzeRgbBuffer(rgb, AnalysisSize, AnalysisSize, sensitivity);
        }
        catch (Exception ex)
        {
            AppLog.Info($"PhotoSafetyScanner: skipped unreadable frame ({ex.Message})");
            return new PhotoSafetyResult(false, 0, 0, 0, "decode-error");
        }
    }

    /// <summary>
    /// Runs the multi-stage heuristic detector on a tight RGB24 buffer of size
    /// <paramref name="width"/> x <paramref name="height"/>. Exposed internally for
    /// deterministic unit testing without image codecs.
    /// </summary>
    internal PhotoSafetyResult AnalyzeRgbBuffer(
        ReadOnlySpan<byte> rgb,
        int width,
        int height,
        PhotoSafetySensitivity sensitivity = PhotoSafetySensitivity.Balanced)
    {
        var total = width * height;
        if (total <= 0 || rgb.Length < total * 3)
            return new PhotoSafetyResult(false, 0, 0, 0, "invalid-buffer");

        var mask = new bool[total];
        var lum = new byte[total];

        var skinCount = 0;
        var centralSkinCount = 0;
        var upperCenterSkinCount = 0;
        var lowerHalfSkinCount = 0;
        var brightNeutralCount = 0;

        var cLeft = (int)(width * 0.16);
        var cRight = (int)(width * 0.84);
        var cTop = (int)(height * 0.14);
        var cBottom = (int)(height * 0.88);
        var upperY = (int)(height * 0.42);
        var lowerY = (int)(height * 0.50);
        var faceLeft = (int)(width * 0.24);
        var faceRight = (int)(width * 0.76);

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * width;
            for (var x = 0; x < width; x++)
            {
                var idx = rowOffset + x;
                var p = idx * 3;
                int r = rgb[p];
                int g = rgb[p + 1];
                int b = rgb[p + 2];

                var luma = (byte)Math.Clamp((int)(0.299 * r + 0.587 * g + 0.114 * b), 0, 255);
                lum[idx] = luma;

                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));

                // Pure white / near-neutral flat UI areas (screenshots, documents)
                if (min >= 228 && (max - min) <= 12)
                    brightNeutralCount++;

                if (IsSkinPixel(r, g, b, max, min, luma))
                {
                    mask[idx] = true;
                    skinCount++;

                    if (x >= cLeft && x <= cRight && y >= cTop && y <= cBottom)
                        centralSkinCount++;

                    if (y < upperY && x >= faceLeft && x <= faceRight)
                        upperCenterSkinCount++;

                    if (y >= lowerY)
                        lowerHalfSkinCount++;
                }
            }
        }

        // Screenshot / text document check: high neutral bright backdrop + low organic skin
        var brightRatio = (double)brightNeutralCount / total;
        if (brightRatio >= 0.62)
            return new PhotoSafetyResult(false, 0.02, (double)skinCount / total, 0, "document-ui");

        var skinRatio = (double)skinCount / total;
        if (skinRatio < 0.06)
            return new PhotoSafetyResult(false, skinRatio, skinRatio, 0, "low-skin");

        // 4-connected BFS to measure largest contiguous skin blob
        var visited = new bool[total];
        var queue = new int[total];
        var largestBlob = 0;
        var blobSumX = 0L;
        var blobSumY = 0L;

        for (var start = 0; start < total; start++)
        {
            if (!mask[start] || visited[start]) continue;

            var head = 0;
            var tail = 0;
            queue[tail++] = start;
            visited[start] = true;

            long sx = 0, sy = 0;
            while (head < tail)
            {
                var cur = queue[head++];
                var cx = cur % width;
                var cy = cur / width;
                sx += cx;
                sy += cy;

                if (cx > 0)
                {
                    var n = cur - 1;
                    if (mask[n] && !visited[n]) { visited[n] = true; queue[tail++] = n; }
                }
                if (cx + 1 < width)
                {
                    var n = cur + 1;
                    if (mask[n] && !visited[n]) { visited[n] = true; queue[tail++] = n; }
                }
                if (cy > 0)
                {
                    var n = cur - width;
                    if (mask[n] && !visited[n]) { visited[n] = true; queue[tail++] = n; }
                }
                if (cy + 1 < height)
                {
                    var n = cur + width;
                    if (mask[n] && !visited[n]) { visited[n] = true; queue[tail++] = n; }
                }
            }

            if (tail > largestBlob)
            {
                largestBlob = tail;
                blobSumX = sx;
                blobSumY = sy;
            }
        }

        var largestBlobRatio = (double)largestBlob / total;
        var centralTotal = Math.Max(1, (cRight - cLeft + 1) * (cBottom - cTop + 1));
        var centralSkinRatio = (double)centralSkinCount / centralTotal;

        // Texture smoothness inside skin regions (high-frequency sand/wood/fur drops score)
        long gradSum = 0;
        var gradSamples = 0;
        for (var y = 0; y < height - 1; y++)
        {
            var row = y * width;
            for (var x = 0; x < width - 1; x++)
            {
                var i = row + x;
                if (!mask[i]) continue;
                var dx = Math.Abs(lum[i] - lum[i + 1]);
                var dy = Math.Abs(lum[i] - lum[i + width]);
                gradSum += dx + dy;
                gradSamples++;
            }
        }
        var avgTexture = gradSamples > 0 ? (double)gradSum / gradSamples : 0;

        // Sharp UI edge check catches orange/beige charts or slides
        var centroidY = largestBlob > 0 ? (double)blobSumY / largestBlob / height : 0.5;
        var upperDominance = skinCount > 0 ? (double)upperCenterSkinCount / skinCount : 0;
        var lowerFraction = skinCount > 0 ? (double)lowerHalfSkinCount / skinCount : 0;

        // Base heuristic confidence from skin ratio, largest contiguous region, and centrality
        var rawScore =
            0.38 * Math.Clamp(skinRatio / 0.45, 0, 1) +
            0.38 * Math.Clamp(largestBlobRatio / 0.35, 0, 1) +
            0.24 * Math.Clamp(centralSkinRatio / 0.45, 0, 1);

        if (lowerFraction >= 0.38 && centralSkinRatio >= 0.22)
            rawScore += 0.08;

        // Selfie / portrait suppression: tight upper-center oval without lower torso skin
        if (upperDominance > 0.58 && lowerFraction < 0.22 && centroidY < 0.42)
            rawScore -= 0.26;

        // Rough non-skin texture suppression (sand, bricks, bark, textured fabric)
        if (avgTexture > 32.0)
            return new PhotoSafetyResult(false, 0.15, skinRatio, largestBlobRatio, "high-texture");

        if (avgTexture > 14.0)
            rawScore -= Math.Clamp((avgTexture - 14.0) / 18.0 * 0.55, 0, 0.55);

        // Hard neutral/screenshot suppression when partial UI borders exist
        if (brightRatio >= 0.38 && largestBlobRatio < 0.16)
            rawScore -= 0.18;

        var confidence = Math.Clamp(rawScore, 0.0, 1.0);

        var (minConf, minBlob, minSkin) = sensitivity switch
        {
            PhotoSafetySensitivity.Strict => (0.64, 0.18, 0.24),
            PhotoSafetySensitivity.Sensitive => (0.34, 0.08, 0.11),
            _ => (0.48, 0.12, 0.16),
        };

        var flagged = confidence >= minConf && largestBlobRatio >= minBlob && skinRatio >= minSkin;
        var reason = flagged ? "heuristic-match" : "below-threshold";
        return new PhotoSafetyResult(flagged, confidence, skinRatio, largestBlobRatio, reason);
    }

    private static bool IsSkinPixel(int r, int g, int b, int max, int min, byte luma)
    {
        if (luma < 42) return false;
        if (r <= g || r <= b || (max - min) < 12) return false;
        if (r < 75 || g < 32 || b < 18) return false;
        if (Math.Abs(r - g) < 10) return false;

        // ITU-R BT.601 Cb/Cr chroma skin locus
        var cb = 128.0 - 0.168736 * r - 0.331264 * g + 0.5 * b;
        var cr = 128.0 + 0.5 * r - 0.418688 * g - 0.081312 * b;
        if (cb < 77 || cb > 129 || cr < 133 || cr > 176)
            return false;

        // HSV guard avoids neon reds/yellows and grey walls
        var delta = (double)(max - min);
        var sat = max > 0 ? delta / max : 0;
        if (sat < 0.12 || sat > 0.78) return false;

        double hue;
        if (max == r)
            hue = 60.0 * (((g - b) / delta) % 6.0);
        else if (max == g)
            hue = 60.0 * ((b - r) / delta + 2.0);
        else
            hue = 60.0 * ((r - g) / delta + 4.0);
        if (hue < 0) hue += 360.0;

        return hue <= 48.0 || hue >= 335.0;
    }
}
