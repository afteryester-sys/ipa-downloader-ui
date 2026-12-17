using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.NotificationProxy;
using iMobileDevice.Plist;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Native;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>
/// Reads, installs, and removes custom .m4r ringtones directly on a connected iPhone/iPad
/// via native libimobiledevice AFC (/iTunes_Control/Ringtones + /iTunes_Control/iTunes/Ringtones.plist)
/// and triggers iOS sync notifications (AirTrafficHost + notification_proxy) so tones appear
/// in Settings -> Sounds &amp; Haptics -> Ringtone without iTunes or GarageBand.
/// </summary>
public sealed class RingtoneService
{
    public const string RingtonesFolder = "/iTunes_Control/Ringtones";
    public const string RingtonesPlistPath = "/iTunes_Control/iTunes/Ringtones.plist";
    public const string ITunesDir = "/iTunes_Control/iTunes";
    public const string ITunesControlDir = "/iTunes_Control";

    private const int AfcChunkSize = 256 * 1024;

    /// <summary>
    /// Lists custom ringtones installed on <paramref name="udid"/>.
    /// </summary>
    public Task<IReadOnlyList<DeviceRingtone>> ListDeviceRingtonesAsync(
        string udid,
        CancellationToken ct = default)
        => Task.Run<IReadOnlyList<DeviceRingtone>>(() =>
        {
            if (string.IsNullOrWhiteSpace(udid))
                return Array.Empty<DeviceRingtone>();

            ct.ThrowIfCancellationRequested();
            NativeDevice.EnsureLoaded();
            var api = LibiMobileDevice.Instance;

            var openErr = NativeDevice.Open(udid, out var device);
            if (openErr != iDeviceError.Success)
                return Array.Empty<DeviceRingtone>();

            using (device)
            {
                if (api.Afc.afc_client_start_service(device, out var afc, "IPAStudio") != AfcError.Success)
                    return Array.Empty<DeviceRingtone>();

                using (afc)
                {
                    var plistXml = ReadPlistAsXml(api, afc, RingtonesPlistPath);
                    var items = plistXml is not null
                        ? ParseRingtonesPlist(plistXml)
                        : new List<DeviceRingtone>();

                    var enriched = new List<DeviceRingtone>(items.Count);
                    foreach (var rt in items)
                    {
                        ct.ThrowIfCancellationRequested();
                        var size = TryGetRemoteFileSize(api.Afc, afc, $"{RingtonesFolder}/{rt.FileName}");
                        enriched.Add(new DeviceRingtone
                        {
                            FileName = rt.FileName,
                            Name = rt.Name,
                            Guid = rt.Guid,
                            TotalTimeMs = rt.TotalTimeMs,
                            SizeBytes = size,
                        });
                    }

                    return enriched;
                }
            }
        }, ct);

