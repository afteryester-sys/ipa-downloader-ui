using System.Net.Http;
using System.Security.Cryptography;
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

internal readonly record struct YoloScores(
    float Primary,
    float Buttocks,
    float Covered,
    float BestBoxAreaRatio,
    float BodyContext = 0f);

internal readonly record struct VitScores(
    float Drawings,
    float Hentai,
    float Neutral,
    float Porn,
    float Sexy);

/// <summary>
/// High-accuracy local offline 3-model ONNX ensemble for device media analysis:
///   Stage 1A: v320.onnx   (YOLOv8n 320x320 fast anatomical detector, bundled)
///   Stage 1B: vcls224.onnx (ViT-base 224x224 quantized whole-image semantic classifier)
///   Stage 2 : v640m.onnx  (YOLOv8m 640x640 high-resolution detector + horizontal-flip TTA
///                          on any candidate flagged by Stage 1)
/// Runs 100% locally via Microsoft.ML.OnnxRuntime across CPU cores.
/// </summary>
public sealed class PhotoSafetyScannerService : IDisposable
{
    private const int Model320Size = 320;
    private const int Model640Size = 640;
    private const int ModelClsSize = 224;
    private const int HeuristicAnalysisSize = 160;
    private const int NumBoxCoords = 4;

    // On-demand high-accuracy pro ensemble models stored under %LOCALAPPDATA%\IPAStudio\models\
    private const string Model640FileName = "v640m.onnx";
    private const string Model640Url = "https://huggingface.co/zhangsongbo365/nudenet_onnx/resolve/main/640m.onnx";
    private const string Model640Sha256 = "5fd488c39acfb268efb4a92bce4fbc95967c059bd7ee1c01026fcaf81aec5c9e";

    private const string ModelClsFileName = "vcls224.onnx";
    private const string ModelClsUrl = "https://huggingface.co/onnx-community/nsfw-image-detector-ONNX/resolve/main/onnx/model_uint8.onnx";
    private const string ModelClsSha256 = "10354606f3442d24308c0a37d1fd6205ab7ce7bf31669e186a4fc5cf7f51b455";

    // Class indices in v320.onnx / v640m.onnx (18 classes, output rows 4..21)
    private const int ClassFemaleGenitaliaCovered = 0;
    private const int ClassFaceFemale = 1;
    private const int ClassButtocksExposed = 2;
    private const int ClassFemaleBreastExposed = 3;
    private const int ClassFemaleGenitaliaExposed = 4;
    private const int ClassMaleBreastExposed = 5;
    private const int ClassAnusExposed = 6;
    private const int ClassBellyCovered = 8;
    private const int ClassArmpitsExposed = 11;
    private const int ClassFaceMale = 12;
    private const int ClassBellyExposed = 13;
    private const int ClassMaleGenitaliaExposed = 14;
    private const int ClassAnusCovered = 15;
    private const int ClassFemaleBreastCovered = 16;
    private const int ClassButtocksCovered = 17;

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

    // Human body/torso context classes: distinguishes a real human body from isolated hands/fists/objects.
    private static readonly int[] BodyContextClasses =
    [
        ClassFaceFemale,
        ClassFaceMale,
        ClassMaleBreastExposed,
        ClassBellyCovered,
        ClassBellyExposed,
        ClassArmpitsExposed,
        ClassFemaleBreastCovered,
        ClassButtocksCovered,
    ];

    private readonly string? _explicitModelPath;
    private readonly object _sessionLock = new();
    private InferenceSession? _session320;
    private string _input320Name = "images";
    private InferenceSession? _session640;
    private string _input640Name = "images";
    private InferenceSession? _sessionCls;
    private string _inputClsName = "pixel_values";
    private bool _sessionInitAttempted;
    private bool _disposed;

    public PhotoSafetyScannerService(string? modelPath = null)
    {
        _explicitModelPath = modelPath;
    }

