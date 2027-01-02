using System.Text.Json;
using IPAStudio.Core.Services;

namespace IPAStudio.Core.Tests;

public static class AppearanceSettingsTests
{
    public static void RunAll()
    {
        TestDefaults();
        TestJsonRoundTrip();
        TestLegacyJsonBackwardCompatibility();
    }

    private static void TestDefaults()
    {
        var s = new AppSettings();
        Assert(s.Theme == "dark", $"Expected default Theme 'dark', got '{s.Theme}'.");
        Assert(s.Skin == "default", $"Expected default Skin 'default', got '{s.Skin}'.");
        Assert(s.SnowfallEnabled, "Expected SnowfallEnabled to default to true.");
        Console.WriteLine("  PASS: TestDefaults");
    }

    private static void TestJsonRoundTrip()
    {
        var original = new AppSettings
        {
            Theme = "light",
            Skin = "sakura",
            SnowfallEnabled = false,
        };

        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<AppSettings>(json)
            ?? throw new InvalidOperationException("Deserialized AppSettings was null.");

        Assert(restored.Theme == "light", $"Expected Theme 'light', got '{restored.Theme}'.");
        Assert(restored.Skin == "sakura", $"Expected Skin 'sakura', got '{restored.Skin}'.");
        Assert(!restored.SnowfallEnabled, "Expected SnowfallEnabled to remain false after round-trip.");
        Console.WriteLine("  PASS: TestJsonRoundTrip");
    }

    private static void TestLegacyJsonBackwardCompatibility()
    {
        const string legacyJson = """{"Language":"ru","Theme":"dark"}""";
        var restored = JsonSerializer.Deserialize<AppSettings>(legacyJson)
            ?? throw new InvalidOperationException("Deserialized legacy AppSettings was null.");

        Assert(restored.Skin == "default", $"Expected missing Skin to default to 'default', got '{restored.Skin}'.");
        Assert(restored.SnowfallEnabled, "Expected missing SnowfallEnabled to default to true.");
        Console.WriteLine("  PASS: TestLegacyJsonBackwardCompatibility");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
