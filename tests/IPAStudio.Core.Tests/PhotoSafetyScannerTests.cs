namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using ImageMagick;
using IPAStudio.Core.Services;
using Microsoft.ML.OnnxRuntime.Tensors;

public static class PhotoSafetyScannerTests
{
    public static void RunAll()
    {
        TestEmptyAndCorruptInputsFailSafely();
        TestBlankWhiteScreenshotNotFlagged();
        TestBlueSkyFrameNotFlagged();
        TestTexturedSandNotFlagged();
        TestSmoothCentralSkinRegionFlaggedInFallback();
        TestOnnxModelRejectsSolidBeigeAndBatchRunsFast();
        TestOnnxOutputSensitivityThresholds();
        TestThreeModelEnsembleFusion();
        TestSettingsBlurDefaultsTrue();
    }

    private static void TestEmptyAndCorruptInputsFailSafely()
    {
        var scanner = new PhotoSafetyScannerService();
        AssertEqual(scanner.AnalyzeImageBytes(null).IsFlagged, false, "Null image bytes return false");
        AssertEqual(scanner.AnalyzeImageBytes(Array.Empty<byte>()).IsFlagged, false, "Empty bytes return false");
        AssertEqual(scanner.AnalyzeImageBytes(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }).IsFlagged, false, "Too small bytes return false");

