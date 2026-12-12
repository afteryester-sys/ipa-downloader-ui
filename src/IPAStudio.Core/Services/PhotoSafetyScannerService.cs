using ImageMagick;
using IPAStudio.Core.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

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
/// Local, offline vision analyzer for device media thumbnails and frames.
/// Uses the bundled lightweight ONNX detection model (tools/vision/v320.onnx, 320x320)
/// via Microsoft.ML.OnnxRuntime for high accuracy and multi-threaded CPU throughput,
/// with a deterministic heuristic fallback if the model file is unavailable.
/// </summary>
public sealed class PhotoSafetyScannerService : IDisposable
{
    private const int ModelInputSize = 320;
    private const int HeuristicAnalysisSize = 160;
    private const int NumBoxCoords = 4;

    // Class indices in v320.onnx (18 classes, output rows 4..21)
    private const int ClassFemaleGenitaliaCovered = 0;
    private const int ClassButtocksExposed = 2;
    private const int ClassFemaleBreastExposed = 3;
    private const int ClassFemaleGenitaliaExposed = 4;
    private const int ClassAnusExposed = 6;
    private const int ClassMaleGenitaliaExposed = 14;
    private const int ClassAnusCovered = 15;

    private static readonly int[] PrimaryExplicitClasses =
    [
        ClassFemaleGenitaliaExposed,
        ClassMaleGenitaliaExposed,
        ClassFemaleBreastExposed,
        ClassAnusExposed,
    ];

    private static readonly int[] SecondaryCoveredClasses =
    [
        ClassFemaleGenitaliaCovered,
        ClassAnusCovered,
    ];

    private readonly string? _explicitModelPath;
    private readonly object _sessionLock = new();
    private InferenceSession? _session;
    private string _inputName = "images";
    private bool _sessionInitAttempted;
    private bool _disposed;

    public PhotoSafetyScannerService(string? modelPath = null)
    {
        _explicitModelPath = modelPath;
    }

    /// <summary>
    /// True when the local ONNX vision model is loaded (or can be loaded).
    /// </summary>
    public bool IsNeuralModelAvailable => EnsureSession() is not null;

    /// <summary>
    /// Evaluates encoded image bytes (JPEG, PNG, HEIC, HEIF, WEBP, BMP, etc.) locally
    /// and returns whether the frame crosses the selected sensitivity threshold.
    /// </summary>
    public PhotoSafetyResult AnalyzeImageBytes(
        byte[]? imageBytes,
        PhotoSafetySensitivity sensitivity = PhotoSafetySensitivity.Balanced)
    {
        return AnalyzeImageBytesInternal(imageBytes, sensitivity, reusableTensor: null);
    }

    /// <summary>
    /// Evaluates a batch of encoded images in parallel across CPU cores, reusing
    /// per-worker tensor buffers to avoid GC pressure.
    /// </summary>
    public PhotoSafetyResult[] AnalyzeImageBatch(
        IReadOnlyList<byte[]?> frames,
        PhotoSafetySensitivity sensitivity = PhotoSafetySensitivity.Balanced,
        CancellationToken ct = default)
    {
        var count = frames.Count;
        var results = new PhotoSafetyResult[count];
        if (count == 0) return results;

        // Warm up the ONNX session once before fanning out across worker threads.
        EnsureSession();

        var parallelism = Math.Clamp(Environment.ProcessorCount - 1, 2, 6);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism,
            CancellationToken = ct,
        };

        Parallel.For(
            0,
            count,
            options,
            localInit: () => new float[3 * ModelInputSize * ModelInputSize],
            body: (i, _, tensorBuf) =>
            {
                results[i] = AnalyzeImageBytesInternal(frames[i], sensitivity, tensorBuf);
                return tensorBuf;
            },
            localFinally: _ => { });