    /// <summary>
    /// Uploads an encoded .m4r file to the device, updates Ringtones.plist atomically, and
    /// notifies iOS sync daemons so the ringtone shows up immediately.
    /// </summary>
    public Task<RingtoneInstallResult> InstallRingtoneAsync(
        string udid,
        string localM4rPath,
        string displayName,
        long totalTimeMs,
        IProgress<RingtoneProgress>? progress = null,
        CancellationToken ct = default,
        bool isAlertTone = false)
        => Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(udid))
                return new RingtoneInstallResult(false, Error: "Устройство не выбрано.");

            if (string.IsNullOrWhiteSpace(localM4rPath) || !File.Exists(localM4rPath))
                return new RingtoneInstallResult(false, Error: "Файл .m4r не найден.");

            var cleanName = string.IsNullOrWhiteSpace(displayName)
                ? Path.GetFileNameWithoutExtension(localM4rPath)
                : displayName.Trim();
            if (string.IsNullOrWhiteSpace(cleanName))
                cleanName = "Ringtone";

            try
            {
                ct.ThrowIfCancellationRequested();
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;

                var openErr = NativeDevice.Open(udid, out var device);
                if (openErr != iDeviceError.Success)
                    return new RingtoneInstallResult(false, Error: $"Не удалось подключиться к устройству ({openErr}).");

                DeviceRingtone installed;
                using (device)
                {
                    var afcErr = api.Afc.afc_client_start_service(device, out var afc, "IPAStudio");
                    if (afcErr != AfcError.Success)
                        return new RingtoneInstallResult(false, Error: $"Не удалось открыть AFC на устройстве ({afcErr}).");

                    using (afc)
                    {
                        progress?.Report(new RingtoneProgress(45, "L.Ringtones.StageUpload"));

                        // Ensure target folders exist (ignore ObjectExists).
                        api.Afc.afc_make_directory(afc, ITunesControlDir);
                        api.Afc.afc_make_directory(afc, ITunesDir);
                        api.Afc.afc_make_directory(afc, RingtonesFolder);

                        var existingXml = ReadPlistAsXml(api, afc, RingtonesPlistPath);
                        var existing = existingXml is not null
                            ? ParseRingtonesPlist(existingXml)
                            : new List<DeviceRingtone>();

                        var usedNames = new HashSet<string>(
                            existing.Select(e => e.FileName),
                            StringComparer.OrdinalIgnoreCase);

                        var remoteFileName = GenerateUniqueRingtoneFileName(usedNames);
                        var remotePath = $"{RingtonesFolder}/{remoteFileName}";

                        var bytes = File.ReadAllBytes(localM4rPath);
                        WriteAfcBytes(api.Afc, afc, remotePath, bytes, ct);

                        progress?.Report(new RingtoneProgress(75, "L.Ringtones.StagePlist"));

                        var guid = GenerateAppleGuid();
                        var pid = GenerateSignedPid();
                        var durationMs = Math.Max(500, totalTimeMs);

                        var updatedXml = UpsertRingtoneInPlist(
                            existingXml,
                            remoteFileName,
                            cleanName,
                            guid,
                            pid,
                            durationMs,
                            isAlertTone);

                        WriteAfcBytes(api.Afc, afc, RingtonesPlistPath, Encoding.UTF8.GetBytes(updatedXml), ct);

                        installed = new DeviceRingtone
                        {
                            FileName = remoteFileName,
                            Name = cleanName,
                            Guid = guid,
                            TotalTimeMs = durationMs,
                            SizeBytes = bytes.Length,
                        };
                    }
                }

                progress?.Report(new RingtoneProgress(90, "L.Ringtones.StageSync"));

                // Over Wi-Fi, libimobiledevice's np_client_start_service can block indefinitely in native
                // socket recv. Bound notification_proxy strictly and skip it on Wi-Fi links.
                PostRingtoneSyncNotificationsBounded(udid, ct);

                // Notify AirTrafficHost for Ringtone + Media dataclasses (isolated child process with timeout & cancel).
                try
                {
                    if (AirTrafficHostApi.IsAvailable && !ct.IsCancellationRequested)
                    {
                        var libId = Guid.NewGuid().ToString("N").ToUpperInvariant();
                        AirTrafficHostApi.TriggerSyncIsolated(udid, "Ringtone", libId, ct);
                        AirTrafficHostApi.TriggerSyncIsolated(udid, "Media", libId, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Debug(() => $"Ringtone AirTraffic hint skipped: {ex.Message}");
                }

                AppLog.Info($"Ringtones: installed '{cleanName}' -> {RingtonesFolder}/{installed.FileName} ({installed.SizeBytes} B, {installed.TotalTimeMs} ms)");
                progress?.Report(new RingtoneProgress(100, "L.Ringtones.StageDone"));
                return new RingtoneInstallResult(true, Installed: installed);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Ringtones: install failed for '{cleanName}': {ex.Message}");
                return new RingtoneInstallResult(false, Error: ex.Message);
            }
        }, ct);

    /// <summary>
    /// Removes a custom ringtone from the connected iOS device (both .m4r file and Ringtones.plist entry).
    /// </summary>
    public Task<bool> DeleteRingtoneAsync(
        string udid,
        string fileName,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(fileName))
                return false;

            try
            {
                ct.ThrowIfCancellationRequested();
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;

                if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                    return false;

                using (device)
                {
                    if (api.Afc.afc_client_start_service(device, out var afc, "IPAStudio") != AfcError.Success)
                        return false;

                    using (afc)
                    {
                        var remotePath = $"{RingtonesFolder}/{fileName}";
                        try { api.Afc.afc_remove_path(afc, remotePath); } catch { }

                        var existingXml = ReadPlistAsXml(api, afc, RingtonesPlistPath);
                        if (existingXml is not null)
                        {
                            var updatedXml = RemoveRingtoneFromPlist(existingXml, fileName);
                            WriteAfcBytes(api.Afc, afc, RingtonesPlistPath, Encoding.UTF8.GetBytes(updatedXml), ct);
                        }
                    }
                }

                PostRingtoneSyncNotificationsBounded(udid, ct);

                AppLog.Info($"Ringtones: deleted '{fileName}' from {udid}");
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn($"Ringtones: delete failed for '{fileName}': {ex.Message}");
                return false;
            }
        }, ct);

    // ────────────────────────── Pure Plist & Audio Helpers (Unit-Testable) ──────────────────────────

    /// <summary>
    /// Generates a 4-letter uppercase .m4r filename matching Apple/iTunes conventions (e.g. "QWRT.m4r").
    /// </summary>
    public static string GenerateUniqueRingtoneFileName(ISet<string>? existingFileNames = null)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        Span<byte> rng = stackalloc byte[4];
        for (var attempt = 0; attempt < 128; attempt++)
        {
            RandomNumberGenerator.Fill(rng);
            var chars = new char[4];
            for (var i = 0; i < 4; i++)
                chars[i] = alphabet[rng[i] % alphabet.Length];
            var candidate = new string(chars) + ".m4r";
            if (existingFileNames is null || !existingFileNames.Contains(candidate))
                return candidate;
        }
        return $"RT{Guid.NewGuid():N}".Substring(0, 8).ToUpperInvariant() + ".m4r";
    }

    public static string GenerateAppleGuid()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes);
    }

    public static long GenerateSignedPid()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        var val = BitConverter.ToInt64(bytes);
        return val == 0 ? 100001L : Math.Abs(val);
    }

    /// <summary>
    /// Parses an XML Ringtones.plist into a list of <see cref="DeviceRingtone"/> entries.
    /// </summary>
    public static List<DeviceRingtone> ParseRingtonesPlist(string xml)
    {
        var results = new List<DeviceRingtone>();
        if (string.IsNullOrWhiteSpace(xml)) return results;

        try
        {
            var doc = XDocument.Parse(xml);
            var rootDict = doc.Root?.Element("dict");
            if (rootDict is null) return results;

            var ringtonesDict = FindDictValue(rootDict, "Ringtones");
            if (ringtonesDict is null) return results;

            foreach (var keyEl in ringtonesDict.Elements("key"))
            {
                var fileName = keyEl.Value.Trim();
                if (string.IsNullOrWhiteSpace(fileName)) continue;

                var entryDict = keyEl.ElementsAfterSelf().FirstOrDefault();
                if (entryDict?.Name.LocalName != "dict") continue;

                var name = ReadPlistString(entryDict, "Name") ?? Path.GetFileNameWithoutExtension(fileName);
                var guid = ReadPlistString(entryDict, "GUID");
                var totalTime = ReadPlistLong(entryDict, "Total Time") ?? 0L;

                results.Add(new DeviceRingtone
                {
                    FileName = fileName,
                    Name = name,
                    Guid = guid,
                    TotalTimeMs = totalTime,
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Ringtones: failed parsing Ringtones.plist: {ex.Message}");
        }

        return results;
    }

    /// <summary>
    /// Adds or replaces a ringtone entry in an existing Ringtones.plist XML (or creates a valid
    /// new plist when <paramref name="existingXml"/> is null/empty). Preserves all existing entries.
    /// </summary>
    public static string UpsertRingtoneInPlist(
        string? existingXml,
        string fileName,
        string displayName,
        string guid,
        long pid,
        long totalTimeMs,
        bool isAlertTone = false)
    {
        XDocument doc;
        XElement rootDict;
        XElement ringtonesDict;

        if (!string.IsNullOrWhiteSpace(existingXml))
        {
            try
            {
                doc = XDocument.Parse(existingXml);
                rootDict = doc.Root?.Element("dict") ?? new XElement("dict");
                if (doc.Root is null)
                {
                    doc = new XDocument(new XElement("plist", new XAttribute("version", "1.0"), rootDict));
                }
                else if (rootDict.Parent is null)
                {
                    doc.Root.Add(rootDict);
                }
            }
            catch
            {
                rootDict = new XElement("dict");
                doc = new XDocument(new XElement("plist", new XAttribute("version", "1.0"), rootDict));
            }
        }
        else
        {
            rootDict = new XElement("dict");
            doc = new XDocument(new XElement("plist", new XAttribute("version", "1.0"), rootDict));
        }

        ringtonesDict = FindDictValue(rootDict, "Ringtones")!;
        if (ringtonesDict is null)
        {
            ringtonesDict = new XElement("dict");
            rootDict.Add(new XElement("key", "Ringtones"), ringtonesDict);
        }

        // Remove existing entry with same fileName if present
        RemoveKeyValuePair(ringtonesDict, fileName);

        var entryDict = new XElement("dict",
            new XElement("key", "GUID"),
            new XElement("string", guid),
            new XElement("key", "Media Kind"),
            new XElement("string", isAlertTone ? "tone" : "ringtone"),
            new XElement("key", "Name"),
            new XElement("string", displayName),
            new XElement("key", "PID"),
            new XElement("integer", pid.ToString(CultureInfo.InvariantCulture)),
            new XElement("key", "Protected Content"),
            new XElement("false"),
            new XElement("key", "Purchased"),
            new XElement("false"),
            new XElement("key", "Total Time"),
            new XElement("integer", totalTimeMs.ToString(CultureInfo.InvariantCulture)));

        ringtonesDict.Add(new XElement("key", fileName), entryDict);

        return SerializePlistXml(doc);
    }

    /// <summary>
    /// Removes <paramref name="fileName"/> from Ringtones.plist XML while preserving all other entries.
    /// </summary>
    public static string RemoveRingtoneFromPlist(string existingXml, string fileName)
    {
        if (string.IsNullOrWhiteSpace(existingXml))
            return existingXml;

        try
        {
            var doc = XDocument.Parse(existingXml);
            var rootDict = doc.Root?.Element("dict");
            var ringtonesDict = rootDict is not null ? FindDictValue(rootDict, "Ringtones") : null;
            if (ringtonesDict is not null)
            {
                RemoveKeyValuePair(ringtonesDict, fileName);
            }
            return SerializePlistXml(doc);
        }
        catch
        {
            return existingXml;
        }
    }

    /// <summary>
    /// Applies peak volume normalization, fade-in, and fade-out in place to interleaved float PCM samples.
    /// </summary>
    public static void ApplyFadeAndNormalizeSamples(
        float[] samples,
        int sampleRate,
        int channels,
        bool fadeIn,
        double fadeInSeconds,
        bool fadeOut,
        double fadeOutSeconds,
        bool normalize)
    {
        if (samples.Length == 0 || sampleRate <= 0 || channels <= 0) return;

        var totalFrames = samples.Length / channels;
        if (totalFrames <= 0) return;

        if (normalize)
        {
            var peak = 0f;
            for (var i = 0; i < samples.Length; i++)
            {
                var a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak > 0.001f)
            {
                var gain = MathF.Min(4.0f, 0.94f / peak);
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = Math.Clamp(samples[i] * gain, -0.99f, 0.99f);
            }
        }

        if (fadeIn && fadeInSeconds > 0.05)
        {
            var fadeFrames = Math.Min((int)(fadeInSeconds * sampleRate), totalFrames / 2);
            for (var f = 0; f < fadeFrames; f++)
            {
                var factor = (float)f / Math.Max(1, fadeFrames);
                // Smooth equal-power-like curve
                var gain = factor * factor;
                var idx = f * channels;
                for (var c = 0; c < channels; c++)
                    samples[idx + c] *= gain;
            }
        }

        if (fadeOut && fadeOutSeconds > 0.05)
        {
            var fadeFrames = Math.Min((int)(fadeOutSeconds * sampleRate), totalFrames / 2);
            var startFrame = totalFrames - fadeFrames;
            for (var f = 0; f < fadeFrames; f++)
            {
                var rem = 1.0f - (float)f / Math.Max(1, fadeFrames);
                var gain = rem * rem;
                var idx = (startFrame + f) * channels;
                for (var c = 0; c < channels; c++)
                    samples[idx + c] *= gain;
            }
        }
    }

    // ────────────────────────── AFC / Plist / Notification Internals ──────────────────────────

    private static string? ReadPlistAsXml(ILibiMobileDevice api, AfcClientHandle afc, string remotePath)
    {
        var raw = TryReadAfcBytes(api.Afc, afc, remotePath);
        if (raw is null || raw.Length == 0) return null;

        // If already UTF-8 XML plist, return directly.
        if (raw.Length >= 5 && raw[0] == (byte)'<')
            return Encoding.UTF8.GetString(raw);

        // Binary plist ("bplist00"): decode cleanly via our managed BinaryPlist reader and convert to XML plist.
        if (BinaryPlist.LooksBinary(raw))
        {
            var parsed = BinaryPlist.Parse(raw);
            if (parsed is Dictionary<string, object?> rootDict)
            {
                var doc = new XDocument(new XElement("plist", new XAttribute("version", "1.0"), ConvertObjToPlistElement(rootDict)));
                return SerializePlistXml(doc);
            }
        }

        return null;
    }

    private static XElement ConvertObjToPlistElement(object? obj) => obj switch
    {
        Dictionary<string, object?> dict => new XElement("dict",
            dict.SelectMany(kv => new[] { new XElement("key", kv.Key), ConvertObjToPlistElement(kv.Value) })),
        List<object?> list => new XElement("array", list.Select(ConvertObjToPlistElement)),
        bool b => new XElement(b ? "true" : "false"),
        long l => new XElement("integer", l.ToString(CultureInfo.InvariantCulture)),
        int i => new XElement("integer", i.ToString(CultureInfo.InvariantCulture)),
        double d => new XElement("real", d.ToString(CultureInfo.InvariantCulture)),
        byte[] bytes => new XElement("data", Convert.ToBase64String(bytes)),
        string s => new XElement("string", s),
        _ => new XElement("string", obj?.ToString() ?? ""),
    };

    private static byte[]? TryReadAfcBytes(IAfcApi afc, AfcClientHandle client, string remotePath)
    {
        ulong handle = 0;
        if (afc.afc_file_open(client, remotePath, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
            return null;

        try
        {
            using var ms = new MemoryStream();
            var buf = new byte[65536];
            while (true)
            {
                uint bytesRead = 0;
                var err = afc.afc_file_read(client, handle, buf, (uint)buf.Length, ref bytesRead);
                if (err != AfcError.Success || bytesRead == 0) break;
                ms.Write(buf, 0, (int)bytesRead);
            }
            return ms.ToArray();
        }
        finally
        {
            try { afc.afc_file_close(client, handle); } catch { }
        }
    }

    private static void WriteAfcBytes(IAfcApi afc, AfcClientHandle client, string remotePath, byte[] data, CancellationToken ct)
    {
        ulong handle = 0;
        var openErr = afc.afc_file_open(client, remotePath, AfcFileMode.FopenWronly, ref handle);
        if (openErr != AfcError.Success)
            throw new IOException($"AFC open failed for '{remotePath}': {openErr}");

        try
        {
            var offset = 0;
            while (offset < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                var toWrite = Math.Min(AfcChunkSize, data.Length - offset);
                byte[] slice;
                if (offset == 0 && toWrite == data.Length)
                {
                    slice = data;
                }
                else
                {
                    slice = new byte[toWrite];
                    Buffer.BlockCopy(data, offset, slice, 0, toWrite);
                }

                uint written = 0;
                var wErr = afc.afc_file_write(client, handle, slice, (uint)toWrite, ref written);
                if (wErr != AfcError.Success || written == 0)
                    throw new IOException($"AFC write failed for '{remotePath}': {wErr}");

                offset += (int)written;
            }
        }
        finally
        {
            try { afc.afc_file_close(client, handle); } catch { }
        }
    }

    private static long TryGetRemoteFileSize(IAfcApi afc, AfcClientHandle client, string remotePath)
    {
        try
        {
            if (afc.afc_get_file_info(client, remotePath, out var info) != AfcError.Success || info is null)
                return 0;

            for (var i = 0; i + 1 < info.Count; i += 2)
            {
                if (string.Equals(info[i], "st_size", StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(info[i + 1], out var size))
                {
                    return size;
                }
            }
        }
        catch { /* optional */ }
        return 0;
    }

    private static void PostRingtoneSyncNotificationsBounded(string udid, CancellationToken ct)
    {
        // Native notification_proxy hangs indefinitely over Wi-Fi on modern iOS; skip on network links.
        if (DeviceTransport.IsNetwork(udid))
        {
            AppLog.Debug(() => $"Ringtones: skipping notification_proxy over Wi-Fi for {udid} (avoiding native hang).");
            return;
        }

        try
        {
            var task = Task.Run(() =>
            {
                try
                {
                    var api = LibiMobileDevice.Instance;
                    if (NativeDevice.Open(udid, out var dev) != iDeviceError.Success)
                        return;

                    using (dev)
                    {
                        if (api.NotificationProxy.np_client_start_service(dev, out var np, "IPAStudio") != NotificationProxyError.Success)
                            return;

                        using (np)
                        {
                            api.NotificationProxy.np_post_notification(np, "com.apple.itunes-client.syncWillStart");
                            api.NotificationProxy.np_post_notification(np, "com.apple.itunes-client.syncDidFinish");
                            api.NotificationProxy.np_post_notification(np, "com.apple.itunes-mobdev.syncDidFinish");
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Debug(() => $"Ringtones: notification_proxy skipped ({ex.Message})");
                }
            });

            if (!task.Wait(TimeSpan.FromMilliseconds(2500), ct))
            {
                AppLog.Warn($"Ringtones: notification_proxy timed out after 2.5s for {udid}; continuing.");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Debug(() => $"Ringtones: notification_proxy skipped ({ex.Message})");
        }
    }

    private static XElement? FindDictValue(XElement dict, string key)
    {
        var keyEl = dict.Elements("key").FirstOrDefault(k => string.Equals(k.Value.Trim(), key, StringComparison.Ordinal));
        var val = keyEl?.ElementsAfterSelf().FirstOrDefault();
        return val?.Name.LocalName == "dict" ? val : null;
    }

    private static string? ReadPlistString(XElement dict, string key)
    {
        var keyEl = dict.Elements("key").FirstOrDefault(k => string.Equals(k.Value.Trim(), key, StringComparison.Ordinal));
        var val = keyEl?.ElementsAfterSelf().FirstOrDefault();
        return val?.Name.LocalName == "string" && !string.IsNullOrWhiteSpace(val.Value) ? val.Value.Trim() : null;
    }

    private static long? ReadPlistLong(XElement dict, string key)
    {
        var keyEl = dict.Elements("key").FirstOrDefault(k => string.Equals(k.Value.Trim(), key, StringComparison.Ordinal));
        var val = keyEl?.ElementsAfterSelf().FirstOrDefault();
        if (val?.Name.LocalName is "integer" or "string" && long.TryParse(val.Value.Trim(), out var num))
            return num;
        return null;
    }

    private static void RemoveKeyValuePair(XElement dict, string key)
    {
        var existingKey = dict.Elements("key")
            .FirstOrDefault(k => string.Equals(k.Value.Trim(), key, StringComparison.OrdinalIgnoreCase));
        if (existingKey is null) return;
        var val = existingKey.ElementsAfterSelf().FirstOrDefault();
        val?.Remove();
        existingKey.Remove();
    }

    private static string SerializePlistXml(XDocument doc)
    {
        var header = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                     "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n";
        return header + doc.Root?.ToString(SaveOptions.None);
    }
}
