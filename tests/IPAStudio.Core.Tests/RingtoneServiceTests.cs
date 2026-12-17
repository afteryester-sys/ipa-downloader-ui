namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using IPAStudio.Core.Services;

public static class RingtoneServiceTests
{
    public static void RunAll()
    {
        TestCreateAndParseRingtonesPlist();
        TestUpsertPreservesExistingAndRemovesCleanly();
        TestGenerateUniqueRingtoneFileName();
        TestFadeAndNormalizeSamples();
        Console.WriteLine("RingtoneServiceTests passed.");
    }

    private static void TestCreateAndParseRingtonesPlist()
    {
        var xml = RingtoneService.UpsertRingtoneInPlist(
            existingXml: null,
            fileName: "ABCD.m4r",
            displayName: "Ночной город",
            guid: "0123456789ABCDEF",
            pid: 987654321L,
            totalTimeMs: 24500L);

        var parsed = RingtoneService.ParseRingtonesPlist(xml);
        if (parsed.Count != 1)
            throw new Exception($"Expected 1 ringtone, got {parsed.Count}.");

        var rt = parsed[0];
        if (rt.FileName != "ABCD.m4r")
            throw new Exception($"Unexpected FileName: {rt.FileName}");
        if (rt.Name != "Ночной город")
            throw new Exception($"Unexpected Name: {rt.Name}");
        if (rt.Guid != "0123456789ABCDEF")
            throw new Exception($"Unexpected Guid: {rt.Guid}");
        if (rt.TotalTimeMs != 24500L)
            throw new Exception($"Unexpected TotalTimeMs: {rt.TotalTimeMs}");
        if (!xml.Contains("<key>Media Kind</key>", StringComparison.Ordinal) || !xml.Contains("<string>ringtone</string>", StringComparison.Ordinal))
            throw new Exception("Expected Media Kind = ringtone in Ringtones.plist.");

        var alertXml = RingtoneService.UpsertRingtoneInPlist(
            existingXml: xml,
            fileName: "EFGH.m4r",
            displayName: "Короткий сигнал",
            guid: "FEDCBA9876543210",
            pid: 123456789L,
            totalTimeMs: 3200L,
            isAlertTone: true);
        if (!alertXml.Contains("<string>tone</string>", StringComparison.Ordinal))
            throw new Exception("Expected Media Kind = tone for alert tone in Ringtones.plist.");
    }

    private static void TestUpsertPreservesExistingAndRemovesCleanly()
    {
        var xml1 = RingtoneService.UpsertRingtoneInPlist(null, "AAAA.m4r", "First", "1111", 100L, 12000L);
        var xml2 = RingtoneService.UpsertRingtoneInPlist(xml1, "BBBB.m4r", "Second", "2222", 200L, 28000L);

        var both = RingtoneService.ParseRingtonesPlist(xml2);
        if (both.Count != 2 || !both.Any(r => r.FileName == "AAAA.m4r") || !both.Any(r => r.FileName == "BBBB.m4r"))
            throw new Exception("Upsert did not preserve existing ringtone entry.");

        var afterRemove = RingtoneService.RemoveRingtoneFromPlist(xml2, "AAAA.m4r");
        var remaining = RingtoneService.ParseRingtonesPlist(afterRemove);
        if (remaining.Count != 1 || remaining[0].FileName != "BBBB.m4r")
            throw new Exception("RemoveRingtoneFromPlist failed to remove target while preserving sibling.");
    }

    private static void TestGenerateUniqueRingtoneFileName()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ABCD.m4r" };
        var generated = RingtoneService.GenerateUniqueRingtoneFileName(used);
        if (!generated.EndsWith(".m4r", StringComparison.Ordinal) || generated.Length != 8 || used.Contains(generated))
            throw new Exception($"Invalid generated ringtone filename: '{generated}'.");
    }

    private static void TestFadeAndNormalizeSamples()
    {
        // 4 seconds of constant 0.25 amplitude stereo signal at 1000 Hz
        const int sr = 1000;
        const int ch = 2;
        var samples = new float[sr * 4 * ch];
        Array.Fill(samples, 0.25f);

        RingtoneService.ApplyFadeAndNormalizeSamples(
            samples, sr, ch,
            fadeIn: true, fadeInSeconds: 1.0,
            fadeOut: true, fadeOutSeconds: 1.0,
            normalize: true);

        // First sample should be silenced by fade-in
        if (MathF.Abs(samples[0]) > 0.01f)
            throw new Exception($"Expected fade-in start near 0, got {samples[0]}.");

        // Middle sample should be normalized close to 0.94
        var mid = samples[(sr * 2) * ch];
        if (mid < 0.88f || mid > 0.99f)
            throw new Exception($"Expected normalized mid sample near 0.94, got {mid}.");

        // Last sample should be silenced by fade-out
        var last = samples[^1];
        if (MathF.Abs(last) > 0.02f)
            throw new Exception($"Expected fade-out end near 0, got {last}.");
    }
}
