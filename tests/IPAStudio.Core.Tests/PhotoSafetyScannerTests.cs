namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using ImageMagick;
using IPAStudio.Core.Services;

public static class PhotoSafetyScannerTests
{
    public static void RunAll()
    {
        TestEmptyAndCorruptInputsFailSafely();
        TestBlankWhiteScreenshotNotFlagged();
        TestBlueSkyFrameNotFlagged();
        TestTexturedSandNotFlagged();
        TestSmoothCentralSkinRegionFlagged();
        TestEncodedPngThroughMagickPipeline();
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

    private static void TestSmoothCentralSkinRegionFlagged()
    {
        var scanner = new PhotoSafetyScannerService();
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
        AssertEqual(res.IsFlagged, true, "Large smooth central skin region flagged on Balanced");
        AssertEqual(res.Confidence >= 0.48, true, "Confidence meets Balanced threshold");
    }

    private static void TestEncodedPngThroughMagickPipeline()
    {
        using var img = new MagickImage(new MagickColor(215, 160, 128), 320, 240);
        img.Format = MagickFormat.Png;
        var pngBytes = img.ToByteArray();

        var scanner = new PhotoSafetyScannerService();
        var res = scanner.AnalyzeImageBytes(pngBytes, PhotoSafetySensitivity.Balanced);
        AssertEqual(res.IsFlagged, true, "Magick.NET pipeline decodes PNG and flags full smooth skin frame");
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