    public bool IsNeuralModelAvailable => EnsureSessions().Session320 is not null;
    public bool IsFullEnsembleAvailable
    {
        get
        {
            var s = EnsureSessions();
            return s.Session320 is not null && s.Session640 is not null && s.SessionCls is not null;
        }
    }

    public static string GetUserModelsDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "IPAStudio", "models");
    }

    /// <summary>
    /// Ensures the high-accuracy ensemble models (v640m.onnx + vcls224.onnx) are downloaded
    /// and SHA-256 verified in %LOCALAPPDATA%\IPAStudio\models\. Safe to call repeatedly:
    /// already-cached files return immediately. Gracefully degrades to bundled v320.onnx if offline.
    /// </summary>
    public async Task EnsureEnsembleModelsAsync(
        IProgress<(int ModelIndex, int TotalModels, int Percent)>? progress = null,
        CancellationToken ct = default)
    {
        var dir = GetUserModelsDirectory();
        Directory.CreateDirectory(dir);

        var targets = new (string FileName, string Url, string Sha256)[]
        {
            (ModelClsFileName, ModelClsUrl, ModelClsSha256),
            (Model640FileName, Model640Url, Model640Sha256),
        };

        var anyDownloaded = false;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("IPAStudio/1.0");

        for (var i = 0; i < targets.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (fileName, url, expectedSha) = targets[i];
            var destPath = Path.Combine(dir, fileName);

            if (File.Exists(destPath) && new FileInfo(destPath).Length > 10 * 1024 * 1024)
                continue;

            var partPath = destPath + ".part";
            try
            {
                progress?.Report((i + 1, targets.Length, 0));
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                {
                    var buffer = new byte[128 * 1024];
                    long readTotal = 0;
                    var lastPct = -1;

                    while (true)
                    {
                        var read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        readTotal += read;

                        if (totalBytes > 0)
                        {
                            var pct = (int)Math.Clamp(readTotal * 100L / totalBytes, 0, 100);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                progress?.Report((i + 1, targets.Length, pct));
                            }
                        }
                    }

                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }

                // Verify SHA-256 integrity
                string actualSha;
                await using (var verifyFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
                {
                    var hashBytes = await SHA256.HashDataAsync(verifyFs, ct).ConfigureAwait(false);
                    actualSha = Convert.ToHexString(hashBytes).ToLowerInvariant();
                }

                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(partPath); } catch { }
                    AppLog.Warn($"PhotoSafetyScanner: checksum mismatch for {fileName} (expected {expectedSha}, got {actualSha})");
                    continue;
                }

                File.Move(partPath, destPath, overwrite: true);
                anyDownloaded = true;
                AppLog.Info($"PhotoSafetyScanner: cached ensemble model {fileName} ({actualSha[..12]}...)");
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                AppLog.Warn($"PhotoSafetyScanner: could not download {fileName} ({ex.Message}); continuing with available local models.");
            }
        }

        if (anyDownloaded)
        {
            lock (_sessionLock)
            {
                _sessionInitAttempted = false;
            }
        }

        EnsureSessions();
    }

    public PhotoSafetyResult AnalyzeImageBytes(
        byte[]? imageBytes,
        PhotoSafetySensitivity sensitivity = PhotoSafetySensitivity.Balanced)
    {
        return AnalyzeImageBytesInternal(imageBytes, sensitivity, buffers: null);
    }

    internal (YoloScores Det320, YoloScores? Det640, VitScores? Vit) InspectEnsembleScores(byte[] imageBytes)
    {
        var (session320, session640, sessionCls) = EnsureSessions();
        using var baseImage = DecodeImageFast(imageBytes, Model640Size);
        baseImage.AutoOrient();
        baseImage.ColorSpace = ColorSpace.sRGB;
        baseImage.FilterType = FilterType.Triangle;

        var d320 = session320 is not null ? RunYoloDetector(session320, _input320Name, baseImage, Model320Size, null, false) : default;
        var vit = sessionCls is not null ? RunVitClassifier(sessionCls, _inputClsName, baseImage, null) : (VitScores?)null;
        YoloScores? d640 = null;
        if (session640 is not null)
        {
            var o = RunYoloDetector(session640, _input640Name, baseImage, Model640Size, null, false);
            var f = RunYoloDetector(session640, _input640Name, baseImage, Model640Size, null, true);
            d640 = new YoloScores(
                Math.Max(o.Primary, f.Primary),
                Math.Max(o.Buttocks, f.Buttocks),
                Math.Max(o.Covered, f.Covered),
                Math.Max(o.BestBoxAreaRatio, f.BestBoxAreaRatio),
                Math.Max(o.BodyContext, f.BodyContext));
        }
        return (d320, d640, vit);
    }

    public PhotoSafetyResult[] AnalyzeImageBatch(
        IReadOnlyList<byte[]?> frames,
        PhotoSafetySensitivity sensitivity = PhotoSafetySensitivity.Balanced,
        CancellationToken ct = default)
    {
        var count = frames.Count;
        var results = new PhotoSafetyResult[count];
        if (count == 0) return results;

        EnsureSessions();

        // Gentle background parallelism: 2-3 BelowNormal workers keep the PC cool and responsive
        // (~15-22% CPU instead of 50%+) while still saturating USB thumbnail transfer speed.
        var parallelism = Math.Clamp(Environment.ProcessorCount / 3, 2, 3);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism,
            CancellationToken = ct,
        };

        Parallel.For(
            0,
            count,
            options,
            localInit: () => new WorkerTensorBuffers(),
            body: (i, _, bufs) =>
            {
                var prevPriority = Thread.CurrentThread.Priority;
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    results[i] = AnalyzeImageBytesInternal(frames[i], sensitivity, bufs);
                }
                finally
                {
                    Thread.CurrentThread.Priority = prevPriority;
                }
                return bufs;
            },
            localFinally: _ => { });

        return results;
    }

    private PhotoSafetyResult AnalyzeImageBytesInternal(
        byte[]? imageBytes,
        PhotoSafetySensitivity sensitivity,
        WorkerTensorBuffers? buffers)
    {
        if (imageBytes is null || imageBytes.Length < 64)
            return new PhotoSafetyResult(false, 0, 0, 0, "empty");

        var (session320, session640, sessionCls) = EnsureSessions();
        if (session320 is not null)
        {
            try
            {
                return AnalyzeWithEnsemble(session320, session640, sessionCls, imageBytes, sensitivity, buffers);
            }
            catch (Exception ex)
            {
                AppLog.Info($"PhotoSafetyScanner: skipped unreadable frame ({ex.Message})");
                return new PhotoSafetyResult(false, 0, 0, 0, "decode-error");
            }
        }

        // Heuristic fallback only when no ONNX model is present at all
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

    private PhotoSafetyResult AnalyzeWithEnsemble(
        InferenceSession session320,
        InferenceSession? session640,
        InferenceSession? sessionCls,
        byte[] imageBytes,
        PhotoSafetySensitivity sensitivity,
        WorkerTensorBuffers? buffers)
    {
        // Fast-path: decode ONCE at 320px for Stage 1A (v320) + Stage 1B (ViT 224).
        // Avoids decoding/cloning 640px images on the ~96% of frames that never need Stage 2.
        using var stage1Image = DecodeImageFast(imageBytes, Model320Size);
        if (stage1Image.Width < 16 || stage1Image.Height < 16)
            return new PhotoSafetyResult(false, 0, 0, 0, "too-small");

        stage1Image.AutoOrient();
        stage1Image.ColorSpace = ColorSpace.sRGB;
        stage1Image.FilterType = FilterType.Triangle;

        // Stage 1A: Fast 320x320 YOLOv8n anatomical screening + quick broad skin-pixel presence check (in-place, no clone)
        var (det320, quickSkinRatio) = RunYoloDetectorWithSkinCheck(
            session320, _input320Name, stage1Image, Model320Size, buffers?.Buf320, flipHorizontal: false, inPlace: true);

        // Fast-path skip: virtually no skin tone (< 3.5%) AND v320 saw neither explicit regions
        // nor human body context (documents, receipts, dark UI screenshots, cars, icons).
        if (quickSkinRatio < 0.035f &&
            det320.Primary < 0.08f &&
            det320.Buttocks < 0.08f &&
            det320.BodyContext < 0.15f)
        {
            return new PhotoSafetyResult(false, det320.Primary, quickSkinRatio, 0, "fast-clear");
        }

        // Stage 1B: Whole-image ViT-base 224x224 semantic classifier (in-place resize from 320 -> 224, zero clone)
        VitScores? vit = sessionCls is not null
            ? RunVitClassifier(sessionCls, _inputClsName, stage1Image, buffers?.BufCls, inPlace: true)
            : null;

        // Stage 2: High-resolution 640x640 YOLOv8m + horizontal-flip TTA ONLY on real candidates
        // (skip when ViT already strongly confirms neutral/drawing unless v320 is extremely high).
        YoloScores? det640 = null;
        if (session640 is not null && ShouldRunDeepStage2(det320, vit, sensitivity))
        {
            using var hiResImage = DecodeImageFast(imageBytes, Model640Size);
            hiResImage.AutoOrient();
            hiResImage.ColorSpace = ColorSpace.sRGB;
            hiResImage.FilterType = FilterType.Triangle;

            var orig640 = RunYoloDetector(session640, _input640Name, hiResImage, Model640Size, buffers?.Buf640, flipHorizontal: false);
            var flip640 = RunYoloDetector(session640, _input640Name, hiResImage, Model640Size, buffers?.Buf640, flipHorizontal: true);
            det640 = new YoloScores(
                Primary: Math.Max(orig640.Primary, flip640.Primary),
                Buttocks: Math.Max(orig640.Buttocks, flip640.Buttocks),
                Covered: Math.Max(orig640.Covered, flip640.Covered),
                BestBoxAreaRatio: Math.Max(orig640.BestBoxAreaRatio, flip640.BestBoxAreaRatio),
                BodyContext: Math.Max(orig640.BodyContext, flip640.BodyContext));
        }

        return FuseEnsembleScores(det320, det640, vit, sensitivity);
    }

    private static bool ShouldRunDeepStage2(YoloScores det320, VitScores? vit, PhotoSafetySensitivity sensitivity)
    {
        var vitPorn = vit?.Porn ?? 0f;
        var vitHentai = vit?.Hentai ?? 0f;
        var vitSexy = vit?.Sexy ?? 0f;
        var vitExplicit = vitPorn + 0.85f * vitHentai + vitSexy;

        // If ViT is present and overwhelmingly says neutral/safe (e.g. hands, receipts, portraits),
        // don't waste two 640x640 passes unless v320 has an extreme hit with body context.
        if (vit.HasValue && vitExplicit < 0.08f)
            return det320.Primary >= 0.62f && det320.BodyContext >= 0.25f;

        return sensitivity switch
        {
            PhotoSafetySensitivity.Strict =>
                det320.Primary >= 0.22f || det320.Buttocks >= 0.28f || vitPorn >= 0.28f || vitExplicit >= 0.55f,
            PhotoSafetySensitivity.Sensitive =>
                det320.Primary >= 0.12f || det320.Buttocks >= 0.16f || det320.Covered >= 0.28f || vitPorn >= 0.14f || vitExplicit >= 0.30f,
            _ =>
                det320.Primary >= 0.15f || det320.Buttocks >= 0.20f || vitPorn >= 0.18f || vitExplicit >= 0.38f,
        };
    }

    internal static PhotoSafetyResult FuseEnsembleScores(
        YoloScores det320,
        YoloScores? det640,
        VitScores? vit,
        PhotoSafetySensitivity sensitivity)
    {
        var has640 = det640.HasValue;
        var hasVit = vit.HasValue;

        // When 640m ran, trust its higher-res judgment primarily while still keeping strong 320n hits
        var primary = has640 ? Math.Max(det640!.Value.Primary, det320.Primary * 0.80f) : det320.Primary;
        var buttocks = has640 ? Math.Max(det640!.Value.Buttocks, det320.Buttocks * 0.80f) : det320.Buttocks;
        var covered = has640 ? Math.Max(det640!.Value.Covered, det320.Covered * 0.80f) : det320.Covered;
        var bodyContext = has640 ? Math.Max(det640!.Value.BodyContext, det320.BodyContext) : det320.BodyContext;
        var area = has640 ? det640!.Value.BestBoxAreaRatio : det320.BestBoxAreaRatio;

        var vitPorn = vit?.Porn ?? 0f;
        var vitHentai = vit?.Hentai ?? 0f;
        var vitSexy = vit?.Sexy ?? 0f;
        var vitStrong = vitPorn + 0.70f * vitHentai;
        var vitExplicit = vitPorn + 0.85f * vitHentai + vitSexy;

        bool flagged;
        if (hasVit)
        {
            // Semantic veto: ViT-base sees the whole scene (hands/fists/receipts/chats score neutral ~ 0.95-1.00,
            // porn+sexy ~ 0.00). Requiring semantic corroboration OR extreme YOLO certainty + confirmed human body
            // eliminates false positives on fingers, hands, documents, and everyday objects while keeping
            // high recall on real nudity and undressed bodies.
            flagged = sensitivity switch
            {
                PhotoSafetySensitivity.Strict =>
                    vitStrong >= 0.76f ||
                    (primary >= 0.50f && vitExplicit >= 0.24f) ||
                    (buttocks >= 0.58f && vitExplicit >= 0.28f) ||
                    (primary >= 0.80f && bodyContext >= 0.35f),

                PhotoSafetySensitivity.Sensitive =>
                    vitStrong >= 0.32f ||
                    vitExplicit >= 0.68f ||
                    (primary >= 0.22f && vitExplicit >= 0.10f) ||
                    (buttocks >= 0.30f && vitExplicit >= 0.14f) ||
                    (covered >= 0.48f && vitExplicit >= 0.42f) ||
                    (primary >= 0.70f && bodyContext >= 0.30f),

                _ => // Balanced
                    vitStrong >= 0.50f ||
                    (primary >= 0.32f && vitExplicit >= 0.14f) ||
                    (buttocks >= 0.42f && vitExplicit >= 0.18f) ||
                    (primary >= 0.22f && (vitStrong >= 0.28f || vitExplicit >= 0.50f)) ||
                    (primary >= 0.76f && bodyContext >= 0.30f),
            };
        }
        else
        {
            // Fallback calibration when only YOLO model(s) are present (e.g. offline without ViT)
            var (pThresh, bThresh, cThresh) = sensitivity switch
            {
                PhotoSafetySensitivity.Strict => (0.58f, 0.68f, 1.01f),
                PhotoSafetySensitivity.Sensitive => (0.30f, 0.40f, 0.62f),
                _ => (0.44f, 0.54f, 1.01f),
            };
            flagged = primary >= pThresh || buttocks >= bThresh || covered >= cThresh;
        }

        var confidence = hasVit
            ? Math.Clamp(Math.Max(vitPorn, Math.Min(Math.Max(primary, buttocks), Math.Max(vitExplicit + 0.25f, bodyContext >= 0.35f ? primary : vitExplicit))), 0.0, 1.0)
            : Math.Clamp(Math.Max(primary, buttocks), 0.0, 1.0);
        var reason = flagged
            ? (has640 && hasVit ? "ensemble-3m-match" : hasVit ? "ensemble-2m-match" : "model-match")
            : "model-clear";

        return new PhotoSafetyResult(flagged, confidence, 0, area, reason);
    }

    private static YoloScores RunYoloDetector(
        InferenceSession session,
        string inputName,
        MagickImage baseImage,
        int inputSize,
        float[]? reusableTensor,
        bool flipHorizontal)
    {
        return RunYoloDetectorWithSkinCheck(session, inputName, baseImage, inputSize, reusableTensor, flipHorizontal).Scores;
    }

    private static (YoloScores Scores, float SkinRatio) RunYoloDetectorWithSkinCheck(
        InferenceSession session,
        string inputName,
        MagickImage baseImage,
        int inputSize,
        float[]? reusableTensor,
        bool flipHorizontal,
        bool inPlace = false)
    {
        MagickImage? ownedClone = inPlace ? null : (MagickImage)baseImage.Clone();
        var work = ownedClone ?? baseImage;
        try
        {
            if (flipHorizontal)
                work.Flop();

            if (work.Width != inputSize || work.Height != inputSize)
            {
                work.Resize(new MagickGeometry((uint)inputSize, (uint)inputSize)
                {
                    IgnoreAspectRatio = false,
                });
            }

            var w = (int)work.Width;
            var h = (int)work.Height;
            if (w <= 0 || h <= 0 || w > inputSize || h > inputSize)
                return (default, 0f);

            using var pixels = work.GetPixels();
            var rgb = pixels.ToByteArray(PixelMapping.RGB);
            if (rgb is null || rgb.Length < w * h * 3)
                return (default, 0f);

            var planeSize = inputSize * inputSize;
            var tensorData = reusableTensor ?? new float[3 * planeSize];
            Array.Clear(tensorData, 0, tensorData.Length);

            const float inv255 = 1f / 255f;
            var planeG = planeSize;
            var planeB = planeSize * 2;
            var skinPixels = 0;

            for (var y = 0; y < h; y++)
            {
                var srcRow = y * w * 3;
                var dstRow = y * inputSize;
                for (var x = 0; x < w; x++)
                {
                    var s = srcRow + x * 3;
                    var d = dstRow + x;
                    var r = rgb[s];
                    var g = rgb[s + 1];
                    var b = rgb[s + 2];
                    tensorData[d] = r * inv255;
                    tensorData[planeG + d] = g * inv255;
                    tensorData[planeB + d] = b * inv255;

                    // Broad, permissive skin-tone check (catches all skin tones including low-light/warm)
                    if (r > 60 && g > 28 && b > 15 && r > g && r > b && (r - b) > 12)
                    {
                        var cb = 128 - (int)(0.1687f * r + 0.3313f * g - 0.5f * b);
                        var cr = 128 + (int)(0.5f * r - 0.4187f * g - 0.0813f * b);
                        if (cb >= 72 && cb <= 134 && cr >= 128 && cr <= 182)
                            skinPixels++;
                    }
                }
            }

            var skinRatio = (float)skinPixels / Math.Max(1, w * h);
            var inputTensor = new DenseTensor<float>(tensorData, [1, 3, inputSize, inputSize]);
            using var outputs = session.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
            return (ExtractYoloScores(outputs.First().AsTensor<float>(), inputSize), skinRatio);
        }
        finally
        {
            ownedClone?.Dispose();
        }
    }

    private static VitScores RunVitClassifier(
        InferenceSession session,
        string inputName,
        MagickImage baseImage,
        float[]? reusableTensor,
        bool inPlace = false)
    {
        MagickImage? ownedClone = inPlace ? null : (MagickImage)baseImage.Clone();
        var work = ownedClone ?? baseImage;
        try
        {
            work.Resize(new MagickGeometry((uint)ModelClsSize, (uint)ModelClsSize)
            {
                IgnoreAspectRatio = true,
            });

            using var pixels = work.GetPixels();
            var rgb = pixels.ToByteArray(PixelMapping.RGB);
            const int planeSize = ModelClsSize * ModelClsSize;
            if (rgb is null || rgb.Length < planeSize * 3)
                return default;

            var tensorData = reusableTensor ?? new float[3 * planeSize];
            var planeG = planeSize;
            var planeB = planeSize * 2;

            const float scale = 2f / 255f;
            for (var i = 0; i < planeSize; i++)
            {
                var s = i * 3;
                tensorData[i] = rgb[s] * scale - 1f;
                tensorData[planeG + i] = rgb[s + 1] * scale - 1f;
                tensorData[planeB + i] = rgb[s + 2] * scale - 1f;
            }

            var inputTensor = new DenseTensor<float>(tensorData, [1, 3, ModelClsSize, ModelClsSize]);
            using var outputs = session.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
            var logits = outputs.First().AsTensor<float>().ToArray();
            if (logits.Length < 5)
                return default;

            var maxLogit = logits[0];
            for (var i = 1; i < 5; i++)
                if (logits[i] > maxLogit) maxLogit = logits[i];

            Span<float> probs = stackalloc float[5];
            var sum = 0f;
            for (var i = 0; i < 5; i++)
            {
                probs[i] = MathF.Exp(logits[i] - maxLogit);
                sum += probs[i];
            }
            if (sum > 0f)
            {
                for (var i = 0; i < 5; i++) probs[i] /= sum;
            }

            return new VitScores(probs[0], probs[1], probs[2], probs[3], probs[4]);
        }
        finally
        {
            ownedClone?.Dispose();
        }
    }

    internal static YoloScores ExtractYoloScores(Tensor<float> output, int inputSize)
    {
        var dims = output.Dimensions;
        if (dims.Length != 3 || dims[1] < NumBoxCoords + 18 || dims[2] <= 0)
            return default;

        var numAnchors = dims[2];
        ReadOnlySpan<float> data = output is DenseTensor<float> dense
            ? dense.Buffer.Span
            : output.ToArray();

        var bestPrimary = 0f;
        var bestButtocks = 0f;
        var bestCovered = 0f;
        var bestBodyContext = 0f;
        var bestArea = 0f;

        var wRowOffset = 2 * numAnchors;
        var hRowOffset = 3 * numAnchors;
        var minBoxPx = inputSize >= 640 ? 12f : 8f;
        var canvasArea = (float)(inputSize * inputSize);

        for (var a = 0; a < numAnchors; a++)
        {
            var bw = data[wRowOffset + a];
            var bh = data[hRowOffset + a];
            if (bw < minBoxPx || bh < minBoxPx) continue;

            for (var i = 0; i < PrimaryExplicitClasses.Length; i++)
            {
                var score = data[(NumBoxCoords + PrimaryExplicitClasses[i]) * numAnchors + a];
                if (score > bestPrimary)
                {
                    bestPrimary = score;
                    bestArea = Math.Clamp((bw * bh) / canvasArea, 0f, 1f);
                }
            }

            var bScore = data[(NumBoxCoords + ClassButtocksExposed) * numAnchors + a];
            if (bScore > bestButtocks)
            {
                bestButtocks = bScore;
                if (bScore > bestPrimary)
                    bestArea = Math.Clamp((bw * bh) / canvasArea, 0f, 1f);
            }

            for (var i = 0; i < SecondaryCoveredClasses.Length; i++)
            {
                var score = data[(NumBoxCoords + SecondaryCoveredClasses[i]) * numAnchors + a];
                if (score > bestCovered)
                    bestCovered = score;
            }

            for (var i = 0; i < BodyContextClasses.Length; i++)
            {
                var score = data[(NumBoxCoords + BodyContextClasses[i]) * numAnchors + a];
                if (score > bestBodyContext)
                    bestBodyContext = score;
            }
        }

        return new YoloScores(bestPrimary, bestButtocks, bestCovered, bestArea, bestBodyContext);
    }

    /// <summary>
    /// Evaluates a raw single-model YOLO output tensor directly (retained for deterministic unit tests).
    /// </summary>
    internal static PhotoSafetyResult EvaluateOnnxOutput(
        Tensor<float> output,
        PhotoSafetySensitivity sensitivity)
    {
        var scores = ExtractYoloScores(output, Model320Size);
        return FuseEnsembleScores(scores, det640: null, vit: null, sensitivity);
    }

    private static MagickImage DecodeImageFast(byte[] imageBytes, int targetSize)
    {
        var settings = new MagickReadSettings();
        if (imageBytes.Length >= 2 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8)
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{targetSize}x{targetSize}");

        return new MagickImage(imageBytes, settings);
    }

    private (InferenceSession? Session320, InferenceSession? Session640, InferenceSession? SessionCls) EnsureSessions()
    {
        if (_disposed) return (null, null, null);
        if (_sessionInitAttempted) return (_session320, _session640, _sessionCls);

        lock (_sessionLock)
        {
            if (_sessionInitAttempted || _disposed)
                return (_session320, _session640, _sessionCls);
            _sessionInitAttempted = true;

            if (_session320 is null)
            {
                var path320 = ResolveBundledModelPath(_explicitModelPath, "v320.onnx");
                if (path320 is not null)
                    (_session320, _input320Name) = TryLoadSession(path320, "images");
            }

            if (_session640 is null)
            {
                var path640 = ResolveEnsembleModelPath(Model640FileName);
                if (path640 is not null)
                    (_session640, _input640Name) = TryLoadSession(path640, "images", enableArena: false);
            }

            if (_sessionCls is null)
            {
                var pathCls = ResolveEnsembleModelPath(ModelClsFileName);
                if (pathCls is not null)
                    (_sessionCls, _inputClsName) = TryLoadSession(pathCls, "pixel_values", enableArena: false);
            }

            AppLog.Info(
                $"PhotoSafetyScanner: active models [v320={_session320 is not null}, v640m={_session640 is not null}, vcls224={_sessionCls is not null}]");
            return (_session320, _session640, _sessionCls);
        }
    }

    private static (InferenceSession? Session, string InputName) TryLoadSession(
        string modelPath,
        string fallbackInputName,
        bool enableArena = true)
    {
        try
        {
            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = 1,
                InterOpNumThreads = 1,
                EnableMemoryPattern = enableArena,
                EnableCpuMemArena = enableArena,
            };

            var session = new InferenceSession(modelPath, opts);
            var inputName = session.InputMetadata.Keys.FirstOrDefault() ?? fallbackInputName;
            return (session, inputName);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"PhotoSafetyScanner: failed to load {Path.GetFileName(modelPath)} ({ex.Message})");
            return (null, fallbackInputName);
        }
    }

    private static string? ResolveBundledModelPath(string? explicitPath, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "vision", fileName),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools", "vision", fileName),
            Path.Combine(GetUserModelsDirectory(), fileName),
        };

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            var devPath = Path.Combine(dir.FullName, "src", "IPAStudio.App", "tools", "vision", fileName);
            if (File.Exists(devPath)) return devPath;

            var toolsPath = Path.Combine(dir.FullName, "tools", "vision", fileName);
            if (File.Exists(toolsPath)) return toolsPath;
        }

        return null;
    }

    private static string? ResolveEnsembleModelPath(string fileName)
    {
        var userPath = Path.Combine(GetUserModelsDirectory(), fileName);
        if (File.Exists(userPath) && new FileInfo(userPath).Length > 10 * 1024 * 1024)
            return userPath;

        return ResolveBundledModelPath(null, fileName);
    }

    /// <summary>
    /// Retained heuristic fallback when no ONNX model is available, and for deterministic buffer tests.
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
            _session320?.Dispose();
            _session640?.Dispose();
            _sessionCls?.Dispose();
            _session320 = null;
            _session640 = null;
            _sessionCls = null;
        }
    }

    private sealed class WorkerTensorBuffers
    {
        public float[] Buf320 { get; } = new float[3 * Model320Size * Model320Size];
        public float[] Buf640 { get; } = new float[3 * Model640Size * Model640Size];
        public float[] BufCls { get; } = new float[3 * ModelClsSize * ModelClsSize];
    }
}