        return results;
    }

    private PhotoSafetyResult AnalyzeImageBytesInternal(
        byte[]? imageBytes,
        PhotoSafetySensitivity sensitivity,
        float[]? reusableTensor)
    {
        if (imageBytes is null || imageBytes.Length < 64)
            return new PhotoSafetyResult(false, 0, 0, 0, "empty");

        var session = EnsureSession();
        if (session is not null)
        {
            try
            {
                return AnalyzeWithOnnx(session, imageBytes, sensitivity, reusableTensor);
            }
            catch (Exception ex)
            {
                AppLog.Info($"PhotoSafetyScanner: skipped unreadable frame ({ex.Message})");
                return new PhotoSafetyResult(false, 0, 0, 0, "decode-error");
            }
        }

        // Fallback if model file is missing (e.g. stripped dev environment)
        try
        {
            using var image = DecodeImageFast(imageBytes, HeuristicAnalysisSize);
            if (image.Width < 16 || image.Height < 16)
                return new PhotoSafetyResult(false, 0, 0, 0, "too-small");

            image.AutoOrient();
            image.ColorSpace = ColorSpace.sRGB;
            image.FilterType = FilterType.Triangle;
            image.Resize(new MagickGeometry(HeuristicAnalysisSize, HeuristicAnalysisSize)
            {
                IgnoreAspectRatio = true,
            });

            using var pixels = image.GetPixels();
            var rgb = pixels.ToByteArray(PixelMapping.RGB);
            if (rgb is null || rgb.Length < HeuristicAnalysisSize * HeuristicAnalysisSize * 3)
                return new PhotoSafetyResult(false, 0, 0, 0, "decode-empty");

            return AnalyzeRgbBuffer(rgb, HeuristicAnalysisSize, HeuristicAnalysisSize, sensitivity);
        }
        catch (Exception ex)
        {
            AppLog.Info($"PhotoSafetyScanner: skipped unreadable frame ({ex.Message})");
            return new PhotoSafetyResult(false, 0, 0, 0, "decode-error");
        }
    }

    private PhotoSafetyResult AnalyzeWithOnnx(
        InferenceSession session,
        byte[] imageBytes,
        PhotoSafetySensitivity sensitivity,
        float[]? reusableTensor)
    {
        using var image = DecodeImageFast(imageBytes, ModelInputSize);
        if (image.Width < 16 || image.Height < 16)
            return new PhotoSafetyResult(false, 0, 0, 0, "too-small");

        image.AutoOrient();
        image.ColorSpace = ColorSpace.sRGB;
        image.FilterType = FilterType.Triangle;

        // Preserve aspect ratio into <= 320x320, then place top-left on a 320x320 black canvas
        // (exact equivalent of NudeNet's bottom-right zero padding before square resize).
        if (image.Width != ModelInputSize || image.Height != ModelInputSize)
        {
            image.Resize(new MagickGeometry(ModelInputSize, ModelInputSize)
            {
                IgnoreAspectRatio = false,
            });
        }

        var w = (int)image.Width;
        var h = (int)image.Height;
        if (w <= 0 || h <= 0 || w > ModelInputSize || h > ModelInputSize)
            return new PhotoSafetyResult(false, 0, 0, 0, "decode-bounds");

        using var pixels = image.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.RGB);
        if (rgb is null || rgb.Length < w * h * 3)
            return new PhotoSafetyResult(false, 0, 0, 0, "decode-empty");

        const int planeSize = ModelInputSize * ModelInputSize;
        var tensorData = reusableTensor ?? new float[3 * planeSize];
        Array.Clear(tensorData, 0, tensorData.Length);

        const float inv255 = 1f / 255f;
        var planeG = planeSize;
        var planeB = planeSize * 2;

        for (var y = 0; y < h; y++)
        {
            var srcRow = y * w * 3;
            var dstRow = y * ModelInputSize;
            for (var x = 0; x < w; x++)
            {
                var s = srcRow + x * 3;
                var d = dstRow + x;
                tensorData[d] = rgb[s] * inv255;
                tensorData[planeG + d] = rgb[s + 1] * inv255;
                tensorData[planeB + d] = rgb[s + 2] * inv255;
            }
        }

        var inputTensor = new DenseTensor<float>(tensorData, [1, 3, ModelInputSize, ModelInputSize]);
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, inputTensor) };

        using var outputs = session.Run(inputs);
        var outputTensor = outputs.First().AsTensor<float>();
        return EvaluateOnnxOutput(outputTensor, sensitivity);
    }

    internal static PhotoSafetyResult EvaluateOnnxOutput(
        Tensor<float> output,
        PhotoSafetySensitivity sensitivity)
    {
        var dims = output.Dimensions;
        if (dims.Length != 3 || dims[1] < NumBoxCoords + 18 || dims[2] <= 0)
            return new PhotoSafetyResult(false, 0, 0, 0, "invalid-output");

        var numAnchors = dims[2];
        ReadOnlySpan<float> data = output is DenseTensor<float> dense
            ? dense.Buffer.Span
            : output.ToArray();

        var (primaryThreshold, buttocksThreshold, coveredThreshold) = sensitivity switch
        {
            PhotoSafetySensitivity.Strict => (0.52f, 0.62f, 1.01f),
            PhotoSafetySensitivity.Sensitive => (0.25f, 0.34f, 0.58f),
            _ => (0.38f, 0.48f, 1.01f),
        };

        var bestPrimaryScore = 0f;
        var bestButtocksScore = 0f;
        var bestCoveredScore = 0f;
        var bestBoxAreaRatio = 0f;

        var wRowOffset = 2 * numAnchors;
        var hRowOffset = 3 * numAnchors;
        const float canvasArea = ModelInputSize * ModelInputSize;

        for (var a = 0; a < numAnchors; a++)
        {
            var bw = data[wRowOffset + a];
            var bh = data[hRowOffset + a];
            // Skip tiny noise boxes (< 8x8 px on 320x320 canvas)
            if (bw < 8f || bh < 8f) continue;

            for (var i = 0; i < PrimaryExplicitClasses.Length; i++)
            {
                var score = data[(NumBoxCoords + PrimaryExplicitClasses[i]) * numAnchors + a];
                if (score > bestPrimaryScore)
                {
                    bestPrimaryScore = score;
                    bestBoxAreaRatio = Math.Clamp((bw * bh) / canvasArea, 0f, 1f);
                }
            }

            var bScore = data[(NumBoxCoords + ClassButtocksExposed) * numAnchors + a];
            if (bScore > bestButtocksScore)
            {
                bestButtocksScore = bScore;
                if (bScore > bestPrimaryScore)
                    bestBoxAreaRatio = Math.Clamp((bw * bh) / canvasArea, 0f, 1f);
            }

            if (coveredThreshold <= 1.0f)
            {
                for (var i = 0; i < SecondaryCoveredClasses.Length; i++)
                {
                    var score = data[(NumBoxCoords + SecondaryCoveredClasses[i]) * numAnchors + a];
                    if (score > bestCoveredScore)
                        bestCoveredScore = score;
                }
            }
        }

        var isFlagged =
            bestPrimaryScore >= primaryThreshold ||
            bestButtocksScore >= buttocksThreshold ||
            bestCoveredScore >= coveredThreshold;

        var maxScore = Math.Max(bestPrimaryScore, Math.Max(bestButtocksScore, bestCoveredScore));
        var reason = isFlagged ? "model-match" : "model-clear";
        return new PhotoSafetyResult(
            isFlagged,
            Math.Clamp(maxScore, 0.0, 1.0),
            0,
            bestBoxAreaRatio,
            reason);
    }

    private static MagickImage DecodeImageFast(byte[] imageBytes, int targetSize)
    {
        var settings = new MagickReadSettings();
        // Fast libjpeg-turbo DCT downscaling when decoding JPEG buffers
        if (imageBytes.Length >= 2 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8)
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{targetSize}x{targetSize}");

        return new MagickImage(imageBytes, settings);
    }

    private InferenceSession? EnsureSession()
    {
        if (_disposed) return null;
        if (_sessionInitAttempted) return _session;

        lock (_sessionLock)
        {
            if (_sessionInitAttempted || _disposed) return _session;
            _sessionInitAttempted = true;

            var modelPath = ResolveModelPath(_explicitModelPath);
            if (modelPath is null)
            {
                AppLog.Warn("PhotoSafetyScanner: local ONNX model (tools/vision/v320.onnx) not found, using fallback.");
                return null;
            }

            try
            {
                var opts = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    IntraOpNumThreads = 1,
                    InterOpNumThreads = 1,
                    EnableMemoryPattern = true,
                    EnableCpuMemArena = true,
                };

                _session = new InferenceSession(modelPath, opts);
                _inputName = _session.InputMetadata.Keys.FirstOrDefault() ?? "images";
                AppLog.Info($"PhotoSafetyScanner: loaded local ONNX model ({Path.GetFileName(modelPath)}, input={_inputName})");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"PhotoSafetyScanner: failed to load ONNX model ({ex.Message}), using fallback.");
                _session?.Dispose();
                _session = null;
            }

            return _session;
        }
    }

    private static string? ResolveModelPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "vision", "v320.onnx"),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools", "vision", "v320.onnx"),
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        // Dev/test fallback: walk up to repo root
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            var devPath = Path.Combine(dir.FullName, "src", "IPAStudio.App", "tools", "vision", "v320.onnx");
            if (File.Exists(devPath)) return devPath;

            var toolsPath = Path.Combine(dir.FullName, "tools", "vision", "v320.onnx");
            if (File.Exists(toolsPath)) return toolsPath;
        }

        return null;
    }

    /// <summary>
    /// Runs the multi-stage heuristic detector on a tight RGB24 buffer of size
    /// <paramref name="width"/> x <paramref name="height"/>. Retained as a fallback
    /// when the ONNX model file is absent and for deterministic buffer unit tests.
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

        var brightRatio = (double)brightNeutralCount / total;
        if (brightRatio >= 0.62)
            return new PhotoSafetyResult(false, 0.02, (double)skinCount / total, 0, "document-ui");

        var skinRatio = (double)skinCount / total;
        if (skinRatio < 0.06)
            return new PhotoSafetyResult(false, skinRatio, skinRatio, 0, "low-skin");

        var visited = new bool[total];
        var queue = new int[total];
        var largestBlob = 0;
        var blobSumY = 0L;

        for (var start = 0; start < total; start++)
        {
            if (!mask[start] || visited[start]) continue;

            var head = 0;
            var tail = 0;
            queue[tail++] = start;
            visited[start] = true;

            long sy = 0;
            while (head < tail)
            {
                var cur = queue[head++];
                var cx = cur % width;
                var cy = cur / width;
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
                blobSumY = sy;
            }
        }

        var largestBlobRatio = (double)largestBlob / total;
        var centralTotal = Math.Max(1, (cRight - cLeft + 1) * (cBottom - cTop + 1));
        var centralSkinRatio = (double)centralSkinCount / centralTotal;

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

        var centroidY = largestBlob > 0 ? (double)blobSumY / largestBlob / height : 0.5;
        var upperDominance = skinCount > 0 ? (double)upperCenterSkinCount / skinCount : 0;
        var lowerFraction = skinCount > 0 ? (double)lowerHalfSkinCount / skinCount : 0;

        var rawScore =
            0.38 * Math.Clamp(skinRatio / 0.45, 0, 1) +
            0.38 * Math.Clamp(largestBlobRatio / 0.35, 0, 1) +
            0.24 * Math.Clamp(centralSkinRatio / 0.45, 0, 1);

        if (lowerFraction >= 0.38 && centralSkinRatio >= 0.22)
            rawScore += 0.08;

        if (upperDominance > 0.58 && lowerFraction < 0.22 && centroidY < 0.42)
            rawScore -= 0.26;

        if (avgTexture > 32.0)
            return new PhotoSafetyResult(false, 0.15, skinRatio, largestBlobRatio, "high-texture");

        if (avgTexture > 14.0)
            rawScore -= Math.Clamp((avgTexture - 14.0) / 18.0 * 0.55, 0, 0.55);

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

        var cb = 128.0 - 0.168736 * r - 0.331264 * g + 0.5 * b;
        var cr = 128.0 + 0.5 * r - 0.418688 * g - 0.081312 * b;
        if (cb < 77 || cb > 129 || cr < 133 || cr > 176)
            return false;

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

    public void Dispose()
    {
        lock (_sessionLock)
        {
            if (_disposed) return;
            _disposed = true;
            _session?.Dispose();
            _session = null;
        }
    }
}
