using System.Buffers.Binary;
using System.Text;
using IPAStudio.Core.Services;

namespace IPAStudio.Core.Tests;

public static class FairPlaySyncServiceTests
{
    public static void RunAll()
    {
        TestCrc16Xmodem();
        TestMakeAndParsePack();
        TestStep2BuildAndParse();
        TestStep3BuildAndParse();
        TestAtcPlistBuildersAndParsers();
        TestAccountFileParser();
        TestMobileProvisionParser();
        TestCustomAutoUpdateIdleDelay();
        TestAppleIdSignerHelpers();
    }

    private static void TestCrc16Xmodem()
    {
        var check = FairPlaySyncService.ComputeCrc16Xmodem(Encoding.ASCII.GetBytes("123456789"));
        AssertEqual(check, (ushort)0x31C3, "CRC-16/XMODEM standard test vector");
    }

    private static void TestMakeAndParsePack()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5, 0xAA, 0xBB };
        var packed = FairPlaySyncService.MakePack(payload, FairPlaySyncService.KindStep2Request);
        AssertEqual(packed.Length, 12 + payload.Length, "Pack length");
        AssertEqual(BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(0, 4)), FairPlaySyncService.PackMagic, "Pack magic");

        var (kind, _, unpacked, crcValid) = FairPlaySyncService.ParsePack(packed);
        AssertEqual(kind, FairPlaySyncService.KindStep2Request, "Pack kind roundtrip");
        AssertEqual(crcValid, true, "Pack CRC valid");
        AssertEqual(unpacked.SequenceEqual(payload), true, "Pack payload roundtrip");
    }

    private static void TestStep2BuildAndParse()
    {
        const string udid = "00008120-000E6C613650C01E";
        var region = FairPlaySyncService.BuildStep2Region(udid);
        AssertEqual(BinaryPrimitives.ReadUInt32LittleEndian(region.AsSpan(0, 4)), 24u, "step2 UDID length prefix");
        AssertEqual(Encoding.ASCII.GetString(region, 4, 24), "00008120000E6C613650C01E", "step2 UDID dashes removed");

        var grappa = Enumerable.Range(0, 84).Select(i => (byte)i).ToArray();
        var respRegion = new byte[8 + grappa.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(respRegion.AsSpan(0, 4), 0x12345678u);
        BinaryPrimitives.WriteUInt32LittleEndian(respRegion.AsSpan(4, 4), (uint)grappa.Length);
        grappa.CopyTo(respRegion, 8);

        var respPack = FairPlaySyncService.MakePack(respRegion, FairPlaySyncService.KindStep2Response);
        var (value, parsedGrappa) = FairPlaySyncService.ParseStep2Response(respPack);
        AssertEqual(value, 0x12345678u, "step2 response value");
        AssertEqual(parsedGrappa.SequenceEqual(grappa), true, "step2 response grappa");
    }

    private static void TestStep3BuildAndParse()
    {
        var cert = new byte[] { 0x30, 0x82, 0x01, 0x02 };
        var readyGrappa = new byte[] { 0x10, 0x20, 0x30 };
        var rq = new byte[] { 0xAA, 0xBB };
        var rqSig = new byte[] { 0xCC };

        var req = FairPlaySyncService.BuildStep3Region(358, 1004, 0x42, "00008120-000E6C613650C01E", cert, readyGrappa, rq, rqSig);
        AssertEqual(BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(0, 4)), 358u, "step3 deviceType");
        AssertEqual(BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4, 4)), 1004u, "step3 keyTypeSupport");
        AssertEqual(BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(8, 4)), 0x42u, "step3 step2Value");
        AssertEqual(BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(12, 4)), 12u, "step3 udid hex byte len");

        var rs = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var rsSig = new byte[] { 0x01, 0x02 };
        var numbers = Encoding.UTF8.GetBytes("1,2,3,4,5,7,10,14,19,32,36");

        var respRegion = new byte[4 + rs.Length + 4 + rsSig.Length + 4 + numbers.Length];
        var pos = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(respRegion.AsSpan(pos, 4), (uint)rs.Length); pos += 4;
        rs.CopyTo(respRegion, pos); pos += rs.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(respRegion.AsSpan(pos, 4), (uint)rsSig.Length); pos += 4;
        rsSig.CopyTo(respRegion, pos); pos += rsSig.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(respRegion.AsSpan(pos, 4), (uint)numbers.Length); pos += 4;
        numbers.CopyTo(respRegion, pos);

        var respPack = FairPlaySyncService.MakePack(respRegion, FairPlaySyncService.KindStep3Response);
        var (parsedRs, parsedSig, parsedNumbers) = FairPlaySyncService.ParseStep3Response(respPack);
        AssertEqual(parsedRs.SequenceEqual(rs), true, "step3 rs");
        AssertEqual(parsedSig.SequenceEqual(rsSig), true, "step3 rs.sig");
        AssertEqual(parsedNumbers, "1,2,3,4,5,7,10,14,19,32,36", "step3 auth numbers");
    }

    private static void TestAtcPlistBuildersAndParsers()
    {
        var grappa = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var reqXml = FairPlaySyncService.BuildRequestingSyncXml(grappa);
        AssertEqual(FairPlaySyncService.ExtractCommandFromPlistXml(reqXml), "RequestingSync", "RequestingSync Command");
        AssertEqual(reqXml.Contains("<string>Keybag</string>", StringComparison.Ordinal), true, "RequestingSync Keybag dataclass");

        var finXml = FairPlaySyncService.BuildFinishedSyncingMetadataXml();
        AssertEqual(FairPlaySyncService.ExtractCommandFromPlistXml(finXml), "FinishedSyncingMetadata", "FinishedSyncingMetadata Command");

        var b64 = Convert.ToBase64String(grappa);
        var readyXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>Command</key><string>ReadyForSync</string>
              <key>Params</key>
              <dict>
                <key>DeviceInfo</key>
                <dict>
                  <key>Grappa</key><data>{b64}</data>
                </dict>
              </dict>
            </dict>
            </plist>
            """;
        var extracted = FairPlaySyncService.ExtractGrappaFromReadyForSyncXml(readyXml);
        AssertEqual(extracted != null && extracted.SequenceEqual(grappa), true, "ReadyForSync DeviceInfo.Grappa extracted");
    }

    private static void TestAccountFileParser()
    {
        const string sample = """
            auth=1,2,3,4,5,7,10,14,19,32,36
            serial=XYZ
            udid=00008120-000E6C613650C01E
            """;
        AssertEqual(FairPlaySyncService.ParseAuthNumbersFromAccountFile(sample), "1,2,3,4,5,7,10,14,19,32,36", "3utools.acc auth parsed");
        AssertEqual(FairPlaySyncService.ParseAuthNumbersFromAccountFile(""), null, "empty 3utools.acc returns null");
    }

    private static void TestMobileProvisionParser()
    {
        var futureIso = DateTimeOffset.UtcNow.AddDays(300).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var sampleCms =
            "FAKE_CMS_HEADER_BYTES\0\x01\x02" +
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Name</key><string>My Dev Profile</string>
              <key>TeamName</key><string>After Team</string>
              <key>TeamIdentifier</key><array><string>ABCDE12345</string></array>
              <key>ExpirationDate</key><date>{futureIso}</date>
              <key>Entitlements</key>
              <dict>
                <key>application-identifier</key><string>ABCDE12345.com.after.myapp</string>
              </dict>
              <key>ProvisionedDevices</key>
              <array>
                <string>00008120-000E6C613650C01E</string>
              </array>
            </dict>
            </plist>
            """ +
            "\0\x03FAKE_SIGNATURE";

        var info = IpaSignerService.ParseMobileProvisionBytes(Encoding.UTF8.GetBytes(sampleCms));
        AssertEqual(info != null, true, "mobileprovision parsed from CMS wrapper");
        AssertEqual(info!.Name, "My Dev Profile", "mobileprovision Name");
        AssertEqual(info.TeamName, "After Team", "mobileprovision TeamName");
        AssertEqual(info.TeamIdentifier, "ABCDE12345", "mobileprovision TeamIdentifier");
        AssertEqual(info.ApplicationIdentifier, "ABCDE12345.com.after.myapp", "mobileprovision app-id");
        AssertEqual(info.IsExpired, false, "mobileprovision not expired");
        AssertEqual(info.SupportsUdid("00008120-000E6C613650C01E"), true, "mobileprovision matches registered UDID");
        AssertEqual(info.SupportsUdid("00000000-0000000000000000"), false, "mobileprovision rejects unknown UDID");
    }

    private static void TestCustomAutoUpdateIdleDelay()
    {
        var now = DateTimeOffset.UtcNow;
        var waiting = SmartAutoUpdatePolicy.Evaluate(
            autoInstallEnabled: true,
            updateReady: true,
            hasActiveWork: false,
            lastActivityUtc: now.AddMinutes(-4),
            nowUtc: now,
            idleThreshold: TimeSpan.FromMinutes(5));
        AssertEqual(waiting.State, AutoUpdateGateState.WaitingForIdle, "custom 5-min idle waits at 4 min");

        var ready = SmartAutoUpdatePolicy.Evaluate(
            autoInstallEnabled: true,
            updateReady: true,
            hasActiveWork: false,
            lastActivityUtc: now.AddMinutes(-5),
            nowUtc: now,
            idleThreshold: TimeSpan.FromMinutes(5));
        AssertEqual(ready.State, AutoUpdateGateState.ReadyToInstall, "custom 5-min idle triggers at 5 min");
    }

    private static void TestAppleIdSignerHelpers()
    {
        const string json1 = """{ "selected_account": "dev@example.com", "accounts": {} }""";
        AssertEqual(AppleIdSignerService.ParseSelectedAccountEmail(json1), "dev@example.com", "plumesign selected_account parsed");

        const string json2 = """{ "accounts": { "alt@example.com": {} } }""";
        AssertEqual(AppleIdSignerService.ParseSelectedAccountEmail(json2), "alt@example.com", "plumesign accounts object fallback parsed");

        AssertEqual(AppleIdSignerService.LooksLikeTwoFactorPrompt("Enter 6-digit verification code:"), true, "2FA prompt detected");
        AssertEqual(AppleIdSignerService.LooksLikeTwoFactorPrompt("Signed successfully!"), false, "Normal output not treated as 2FA");

        var msg503 = FairPlaySyncService.FormatFriendlyServerError(
            new System.Net.Http.HttpRequestException("Service Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable));
        AssertEqual(msg503.Contains("503", StringComparison.Ordinal), true, "Friendly 503 message includes status code");
        AssertEqual(msg503.Contains("3uTools", StringComparison.Ordinal), true, "Friendly 503 message blames 3uTools");

        const string valid409 = """{ "success": 0, "securityCode": { "code": "904993", "valid": true } }""";
        AssertEqual(IPAStudio.Core.Services.ICloud.ICloudService.IsVerificationCodeAccepted(System.Net.HttpStatusCode.Conflict, valid409), true, "iCloud 2FA 409 valid:true accepted");

        const string invalid409 = """{ "success": 0, "service_errors": [{ "code": "-21669", "message": "Incorrect verification code." }] }""";
        AssertEqual(IPAStudio.Core.Services.ICloud.ICloudService.IsVerificationCodeAccepted(System.Net.HttpStatusCode.Conflict, invalid409), false, "iCloud 2FA 409 with service_errors rejected");
        AssertEqual(IPAStudio.Core.Services.ICloud.ICloudService.IsVerificationCodeAccepted(System.Net.HttpStatusCode.BadRequest, valid409), false, "iCloud 2FA 400 rejected");
    }

    private static void AssertEqual<T>(T actual, T expected, string testName)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidOperationException($"Test failed: {testName}. Expected: {expected}, Actual: {actual}");
        Console.WriteLine($"  [PASS] {testName}");
    }
}
