using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Xml.Linq;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Tools;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.Plist;

namespace IPAStudio.Core.Services;

/// <summary>Live status reported during a 3uTools FairPlay (AirFair) sync.</summary>
public sealed record FairPlaySyncProgress(
    int StepIndex,
    int TotalSteps,
    double Percent,
    string StageTitle,
    string Detail = "");

/// <summary>Snapshot of a connected device's FairPlay / 3uTools authorization state.</summary>
public sealed record FairPlayDeviceStatus(
    bool IsAuthorized,
    string? AuthNumbers,
    uint? FairPlayDeviceType,
    uint? KeyTypeSupportVersion,
    int CertificateBytes,
    string? RawAccountFile,
    string? Error = null);

/// <summary>Final outcome of a FairPlay sync run.</summary>
public sealed record FairPlaySyncResult(
    bool Success,
    string? AuthNumbers = null,
    int ResponseBytes = 0,
    int SignatureBytes = 0,
    double ElapsedSeconds = 0,
    string? EndpointUsed = null,
    string? Error = null);

/// <summary>
/// Pure C# port of <c>khanhduytran0/3uFPSync</c>: performs 3uTools' AirFair / FairPlay keybag
/// sync against a connected iOS device over USB or Wi-Fi so that c1f2-signed (permasigned) IPAs
/// can be installed and launched without entering an Apple ID.
///
/// Zero Python dependency: uses <see cref="HttpClient"/>, <c>com.apple.atc</c> (little-endian
/// length-prefixed binary plist framing), <c>com.apple.afc</c>, and <c>com.apple.mobile.iTunes</c>.
/// </summary>
public sealed class FairPlaySyncService
{
    public const uint PackMagic = 0x35467891u;
    public const ushort KindStep2Request = 0x64D2;
    public const ushort KindStep2Response = 0x64CB;
    public const ushort KindStep3Request = 0x64CC;
    public const ushort KindStep3Response = 0x64CD;
    public const ushort KindErrorMessage = 0x64CF;
    public const ushort KindErrorCode = 0x64C9;

    public const string PrimaryEndpoint = "https://a2-s.3u.com?pc_vs=9.01.010";
    public const string FallbackEndpoint = "https://a1-s.3u.com?pc_vs=9.01.010";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private const string AfcRqPath = "/AirFair/sync/afsync.rq";
    private const string AfcRqSigPath = "/AirFair/sync/afsync.rq.sig";
    private const string AfcRsPath = "/AirFair/sync/afsync.rs";
    private const string AfcRsSigPath = "/AirFair/sync/afsync.rs.sig";
    private const string AfcAccountFilePath = "/iTunes_Control/iTunes/3utools.acc";