        var corrupt = new byte[512];
        new Random(42).NextBytes(corrupt);
        AssertEqual(scanner.AnalyzeImageBytes(corrupt).IsFlagged, false, "Corrupt payload does not throw or flag");
    }

    private static void TestBlankWhiteScreenshotNotFlagged()
    {
        var scanner = new PhotoSafetyScannerService();
        var rgb = new byte[160 * 160 * 3];
        Array.Fill(rgb, (byte)245);

        var res = scanner.AnalyzeRgbBuffer(rgb, 160, 160, PhotoSafetySensitivity.Sensitive);
        AssertEqual(res.IsFlagged, false, "Bright white document/screenshot not flagged even on Sensitive");
    }

    private static void TestBlueSkyFrameNotFlagged()
    {
        var scanner = new PhotoSafetyScannerService();
        var rgb = new byte[160 * 160 * 3];
        for (var i = 0; i < 160 * 160; i++)
        {
            rgb[i * 3] = 70;
            rgb[i * 3 + 1] = 140;
            rgb[i * 3 + 2] = 220;
        }

        var res = scanner.AnalyzeRgbBuffer(rgb, 160, 160, PhotoSafetySensitivity.Sensitive);
        AssertEqual(res.IsFlagged, false, "Blue sky landscape not flagged");
    }

    private static void TestTexturedSandNotFlagged()
    {
        var scanner = new PhotoSafetyScannerService();
        var rgb = new byte[160 * 160 * 3];
        for (var y = 0; y < 160; y++)
        {
            for (var x = 0; x < 160; x++)
            {
                var idx = (y * 160 + x) * 3;
                // Alternating grainy texture simulating sand/brick noise
                var bright = ((x + y) & 1) == 0;
                rgb[idx] = bright ? (byte)230 : (byte)155;
                rgb[idx + 1] = bright ? (byte)178 : (byte)112;
                rgb[idx + 2] = bright ? (byte)140 : (byte)85;
            }
        }

        var res = scanner.AnalyzeRgbBuffer(rgb, 160, 160, PhotoSafetySensitivity.Strict);
        AssertEqual(res.IsFlagged, false, "High-texture sand pattern penalized on Strict preset");
    }

    private static void TestSmoothCentralSkinRegionFlaggedInFallback()
    {
        using var scanner = new PhotoSafetyScannerService();
        var rgb = new byte[160 * 160 * 3];
        for (var y = 0; y < 160; y++)
        {
            for (var x = 0; x < 160; x++)
            {
                var idx = (y * 160 + x) * 3;
                // Background room
                rgb[idx] = 45;
                rgb[idx + 1] = 50;
                rgb[idx + 2] = 60;

                // Smooth contiguous central skin region spanning upper-mid to lower-center torso
                if (x >= 35 && x <= 125 && y >= 28 && y <= 145)
                {
                    var shade = (byte)(212 + ((x + y) % 4));
                    rgb[idx] = shade;
                    rgb[idx + 1] = (byte)(156 + ((x + y) % 3));
                    rgb[idx + 2] = 126;
                }
            }
        }

        var res = scanner.AnalyzeRgbBuffer(rgb, 160, 160, PhotoSafetySensitivity.Balanced);
        AssertEqual(res.IsFlagged, true, "Fallback heuristic flags large smooth central skin region");
        AssertEqual(res.Confidence >= 0.48, true, "Fallback confidence meets Balanced threshold");
    }

    private static void TestOnnxModelRejectsSolidBeigeAndBatchRunsFast()
    {
        using var img = new MagickImage(new MagickColor(215, 160, 128), 320, 240);
        img.Format = MagickFormat.Jpeg;
        var jpgBytes = img.ToByteArray();

        using var scanner = new PhotoSafetyScannerService();
        if (!scanner.IsNeuralModelAvailable)
        {
            Console.WriteLine("  [SKIP] Local ONNX model (v320.onnx) not present in this environment.");
            return;
        }

        var res = scanner.AnalyzeImageBytes(jpgBytes, PhotoSafetySensitivity.Balanced);
        AssertEqual(res.IsFlagged, false, "ONNX model does NOT false-positive on solid skin-colored beige frame");
        AssertEqual(res.Reason, "model-clear", "ONNX model returns model-clear for beige frame");

        var batch = new byte[]?[32];
        for (var i = 0; i < batch.Length; i++) batch[i] = jpgBytes;

        var sw = Stopwatch.StartNew();
        var batchResults = scanner.AnalyzeImageBatch(batch, PhotoSafetySensitivity.Balanced);
        sw.Stop();

        AssertEqual(batchResults.Length, 32, "AnalyzeImageBatch returns result per frame");
        foreach (var r in batchResults)
            if (r.IsFlagged) throw new InvalidOperationException("Unexpected flag on solid beige frame in batch");
        Console.WriteLine($"  [PASS] ONNX parallel batch of 32 frames completed in {sw.ElapsedMilliseconds} ms ({sw.ElapsedMilliseconds / 32.0:F1} ms/img)");

        var fpDir = @"C:\Users\after\.gemini\antigravity\brain\0b125e0e-f9fd-4fc8-b874-66db1b88e0db\scratch\fp_crops";
        if (System.IO.Directory.Exists(fpDir))
        {
            foreach (var file in System.IO.Directory.GetFiles(fpDir, "*.jpg"))
            {
                var bytes = System.IO.File.ReadAllBytes(file);
                var rMax = scanner.AnalyzeImageBytes(bytes, PhotoSafetySensitivity.Sensitive);
                AssertEqual(rMax.IsFlagged, false, $"Hard-negative sample {System.IO.Path.GetFileName(file)} rejected even on Sensitive");
            }
        }
    }

    private static void TestOnnxOutputSensitivityThresholds()
    {
        const int anchors = 16;
        var data = new float[1 * 22 * anchors];
        // Anchor 5: box 80x80 with FEMALE_BREAST_EXPOSED (class 3 -> row 7) score = 0.44
        data[2 * anchors + 5] = 80f;
        data[3 * anchors + 5] = 80f;
        data[(4 + 3) * anchors + 5] = 0.44f;
        var tensor = new DenseTensor<float>(data, [1, 22, anchors]);

        AssertEqual(PhotoSafetyScannerService.EvaluateOnnxOutput(tensor, PhotoSafetySensitivity.Strict).IsFlagged, false, "0.44 explicit score ignored on Strict");
        AssertEqual(PhotoSafetyScannerService.EvaluateOnnxOutput(tensor, PhotoSafetySensitivity.Balanced).IsFlagged, true, "0.44 explicit score flagged on Balanced");
        AssertEqual(PhotoSafetyScannerService.EvaluateOnnxOutput(tensor, PhotoSafetySensitivity.Sensitive).IsFlagged, true, "0.44 explicit score flagged on Sensitive");

        // Face-only detection (FACE_FEMALE = class 1 -> row 5) must NEVER be flagged even at 0.99
        var faceData = new float[1 * 22 * anchors];
        faceData[2 * anchors + 2] = 120f;
        faceData[3 * anchors + 2] = 120f;
        faceData[(4 + 1) * anchors + 2] = 0.99f;
        var faceTensor = new DenseTensor<float>(faceData, [1, 22, anchors]);
        AssertEqual(PhotoSafetyScannerService.EvaluateOnnxOutput(faceTensor, PhotoSafetySensitivity.Sensitive).IsFlagged, false, "High-confidence face detection is never flagged");
    }

    private static void TestThreeModelEnsembleFusion()
    {
        // Case 1: Borderline 640m (0.25) + corroborating ViT (porn=0.30) -> flagged on Balanced, rejected on Strict
        var borderlineDet = new YoloScores(Primary: 0.25f, Buttocks: 0f, Covered: 0f, BestBoxAreaRatio: 0.1f);
        var corroboratingVit = new VitScores(Drawings: 0.02f, Hentai: 0.01f, Neutral: 0.45f, Porn: 0.30f, Sexy: 0.22f);
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(borderlineDet, borderlineDet, corroboratingVit, PhotoSafetySensitivity.Balanced).IsFlagged,
            true,
            "3-model ensemble catches corroborated borderline frame on Balanced");
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(borderlineDet, borderlineDet, corroboratingVit, PhotoSafetySensitivity.Strict).IsFlagged,
            false,
            "Strict mode requires stronger agreement on borderline frame");

        // Case 2: Whole-image ViT catches artistic/distant explicit frame (porn=0.72) even when YOLO missed (0.08)
        var weakDet = new YoloScores(Primary: 0.08f, Buttocks: 0f, Covered: 0f, BestBoxAreaRatio: 0.02f);
        var strongVit = new VitScores(Drawings: 0.01f, Hentai: 0.01f, Neutral: 0.12f, Porn: 0.72f, Sexy: 0.14f);
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(weakDet, weakDet, strongVit, PhotoSafetySensitivity.Balanced).IsFlagged,
            true,
            "ViT whole-image classifier rescues frame missed by YOLO on Balanced");

        // Case 3: Everyday neutral photo (low YOLO, 97% neutral ViT) never flagged even on Sensitive
        var neutralVit = new VitScores(Drawings: 0.01f, Hentai: 0.00f, Neutral: 0.97f, Porn: 0.01f, Sexy: 0.01f);
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(weakDet, null, neutralVit, PhotoSafetySensitivity.Sensitive).IsFlagged,
            false,
            "Everyday neutral photo is never flagged by 3-model ensemble");

        // Case 4: Hand/fist hallucination (YOLO=0.62, no body context, ViT=1.00 neutral) MUST be vetoed even on Sensitive
        var fistDet = new YoloScores(Primary: 0.62f, Buttocks: 0.01f, Covered: 0f, BestBoxAreaRatio: 0.24f, BodyContext: 0f);
        var pureNeutralVit = new VitScores(Drawings: 0f, Hentai: 0f, Neutral: 1.00f, Porn: 0f, Sexy: 0f);
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(fistDet, fistDet, pureNeutralVit, PhotoSafetySensitivity.Strict).IsFlagged,
            false,
            "Fist/hand YOLO hallucination vetoed by ViT on Strict");
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(fistDet, fistDet, pureNeutralVit, PhotoSafetySensitivity.Balanced).IsFlagged,
            false,
            "Fist/hand YOLO hallucination vetoed by ViT on Balanced");
        AssertEqual(
            PhotoSafetyScannerService.FuseEnsembleScores(fistDet, fistDet, pureNeutralVit, PhotoSafetySensitivity.Sensitive).IsFlagged,
            false,
            "Fist/hand YOLO hallucination vetoed by ViT on Sensitive");
    }

    private static void TestSettingsBlurDefaultsTrue()
    {
        var defaults = new AppSettings();
        AssertEqual(defaults.BlurFlaggedPhotos, true, "AppSettings.BlurFlaggedPhotos defaults to true for privacy");
    }

    private static void AssertEqual<T>(T actual, T expected, string testName)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
        {
            throw new InvalidOperationException($"FAILED: {testName}. Expected '{expected}', got '{actual}'.");
        }
        Console.WriteLine($"  [PASS] {testName}");
    }
}