    /// <summary>CRC-16/XMODEM (poly 0x1021, init 0x0000), matching Python <c>binascii.crc_hqx(data, 0)</c>.</summary>
    public static ushort ComputeCrc16Xmodem(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                if ((crc & 0x8000) != 0)
                    crc = (ushort)((crc << 1) ^ 0x1021);
                else
                    crc <<= 1;
            }
        }
        return crc;
    }

    /// <summary>Builds a 12-byte PackType header (LE magic, kind, CRC16, len) + payload.</summary>
    public static byte[] MakePack(ReadOnlySpan<byte> region, ushort kind)
    {
        var crc = ComputeCrc16Xmodem(region);
        var buf = new byte[12 + region.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), PackMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), kind);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)region.Length);
        region.CopyTo(buf.AsSpan(12));
        return buf;
    }

    /// <summary>Parses a PackType packet and verifies magic and length.</summary>
    public static (ushort Kind, ushort Crc, byte[] Payload, bool CrcValid) ParsePack(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            throw new InvalidDataException($"PackType too short: {data.Length} bytes");

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        if (magic != PackMagic)
            throw new InvalidDataException($"Bad PackType magic: 0x{magic:X8}");

        var kind = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        var crc = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));

        if (data.Length < 12L + length)
            throw new InvalidDataException($"Truncated PackType: expected {length} payload bytes, have {data.Length - 12}");

        var payload = data.Slice(12, (int)length).ToArray();
        var calc = ComputeCrc16Xmodem(payload);
        return (kind, crc, payload, calc == crc);
    }

    /// <summary>Builds the step-2 payload: <c>u32(len) + ASCII(udidWithoutDashes)</c>.</summary>
    public static byte[] BuildStep2Region(string udid)
    {
        var clean = udid.Replace("-", string.Empty, StringComparison.Ordinal).Trim();
        var ascii = Encoding.ASCII.GetBytes(clean);
        var region = new byte[4 + ascii.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan(0, 4), (uint)ascii.Length);
        ascii.CopyTo(region.AsSpan(4));
        return region;
    }

    /// <summary>Parses a step-2 response pack into (step2Value, grappaBytes).</summary>
    public static (uint Value, byte[] Grappa) ParseStep2Response(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 6 &&
            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4)) == PackMagic &&
            data[4] == 0xC9)
        {
            throw new InvalidOperationException($"Сервер 3uTools отклонил запрос (код 0x{data[5]:X2}).");
        }

        var (kind, _, payload, crcValid) = ParsePack(data);
        if (!crcValid)
            AppLog.Warn("FairPlaySync: step2 response CRC16 mismatch");

        if (kind == KindErrorMessage)
            throw new InvalidOperationException(DecodeLengthPrefixedString(payload));

        if (kind != KindStep2Response)
            throw new InvalidOperationException($"Неожиданный ответ step2: 0x{kind:X4}");

        if (payload.Length < 8)
            throw new InvalidDataException("Ответ step2 слишком короткий.");

        var value = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
        var grappaLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4, 4));
        if (payload.Length < 8L + grappaLen)
            throw new InvalidDataException($"Усечённый Grappa в step2 ({payload.Length - 8} из {grappaLen}).");

        var grappa = payload.AsSpan(8, (int)grappaLen).ToArray();
        return (value, grappa);
    }

    /// <summary>Builds the step-3 binary payload.</summary>
    public static byte[] BuildStep3Region(
        uint deviceType,
        uint keyTypeSupport,
        uint step2Value,
        string udidNoDashHex,
        ReadOnlySpan<byte> cert,
        ReadOnlySpan<byte> readyGrappa,
        ReadOnlySpan<byte> rq,
        ReadOnlySpan<byte> rqSig)
    {
        var udidBytes = Convert.FromHexString(udidNoDashHex.Replace("-", string.Empty, StringComparison.Ordinal).Trim());
        var total = 16 + 4 + udidBytes.Length + 4 + cert.Length + 4 + readyGrappa.Length + 4 + rq.Length + 4 + rqSig.Length;
        var buf = new byte[total];
        var pos = 0;

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), deviceType); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), keyTypeSupport); pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), step2Value); pos += 4;
        WriteBlob(buf, ref pos, udidBytes);
        WriteBlob(buf, ref pos, cert);
        WriteBlob(buf, ref pos, readyGrappa);
        WriteBlob(buf, ref pos, rq);
        WriteBlob(buf, ref pos, rqSig);
        return buf;
    }

    private static void WriteBlob(byte[] dest, ref int pos, ReadOnlySpan<byte> blob)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest.AsSpan(pos, 4), (uint)blob.Length);
        pos += 4;
        blob.CopyTo(dest.AsSpan(pos, blob.Length));
        pos += blob.Length;
    }

    /// <summary>Parses a step-3 response pack into (afsync.rs, afsync.rs.sig, numbers).</summary>
    public static (byte[] Rs, byte[] RsSig, string Numbers) ParseStep3Response(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 6 &&
            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4)) == PackMagic &&
            data[4] == 0xC9)
        {
            throw new InvalidOperationException($"Сервер 3uTools вернул ошибку на этапе step3 (код 0x{data[5]:X2}).");
        }

        var (kind, _, region, crcValid) = ParsePack(data);
        if (!crcValid)
            AppLog.Warn("FairPlaySync: step3 response CRC16 mismatch");

        if (kind == KindErrorMessage)
            throw new InvalidOperationException($"Ошибка сервера 3uTools: {DecodeLengthPrefixedString(region)}");

        if (kind == KindErrorCode)
        {
            var code = region.Length > 1 ? region[1] : (byte)0;
            throw new InvalidOperationException($"Сервер 3uTools вернул код ошибки 0x{code:X2}.");
        }

        if (kind != KindStep3Response)
            throw new InvalidOperationException($"Неожиданный ответ step3: 0x{kind:X4}");

        var pos = 0;
        var rs = ReadBlob(region, ref pos, "afsync.rs");
        var rsSig = ReadBlob(region, ref pos, "afsync.rs.sig");
        var numBytes = ReadBlob(region, ref pos, "numbers");
        var numbers = Encoding.UTF8.GetString(numBytes).Trim();
        return (rs, rsSig, numbers);
    }

    private static byte[] ReadBlob(byte[] region, ref int pos, string label)
    {
        if (pos + 4 > region.Length)
            throw new InvalidDataException($"Усечённый заголовок {label} в ответе step3.");
        var len = BinaryPrimitives.ReadUInt32LittleEndian(region.AsSpan(pos, 4));
        pos += 4;
        if (pos + (long)len > region.Length)
            throw new InvalidDataException($"Усечённые данные {label} в ответе step3.");
        var result = region.AsSpan(pos, (int)len).ToArray();
        pos += (int)len;
        return result;
    }

    private static string DecodeLengthPrefixedString(byte[] payload)
    {
        if (payload.Length >= 4)
        {
            var n = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
            if (n > 0 && 4 + n <= payload.Length)
                return Encoding.UTF8.GetString(payload, 4, n);
        }
        return Encoding.UTF8.GetString(payload);
    }

    /// <summary>Builds the XML plist for ATC <c>RequestingSync</c> (Keybag-only).</summary>
    public static string BuildRequestingSyncXml(ReadOnlySpan<byte> grappa)
    {
        var grappaB64 = Convert.ToBase64String(grappa);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Command</key><string>RequestingSync</string>
              <key>Session</key><integer>1</integer>
              <key>Params</key>
              <dict>
                <key>HostInfo</key>
                <dict>
                  <key>SyncHostName</key><string>pc</string>
                  <key>SyncedDataclasses</key><array/>
                  <key>Version</key><string>12.6.0.100</string>
                  <key>Grappa</key><data>{SecurityElement.Escape(grappaB64)}</data>
                  <key>LibraryID</key><string>5AC547BA5322B210</string>
                </dict>
                <key>Dataclasses</key>
                <array><string>Keybag</string></array>
                <key>DataclassAnchors</key><dict/>
              </dict>
            </dict>
            </plist>
            """;
    }

    /// <summary>Builds the XML plist for ATC <c>FinishedSyncingMetadata</c>.</summary>
    public static string BuildFinishedSyncingMetadataXml()
        => """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Command</key><string>FinishedSyncingMetadata</string>
              <key>Session</key><integer>1</integer>
              <key>Params</key>
              <dict>
                <key>SyncTypes</key>
                <dict>
                  <key>VoiceMemo</key><integer>1</integer>
                  <key>Ringtone</key><integer>1</integer>
                  <key>Media</key><integer>1</integer>
                </dict>
                <key>DataclassAnchors</key>
                <dict>
                  <key>Data</key><string>0</string>
                  <key>Book</key><string>0</string>
                  <key>Media</key><string>0</string>
                </dict>
              </dict>
            </dict>
            </plist>
            """;

    /// <summary>Extracts the top-level <c>Command</c> string from an ATC plist XML message.</summary>
    public static string? ExtractCommandFromPlistXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml);
            var rootDict = doc.Root?.Element("dict");
            return rootDict != null ? ReadDictString(rootDict, "Command") : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Extracts <c>Params.DeviceInfo.Grappa</c> bytes from a <c>ReadyForSync</c> plist XML message.</summary>
    public static byte[]? ExtractGrappaFromReadyForSyncXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml);
            var rootDict = doc.Root?.Element("dict");
            if (rootDict == null) return null;
            var paramsDict = ReadDictElement(rootDict, "Params", "dict");
            var infoDict = paramsDict != null ? ReadDictElement(paramsDict, "DeviceInfo", "dict") : null;
            var grappaEl = infoDict != null ? ReadDictElement(infoDict, "Grappa", "data") : null;
            if (grappaEl == null) return null;
            var cleaned = grappaEl.Value.Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace("\t", "");
            return string.IsNullOrEmpty(cleaned) ? null : Convert.FromBase64String(cleaned);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Extracts the auth list (e.g. <c>1,2,3,4,...</c>) from <c>3utools.acc</c> contents.</summary>
    public static string? ParseAuthNumbersFromAccountFile(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        foreach (var line in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("auth=", StringComparison.OrdinalIgnoreCase))
            {
                var val = trimmed[5..].Trim();
                return string.IsNullOrEmpty(val) ? null : val;
            }
        }
        return null;
    }

    /// <summary>
    /// Reads the device's FairPlay parameters and checks whether <c>/iTunes_Control/iTunes/3utools.acc</c>
    /// is already present. Safe, read-only, works over USB and Wi-Fi.
    /// </summary>
    public Task<FairPlayDeviceStatus> ReadDeviceStatusAsync(string udid, CancellationToken ct = default)
        => Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(udid))
                return new FairPlayDeviceStatus(false, null, null, null, 0, null, "Устройство не выбрано.");

            try
            {
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;
                if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                    return new FairPlayDeviceStatus(false, null, null, null, 0, null, "Не удалось подключиться к устройству.");

                using (device)
                {
                    ct.ThrowIfCancellationRequested();
                    uint? deviceType = null;
                    uint? keyTypeSupport = null;
                    var certBytes = 0;

                    if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio")
                        == LockdownError.Success && !lockdown.IsInvalid)
                    {
                        using (lockdown)
                        {
                            deviceType = ReadLockdownUInt(api, lockdown, "com.apple.mobile.iTunes", "FairPlayDeviceType");
                            keyTypeSupport = ReadLockdownUInt(api, lockdown, "com.apple.mobile.iTunes", "KeyTypeSupportVersion");
                            var cert = ReadLockdownData(api, lockdown, "com.apple.mobile.iTunes", "FairPlayCertificate");
                            certBytes = cert?.Length ?? 0;
                        }
                    }

                    string? rawAcc = null;
                    string? authNumbers = null;
                    var authorized = false;

                    ct.ThrowIfCancellationRequested();
                    if (api.Afc.afc_client_start_service(device, out var afc, "IPAStudio") == AfcError.Success && !afc.IsInvalid)
                    {
                        using (afc)
                        {
                            var accBytes = TryReadAfcFile(api.Afc, afc, AfcAccountFilePath);
                            if (accBytes is { Length: > 0 })
                            {
                                rawAcc = Encoding.UTF8.GetString(accBytes).Trim();
                                authNumbers = ParseAuthNumbersFromAccountFile(rawAcc);
                                authorized = true;
                            }
                        }
                    }

                    return new FairPlayDeviceStatus(
                        authorized, authNumbers, deviceType, keyTypeSupport, certBytes, rawAcc);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn($"FairPlaySync: ReadDeviceStatus failed: {ex.Message}");
                return new FairPlayDeviceStatus(false, null, null, null, 0, null, ex.Message);
            }
        }, ct);

    /// <summary>
    /// Executes the full 6-step FairPlay keybag sync against <paramref name="udid"/>.
    /// </summary>
    public async Task<FairPlaySyncResult> SyncAsync(
        string udid,
        IProgress<FairPlaySyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(udid))
            return new FairPlaySyncResult(false, Error: "Устройство не выбрано.");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cleanUdid = udid.Replace("-", string.Empty, StringComparison.Ordinal).Trim();

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        http.DefaultRequestHeaders.ExpectContinue = false;

        try
        {
            // Step 1: HTTP step-2 request to 3uTools server (with automatic fallback a2 -> a1)
            progress?.Report(new FairPlaySyncProgress(1, 6, 12, "Запрос токена у сервера 3uTools…", "step2 (0x64D2)"));
            var (endpoint, step2Value, grappa) = await ExecuteStep2Async(http, cleanUdid, ct).ConfigureAwait(false);
            AppLog.Info($"FairPlaySync: step2 OK via {endpoint} (value=0x{step2Value:X}, grappa={grappa.Length}B)");

            // Steps 2–6 run on a background thread with deterministic native handle cleanup
            return await Task.Run(async () =>
            {
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;

                if (api.iDevice.idevice_new_with_options(out var device, udid, DeviceTransport.LookupOptions(udid))
                    != iDeviceError.Success || device.IsInvalid)
                {
                    return new FairPlaySyncResult(false, EndpointUsed: endpoint, Error: "Не удалось открыть устройство. Проверьте кабель / Wi-Fi и разблокируйте экран.");
                }

                using (device)
                {
                    if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio")
                        != LockdownError.Success || lockdown.IsInvalid)
                    {
                        return new FairPlaySyncResult(false, EndpointUsed: endpoint, Error: "Не удалось выполнить handshake с lockdownd. Подтвердите «Доверять» на iPhone.");
                    }

                    using (lockdown)
                    {
                        // Step 2: Read FairPlay hardware attributes from lockdownd
                        progress?.Report(new FairPlaySyncProgress(2, 6, 28, "Чтение параметров FairPlay с устройства…", "com.apple.mobile.iTunes"));
                        var deviceType = ReadLockdownUInt(api, lockdown, "com.apple.mobile.iTunes", "FairPlayDeviceType")
                                         ?? throw new InvalidOperationException("Не удалось прочитать FairPlayDeviceType.");
                        var keyTypeSupport = ReadLockdownUInt(api, lockdown, "com.apple.mobile.iTunes", "KeyTypeSupportVersion")
                                             ?? throw new InvalidOperationException("Не удалось прочитать KeyTypeSupportVersion.");
                        var cert = ReadLockdownData(api, lockdown, "com.apple.mobile.iTunes", "FairPlayCertificate")
                                   ?? throw new InvalidOperationException("Не удалось прочитать FairPlayCertificate.");
                        AppLog.Info($"FairPlaySync: deviceType={deviceType}, keyTypeSupport={keyTypeSupport}, cert={cert.Length}B");

                        // Step 3: Open com.apple.atc and send RequestingSync (Keybag)
                        progress?.Report(new FairPlaySyncProgress(3, 6, 44, "Запуск AirTraffic Control (Keybag)…", "com.apple.atc"));
                        if (api.Lockdown.lockdownd_start_service(lockdown, "com.apple.atc", out var atcService)
                            != LockdownError.Success || atcService.IsInvalid)
                        {
                            throw new InvalidOperationException("Не удалось запустить сервис com.apple.atc на устройстве.");
                        }

                        using (atcService)
                        {
                            var port = atcService.DangerousGetPort();
                            var ssl = atcService.DangerousGetSslEnabled() != 0;

                            if (api.iDevice.idevice_connect(device, port, out var atcConn) != iDeviceError.Success || atcConn.IsInvalid)
                                throw new InvalidOperationException($"Не удалось подключиться к com.apple.atc (порт {port}).");

                            using (atcConn)
                            {
                                if (ssl)
                                {
                                    api.iDevice.idevice_connection_enable_ssl(atcConn).ThrowOnError();
                                }

                                // Wait for SyncAllowed
                                for (var i = 0; i < 10; i++)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    var xml = ReceiveAtcPlistXml(api, atcConn, 5000);
                                    if (xml == null) break;
                                    var cmd = ExtractCommandFromPlistXml(xml);
                                    AppLog.Debug(() => $"FairPlaySync: ATC startup[{i}] = {cmd}");
                                    if (string.Equals(cmd, "SyncAllowed", StringComparison.OrdinalIgnoreCase))
                                        break;
                                }

                                // Send RequestingSync
                                SendAtcPlistXml(api, atcConn, BuildRequestingSyncXml(grappa));
                                AppLog.Info("FairPlaySync: sent RequestingSync (Keybag)");

                                // Wait for ReadyForSync
                                byte[]? readyGrappa = null;
                                for (var i = 0; i < 12; i++)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    var xml = ReceiveAtcPlistXml(api, atcConn, 5000);
                                    if (xml == null) break;
                                    var cmd = ExtractCommandFromPlistXml(xml);
                                    AppLog.Debug(() => $"FairPlaySync: ATC reply[{i}] = {cmd}");
                                    if (string.Equals(cmd, "ReadyForSync", StringComparison.OrdinalIgnoreCase))
                                    {
                                        readyGrappa = ExtractGrappaFromReadyForSyncXml(xml);
                                        break;
                                    }
                                    if (string.Equals(cmd, "SyncFailed", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(cmd, "SyncFinished", StringComparison.OrdinalIgnoreCase))
                                    {
                                        throw new InvalidOperationException($"iPhone прервал синхронизацию: {cmd}");
                                    }
                                }

                                if (readyGrappa is not { Length: > 0 })
                                    throw new InvalidOperationException("Устройство не вернуло DeviceInfo.Grappa в ответе ReadyForSync.");

                                // Step 4: While ATC stays open, read afsync.rq & .sig via AFC
                                progress?.Report(new FairPlaySyncProgress(4, 6, 62, "Чтение запроса AirFair с iPhone…", AfcRqPath));
                                byte[] rq;
                                byte[] rqSig;
                                if (api.Afc.afc_client_start_service(device, out var afc, "IPAStudio")
                                    != AfcError.Success || afc.IsInvalid)
                                {
                                    throw new InvalidOperationException("Не удалось открыть AFC для чтения afsync.rq.");
                                }

                                using (afc)
                                {
                                    rq = ReadAfcFileOrThrow(api.Afc, afc, AfcRqPath);
                                    rqSig = ReadAfcFileOrThrow(api.Afc, afc, AfcRqSigPath);
                                    AppLog.Info($"FairPlaySync: read rq={rq.Length}B, rq.sig={rqSig.Length}B");

                                    // Step 5: Exchange step-3 pack with 3uTools server
                                    progress?.Report(new FairPlaySyncProgress(5, 6, 78, "Получение FairPlay-ключей с сервера…", "step3 (0x64CC)"));
                                    var step3Region = BuildStep3Region(deviceType, keyTypeSupport, step2Value, cleanUdid, cert, readyGrappa, rq, rqSig);
                                    var step3RespBytes = await PostPackAsync(http, endpoint, step3Region, KindStep3Request, ct).ConfigureAwait(false);
                                    var (rs, rsSig, numbers) = ParseStep3Response(step3RespBytes);
                                    AppLog.Info($"FairPlaySync: step3 OK (rs={rs.Length}B, sig={rsSig.Length}B, numbers={numbers})");

                                    // Write afsync.rs + .sig back to the device
                                    WriteAfcFileOrThrow(api.Afc, afc, AfcRsPath, rs);
                                    WriteAfcFileOrThrow(api.Afc, afc, AfcRsSigPath, rsSig);
                                    AppLog.Info("FairPlaySync: wrote afsync.rs and afsync.rs.sig via AFC");

                                    // Step 6: Finish ATC sync
                                    progress?.Report(new FairPlaySyncProgress(6, 6, 94, "Применение ключей в FairPlay keybag…", "FinishedSyncingMetadata"));
                                    SendAtcPlistXml(api, atcConn, BuildFinishedSyncingMetadataXml());

                                    for (var i = 0; i < 5; i++)
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        var xml = ReceiveAtcPlistXml(api, atcConn, 3000);
                                        if (xml == null) break;
                                        var cmd = ExtractCommandFromPlistXml(xml);
                                        AppLog.Debug(() => $"FairPlaySync: ATC after_finished[{i}] = {cmd}");
                                        if (string.Equals(cmd, "SyncFinished", StringComparison.OrdinalIgnoreCase))
                                            break;
                                    }

                                    sw.Stop();
                                    progress?.Report(new FairPlaySyncProgress(6, 6, 100, "Готово! Устройство авторизовано", $"Завершено за {sw.Elapsed.TotalSeconds:0.0} с"));
                                    return new FairPlaySyncResult(
                                        Success: true,
                                        AuthNumbers: numbers,
                                        ResponseBytes: rs.Length,
                                        SignatureBytes: rsSig.Length,
                                        ElapsedSeconds: sw.Elapsed.TotalSeconds,
                                        EndpointUsed: endpoint);
                                }
                            }
                        }
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new FairPlaySyncResult(false, ElapsedSeconds: sw.Elapsed.TotalSeconds, Error: "Операция отменена пользователем.");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"FairPlaySync failed: {ex.Message}");
            return new FairPlaySyncResult(false, ElapsedSeconds: sw.Elapsed.TotalSeconds, Error: ex.Message);
        }
    }

    private static async Task<(string Endpoint, uint Value, byte[] Grappa)> ExecuteStep2Async(
        HttpClient http, string cleanUdid, CancellationToken ct)
    {
        var region = BuildStep2Region(cleanUdid);
        Exception? lastErr = null;
        foreach (var endpoint in new[] { PrimaryEndpoint, FallbackEndpoint })
        {
            try
            {
                var resp = await PostPackAsync(http, endpoint, region, KindStep2Request, ct).ConfigureAwait(false);
                var (val, grappa) = ParseStep2Response(resp);
                return (endpoint, val, grappa);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastErr = ex;
                AppLog.Warn($"FairPlaySync: step2 via {endpoint} failed: {ex.Message}");
            }
        }
        throw new InvalidOperationException(FormatFriendlyServerError(lastErr));
    }

    /// <summary>Converts raw HTTP / network failures from 3uTools endpoints into clear Russian guidance.</summary>
    public static string FormatFriendlyServerError(Exception? ex)
    {
        if (ex is null)
            return "Серверы 3uTools сейчас недоступны. Попробуйте позже.";

        var msg = ex.Message ?? "";
        if (ex is HttpRequestException hre && hre.StatusCode is { } code)
        {
            if ((int)code is 502 or 503 or 504)
                return $"Серверы 3uTools (a1-s / a2-s.3u.com) сейчас перегружены или недоступны (HTTP {(int)code}). Это сбой на стороне 3uTools — попробуйте позже или используйте вкладку «Подпись IPA».";
            return $"Сервер 3uTools вернул ошибку HTTP {(int)code}. Попробуйте позже.";
        }

        if (ex is TaskCanceledException || msg.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "Серверы 3uTools не ответили (таймаут). Попробуйте позже или проверьте VPN / подключение.";

        if (msg.Contains("503", StringComparison.Ordinal) ||
            msg.Contains("504", StringComparison.Ordinal) ||
            msg.Contains("502", StringComparison.Ordinal))
            return "Серверы 3uTools (a1-s / a2-s.3u.com) сейчас перегружены или недоступны. Попробуйте позже или используйте вкладку «Подпись IPA».";

        return $"Не удалось связаться с сервером 3uTools: {msg}";
    }

    private static async Task<byte[]> PostPackAsync(
        HttpClient http, string url, byte[] region, ushort kind, CancellationToken ct)
    {
        var body = MakePack(region, kind);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        using var response = await http.PostAsync(url, content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private static void SendAtcPlistXml(ILibiMobileDevice api, iDeviceConnectionHandle conn, string xml)
    {
        var xmlBytes = Encoding.UTF8.GetBytes(xml);
        api.Plist.plist_from_xml(xml, (uint)xmlBytes.Length, out var handle);
        if (handle.IsInvalid)
            throw new InvalidOperationException("Не удалось сформировать plist для com.apple.atc.");

        using (handle)
        {
            var ptr = IntPtr.Zero;
            uint binLen = 0;
            try
            {
                PlistNativeMethods.plist_to_bin(handle, out ptr, ref binLen);
                if (ptr == IntPtr.Zero || binLen == 0)
                    throw new InvalidOperationException("plist_to_bin вернул пустой буфер.");

                var frame = new byte[4 + binLen];
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), binLen);
                Marshal.Copy(ptr, frame, 4, (int)binLen);

                uint sent = 0;
                while (sent < frame.Length)
                {
                    var slice = sent == 0 ? frame : frame[(int)sent..];
                    uint chunkSent = 0;
                    api.iDevice.idevice_connection_send(conn, slice, (uint)slice.Length, ref chunkSent).ThrowOnError();
                    if (chunkSent == 0) throw new IOException("com.apple.atc closed during send.");
                    sent += chunkSent;
                }
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                    PlistNativeMethods.plist_to_bin_free(ptr);
            }
        }
    }

    private static string? ReceiveAtcPlistXml(ILibiMobileDevice api, iDeviceConnectionHandle conn, uint timeoutMs)
    {
        var lenBuf = ReadExact(api, conn, 4, timeoutMs);
        if (lenBuf == null) return null;

        var msgLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (msgLen == 0 || msgLen > 16 * 1024 * 1024)
            throw new InvalidDataException($"Invalid ATC frame length: {msgLen}");

        var payload = ReadExact(api, conn, (int)msgLen, timeoutMs)
                      ?? throw new IOException("Unexpected EOF while reading ATC plist payload.");

        var payloadStr = Encoding.Latin1.GetString(payload);
        api.Plist.plist_from_bin(payloadStr, (uint)payload.Length, out var handle);
        if (handle.IsInvalid) return null;

        using (handle)
        {
            var ptr = IntPtr.Zero;
            uint xmlLen = 0;
            try
            {
                PlistNativeMethods.plist_to_xml(handle, out ptr, ref xmlLen);
                if (ptr == IntPtr.Zero || xmlLen == 0) return null;
                var bytes = new byte[xmlLen];
                Marshal.Copy(ptr, bytes, 0, (int)xmlLen);
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                    PlistNativeMethods.plist_to_xml_free(ptr);
            }
        }
    }

    private static byte[]? ReadExact(ILibiMobileDevice api, iDeviceConnectionHandle conn, int count, uint timeoutMs)
    {
        var buf = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var need = (uint)(count - offset);
            var chunk = offset == 0 ? buf : new byte[need];
            uint received = 0;
            var err = api.iDevice.idevice_connection_receive_timeout(conn, chunk, need, ref received, timeoutMs);
            if (err == iDeviceError.Timeout)
                return offset == 0 ? null : throw new TimeoutException("ATC receive timed out mid-frame.");
            if (err != iDeviceError.Success)
                return offset == 0 ? null : throw new IOException($"ATC receive error: {err}");
            if (received == 0)
                return offset == 0 ? null : throw new IOException("ATC connection closed mid-frame.");
            if (offset > 0)
                Buffer.BlockCopy(chunk, 0, buf, offset, (int)received);
            offset += (int)received;
        }
        return buf;
    }

    private static uint? ReadLockdownUInt(ILibiMobileDevice api, LockdownClientHandle lockdown, string domain, string key)
    {
        if (api.Lockdown.lockdownd_get_value(lockdown, domain, key, out var node) != LockdownError.Success || node.IsInvalid)
            return null;
        using (node)
        {
            ulong val = 0;
            api.Plist.plist_get_uint_val(node, ref val);
            return (uint)val;
        }
    }

    private static byte[]? ReadLockdownData(ILibiMobileDevice api, LockdownClientHandle lockdown, string domain, string key)
    {
        if (api.Lockdown.lockdownd_get_value(lockdown, domain, key, out var node) != LockdownError.Success || node.IsInvalid)
            return null;
        using (node)
        {
            var ptr = IntPtr.Zero;
            uint xmlLen = 0;
            try
            {
                PlistNativeMethods.plist_to_xml(node, out ptr, ref xmlLen);
                if (ptr == IntPtr.Zero || xmlLen == 0) return null;
                var xmlBytes = new byte[xmlLen];
                Marshal.Copy(ptr, xmlBytes, 0, (int)xmlLen);
                var doc = XDocument.Parse(Encoding.UTF8.GetString(xmlBytes));
                var dataEl = doc.Descendants("data").FirstOrDefault();
                if (dataEl == null) return null;
                var cleaned = dataEl.Value.Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace("\t", "");
                return string.IsNullOrEmpty(cleaned) ? null : Convert.FromBase64String(cleaned);
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                    PlistNativeMethods.plist_to_xml_free(ptr);
            }
        }
    }

    private static byte[] ReadAfcFileOrThrow(IAfcApi afc, AfcClientHandle client, string path)
        => TryReadAfcFile(afc, client, path)
           ?? throw new FileNotFoundException($"Файл не найден на устройстве: {path}");

    private static byte[]? TryReadAfcFile(IAfcApi afc, AfcClientHandle client, string path)
    {
        ulong handle = 0;
        if (afc.afc_file_open(client, path, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
            return null;

        try
        {
            using var ms = new MemoryStream();
            var buf = new byte[64 * 1024];
            while (true)
            {
                uint read = 0;
                var err = afc.afc_file_read(client, handle, buf, (uint)buf.Length, ref read);
                if (err != AfcError.Success || read == 0) break;
                ms.Write(buf, 0, (int)read);
            }
            return ms.ToArray();
        }
        finally
        {
            afc.afc_file_close(client, handle);
        }
    }

    private static void WriteAfcFileOrThrow(IAfcApi afc, AfcClientHandle client, string path, byte[] data)
    {
        ulong handle = 0;
        afc.afc_file_open(client, path, AfcFileMode.FopenWronly, ref handle).ThrowOnError();
        try
        {
            var offset = 0;
            while (offset < data.Length)
            {
                var slice = offset == 0 ? data : data[offset..];
                uint written = 0;
                afc.afc_file_write(client, handle, slice, (uint)slice.Length, ref written).ThrowOnError();
                if (written == 0) throw new IOException($"AFC wrote 0 bytes to {path}");
                offset += (int)written;
            }
        }
        finally
        {
            afc.afc_file_close(client, handle);
        }
    }

    private static XElement? ReadDictElement(XElement dict, string key, string expectedValueTag)
    {
        var items = dict.Elements().ToList();
        for (var i = 0; i + 1 < items.Count; i++)
        {
            if (items[i].Name.LocalName == "key" &&
                string.Equals(items[i].Value, key, StringComparison.Ordinal) &&
                string.Equals(items[i + 1].Name.LocalName, expectedValueTag, StringComparison.OrdinalIgnoreCase))
            {
                return items[i + 1];
            }
        }
        return null;
    }

    private static string? ReadDictString(XElement dict, string key)
        => ReadDictElement(dict, key, "string")?.Value;
}

internal static class LockdownServiceDescriptorExtensions
{
    public static ushort DangerousGetPort(this LockdownServiceDescriptorHandle handle)
    {
        var ptr = handle.DangerousGetHandle();
        if (ptr == IntPtr.Zero) return 0;
        // struct lockdownd_service_descriptor { uint16_t port; uint8_t ssl_enabled; char* identifier; }
        return (ushort)Marshal.ReadInt16(ptr, 0);
    }

    public static byte DangerousGetSslEnabled(this LockdownServiceDescriptorHandle handle)
    {
        var ptr = handle.DangerousGetHandle();
        if (ptr == IntPtr.Zero) return 0;
        return Marshal.ReadByte(ptr, 2);
    }
}
