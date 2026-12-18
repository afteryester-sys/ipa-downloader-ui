using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.HouseArrest;
using iMobileDevice.iDevice;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Plist;

namespace IPAStudio.Core.Services;

/// <summary>An installed app whose Documents directory is exposed by Apple File Sharing.</summary>
public sealed record FileSharingApp(string BundleId, string Name);

/// <summary>Result of probing installed applications for Apple File Sharing support.</summary>
public sealed record FileSharingScanResult(
    IReadOnlyList<FileSharingApp> Apps,
    int CheckedApps,
    int RejectedApps,
    IReadOnlyList<string> InfrastructureErrors)
{
    public bool HasInfrastructureErrors => InfrastructureErrors.Count > 0;
}

/// <summary>Verified progress for a file copied into an application's Documents directory.</summary>
public sealed record FileSharingProgress(string FileName, long BytesWritten, long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? BytesWritten * 100d / TotalBytes : 0;
}

/// <summary>
/// Transfers arbitrary files through Apple's supported House Arrest / AFC document-sharing
/// channel. Unlike writing into the phone's media partition, VendDocuments gives us the
/// sandbox of one opted-in application and therefore works without touching private databases.
/// </summary>
public sealed class FileSharingService
{
    private const uint ChunkSize = 256 * 1024;
    private static readonly TimeSpan ScanCacheTtl = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Timestamp, FileSharingScanResult Result)> _scanCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly InstallService _install;

    public FileSharingService(InstallService install) => _install = install;

    /// <summary>
    /// Returns only applications whose Documents container is exposed via Apple File Sharing.
    /// Queries <c>installation_proxy</c> once with <c>ReturnAttributes</c> requesting
    /// <c>UIFileSharingEnabled</c>/<c>FileSharingEnabled</c> (~1.5s over Wi-Fi), avoiding
    /// per-app <c>VendDocuments</c> probes that hang indefinitely over Wi-Fi in libimobiledevice.
    /// Results are cached per device for 15 seconds.
    /// </summary>
    public async Task<FileSharingScanResult> GetAvailableAppsAsync(
        string udid, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(udid) &&
            _scanCache.TryGetValue(udid, out var cached) &&
            (DateTimeOffset.UtcNow - cached.Timestamp) < ScanCacheTtl)
        {
            return cached.Result;
        }

        // Fast path: single instproxy_browse query for UIFileSharingEnabled / FileSharingEnabled.
        var fastResult = await Task.Run(() => TryDiscoverViaInstproxyBrowse(udid, ct), ct).ConfigureAwait(false);
        if (fastResult != null)
        {
            _scanCache[udid] = (DateTimeOffset.UtcNow, fastResult);
            return fastResult;
        }

        // Fallback (USB only, bounded per app): probe installed apps sequentially.
        if (DeviceTransport.IsNetwork(udid))
        {
            var empty = new FileSharingScanResult(
                Array.Empty<FileSharingApp>(), 0, 0,
                new[] { "installation_proxy browse unavailable over Wi-Fi" });
            return empty;
        }

        var installed = await _install.GetInstalledAppsAsync(udid, ct).ConfigureAwait(false);
        var fallbackResult = await Task.Run(() =>
        {
            var apps = new List<FileSharingApp>();
            var infrastructureErrors = new List<string>();
            var rejected = 0;

            foreach (var app in installed)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var probeTask = Task.Run(() =>
                    {
                        using var session = OpenDocuments(udid, app.BundleId);
                        return true;
                    }, ct);

                    if (!probeTask.Wait(2500, ct))
                    {
                        infrastructureErrors.Add($"{app.BundleId}: probe timed out");
                        AppLog.Warn($"File sharing probe timed out: {app.BundleId}");
                        continue;
                    }

                    apps.Add(new FileSharingApp(app.BundleId, app.Name));
                }
                catch (AggregateException aex) when (aex.InnerException is FileSharingUnavailableException ex)
                {
                    rejected++;
                    AppLog.Info($"File sharing: {app.BundleId} does not expose Documents ({ex.Message})");
                }
                catch (FileSharingUnavailableException ex)
                {
                    rejected++;
                    AppLog.Info($"File sharing: {app.BundleId} does not expose Documents ({ex.Message})");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    var inner = ex is AggregateException a ? a.InnerException ?? ex : ex;
                    var detail = $"{app.BundleId}: {inner.Message}";
                    infrastructureErrors.Add(detail);
                    AppLog.Warn($"File sharing probe failed: {detail}");
                }
            }

            var ordered = apps.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            AppLog.Info($"File sharing (USB fallback): {ordered.Count} available, {rejected} rejected, " +
                        $"{infrastructureErrors.Count} probe errors among {installed.Count} apps");
            return new FileSharingScanResult(ordered, installed.Count, rejected, infrastructureErrors);
        }, ct).ConfigureAwait(false);

        if (fallbackResult.Apps.Count > 0 || !fallbackResult.HasInfrastructureErrors)
        {
            _scanCache[udid] = (DateTimeOffset.UtcNow, fallbackResult);
        }
        return fallbackResult;
    }

    private static FileSharingScanResult? TryDiscoverViaInstproxyBrowse(string udid, CancellationToken ct)
    {
        try
        {
            NativeDevice.EnsureLoaded();
            var api = LibiMobileDevice.Instance;
            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                return null;

            using (device)
            {
                if (api.InstallationProxy.instproxy_client_start_service(device, out var client, "IPAStudio")
                    != InstallationProxyError.Success || client.IsInvalid)
                {
                    AppLog.Warn($"File sharing: instproxy_client_start_service failed for {udid}");
                    return null;
                }

                using (client)
                {
                    ct.ThrowIfCancellationRequested();
                    const string optXml = """
                        <?xml version="1.0" encoding="UTF-8"?>
                        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                        <plist version="1.0"><dict>
                          <key>ApplicationType</key><string>Any</string>
                          <key>ReturnAttributes</key>
                          <array>
                            <string>CFBundleIdentifier</string>
                            <string>CFBundleDisplayName</string>
                            <string>CFBundleName</string>
                            <string>ApplicationType</string>
                            <string>UIFileSharingEnabled</string>
                            <string>FileSharingEnabled</string>
                          </array>
                        </dict></plist>
                        """;
                    var optBytes = Encoding.UTF8.GetBytes(optXml);
                    api.Plist.plist_from_xml(optXml, (uint)optBytes.Length, out var clientOptions);
                    if (clientOptions.IsInvalid) return null;

                    using (clientOptions)
                    {
                        var err = api.InstallationProxy.instproxy_browse(client, clientOptions, out var result);
                        if (err != InstallationProxyError.Success || result.IsInvalid)
                        {
                            AppLog.Warn($"File sharing: instproxy_browse failed with {err}");
                            return null;
                        }

                        using (result)
                        {
                            var xml = PlistHandleToUtf8Xml(result);
                            if (string.IsNullOrWhiteSpace(xml)) return null;

                            var (apps, totalChecked) = ParseFileSharingAppsFromBrowseXmlWithCount(xml);
                            var ordered = apps.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                            AppLog.Info($"File sharing (fast browse): {ordered.Count} available out of {totalChecked} apps");
                            return new FileSharingScanResult(
                                ordered, totalChecked, Math.Max(0, totalChecked - ordered.Count),
                                Array.Empty<string>());
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"File sharing: fast instproxy_browse failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Parses the XML plist returned by <c>instproxy_browse</c> and extracts apps that declare
    /// <c>UIFileSharingEnabled</c> or <c>FileSharingEnabled</c>.
    /// </summary>
    public static List<FileSharingApp> ParseFileSharingAppsFromBrowseXml(string xml)
        => ParseFileSharingAppsFromBrowseXmlWithCount(xml).Apps;

    private static (List<FileSharingApp> Apps, int TotalChecked) ParseFileSharingAppsFromBrowseXmlWithCount(string xml)
    {
        var apps = new List<FileSharingApp>();
        var total = 0;
        if (string.IsNullOrWhiteSpace(xml)) return (apps, 0);

        var doc = XDocument.Parse(xml);
        var root = doc.Root;
        if (root == null) return (apps, 0);

        var arrayEl = root.Element("array") ?? (root.Name.LocalName == "array" ? root : null);
        if (arrayEl == null) return (apps, 0);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dict in arrayEl.Elements("dict"))
        {
            total++;
            var bundleId = PlistReadString(dict, "CFBundleIdentifier");
            if (string.IsNullOrWhiteSpace(bundleId) || !seen.Add(bundleId)) continue;

            var uiSharing = PlistReadBool(dict, "UIFileSharingEnabled");
            var legacySharing = PlistReadBool(dict, "FileSharingEnabled");

            // Exclude internal Apple system daemons unless UIFileSharingEnabled is explicitly true.
            if (bundleId.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase) && !uiSharing)
                continue;

            if (!uiSharing && !legacySharing) continue;

            var displayName = PlistReadString(dict, "CFBundleDisplayName")
                              ?? PlistReadString(dict, "CFBundleName")
                              ?? bundleId;
            apps.Add(new FileSharingApp(bundleId, displayName));
        }

        return (apps, total);
    }

    private static string? PlistReadString(XElement dict, string key)
    {
        var elements = dict.Elements().ToList();
        for (var i = 0; i + 1 < elements.Count; i++)
        {
            if (elements[i].Name.LocalName == "key" &&
                string.Equals(elements[i].Value, key, StringComparison.Ordinal))
            {
                var val = elements[i + 1];
                if (val.Name.LocalName == "string")
                {
                    var text = val.Value.Trim();
                    return string.IsNullOrEmpty(text) ? null : text;
                }
                return null;
            }
        }
        return null;
    }

    private static bool PlistReadBool(XElement dict, string key)
    {
        var elements = dict.Elements().ToList();
        for (var i = 0; i + 1 < elements.Count; i++)
        {
            if (elements[i].Name.LocalName == "key" &&
                string.Equals(elements[i].Value, key, StringComparison.Ordinal))
            {
                var val = elements[i + 1];
                var tag = val.Name.LocalName;
                if (string.Equals(tag, "true", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(tag, "false", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(tag, "string", StringComparison.OrdinalIgnoreCase))
                {
                    var s = val.Value.Trim();
                    return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(s, "YES", StringComparison.OrdinalIgnoreCase)
                           || s == "1";
                }
                if (string.Equals(tag, "integer", StringComparison.OrdinalIgnoreCase))
                    return val.Value.Trim() == "1";
                return false;
            }
        }
        return false;
    }

    private static string? PlistHandleToUtf8Xml(PlistHandle handle)
    {
        var ptr = IntPtr.Zero;
        uint len = 0;
        try
        {
            PlistNativeMethods.plist_to_xml(handle, out ptr, ref len);
            if (ptr == IntPtr.Zero || len == 0) return null;
            var bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, (int)len);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                PlistNativeMethods.plist_to_xml_free(ptr);
        }
    }

    /// <summary>
    /// Copies a local file and verifies the resulting size on-device. The temporary suffix keeps
    /// apps from observing a partial document; cancellation or any short write removes it.
    /// When <paramref name="relativeSubfolder"/> is supplied, nested directories are created under
    /// <c>/Documents</c> so dropped folders preserve their hierarchy.
    /// </summary>
    public Task<string> UploadAsync(
        string udid,
        FileSharingApp app,
        string localPath,
        IProgress<FileSharingProgress>? progress = null,
        CancellationToken ct = default,
        string? relativeSubfolder = null)
        => Task.Run(() =>
        {
            if (!File.Exists(localPath)) throw new FileNotFoundException("File not found", localPath);

            using var session = OpenDocuments(udid, app.BundleId);
            var afc = session.Afc;
            var client = session.Client;
            var info = new FileInfo(localPath);
            var safeName = SafeFileName(info.Name);
            var targetFolder = EnsureSubfolder(afc, client, "/Documents", relativeSubfolder);
            var destination = UniquePath(afc, client, targetFolder, safeName);
            var temporary = destination + ".ipastudio-part";
            ulong handle = 0;

            try
            {
                afc.afc_file_open(client, temporary, AfcFileMode.FopenWronly, ref handle).ThrowOnError();
                using var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var buffer = new byte[ChunkSize];
                long writtenTotal = 0;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;

                    var offset = 0;
                    while (offset < read)
                    {
                        var slice = offset == 0 && read == buffer.Length
                            ? buffer
                            : buffer.AsSpan(offset, read - offset).ToArray();
                        uint written = 0;
                        afc.afc_file_write(client, handle, slice, (uint)slice.Length, ref written).ThrowOnError();
                        if (written == 0) throw new IOException("The device accepted no data");
                        offset += checked((int)written);
                        writtenTotal += written;
                    }

                    progress?.Report(new FileSharingProgress(info.Name, writtenTotal, info.Length));
                }

                afc.afc_file_close(client, handle).ThrowOnError();
                handle = 0;
                afc.afc_rename_path(client, temporary, destination).ThrowOnError();

                var remoteSize = RemoteSize(afc, client, destination);
                if (remoteSize != info.Length)
                {
                    TryRemove(afc, client, destination);
                    throw new IOException($"Size verification failed ({remoteSize} of {info.Length} bytes)");
                }

                AppLog.Info($"File sharing: verified {info.Length} bytes in {app.BundleId}");
                return destination;
            }
            catch
            {
                if (handle != 0) afc.afc_file_close(client, handle);
                TryRemove(afc, client, temporary);
                throw;
            }
        }, ct);

    private static DocumentsSession OpenDocuments(string udid, string bundleId)
    {
        NativeDevice.EnsureLoaded();
        var lib = LibiMobileDevice.Instance;
        var openError = NativeDevice.Open(udid, out var device);
        if (openError != iDeviceError.Success)
            throw new InvalidOperationException($"Could not open device: {openError}");
        try
        {
            lib.HouseArrest.house_arrest_client_start_service(device, out var house, "IPAStudio").ThrowOnError();
            try
            {
                lib.HouseArrest.house_arrest_send_command(house, "VendDocuments", bundleId).ThrowOnError();
                lib.HouseArrest.house_arrest_get_result(house, out var response).ThrowOnError();
                using (response)
                {
                    ValidateVendDocumentsResponse(lib.Plist, response, bundleId);
                }
                lib.HouseArrest.afc_client_new_from_house_arrest_client(house, out var afc).ThrowOnError();
                return new DocumentsSession(lib.Afc, device, house, afc);
            }
            catch
            {
                house.Dispose();
                throw;
            }
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static void ValidateVendDocumentsResponse(IPlistApi plist, PlistHandle response, string bundleId)
    {
        var status = ReadPlistString(plist, response, "Status");
        if (string.Equals(status, "Complete", StringComparison.OrdinalIgnoreCase)) return;

        var error = ReadPlistString(plist, response, "Error");
        var detail = !string.IsNullOrWhiteSpace(error)
            ? error
            : !string.IsNullOrWhiteSpace(status)
                ? $"unexpected status '{status}'"
                : "the device returned no completion status";
        throw new FileSharingUnavailableException($"{bundleId}: {detail}");
    }

    private static string? ReadPlistString(IPlistApi plist, PlistHandle dictionary, string key)
    {
        var item = plist.plist_dict_get_item(dictionary, key);
        if (item is null || item.IsInvalid || item.IsClosed) return null;

        try
        {
            plist.plist_get_string_val(item, out var value);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        finally
        {
            // plist_dict_get_item returns a borrowed child. The response owns and frees it.
            item.SetHandleAsInvalid();
        }
    }

    private static string EnsureSubfolder(IAfcApi afc, AfcClientHandle client, string rootFolder, string? relativeSubfolder)
    {
        if (string.IsNullOrWhiteSpace(relativeSubfolder)) return rootFolder;

        var segments = relativeSubfolder
            .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var current = rootFolder.TrimEnd('/');
        foreach (var rawSegment in segments)
        {
            if (rawSegment is "." or "..") continue;
            var safe = SafeFileName(rawSegment);
            if (string.IsNullOrWhiteSpace(safe)) continue;
            current = $"{current}/{safe}";
            try { afc.afc_make_directory(client, current); } catch { }
        }
        return current;
    }

    private static string UniquePath(IAfcApi afc, AfcClientHandle client, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 0; i < 10_000; i++)
        {
            var candidate = $"{folder}/{stem}{(i == 0 ? "" : $" ({i})")}{extension}";
            if (afc.afc_get_file_info(client, candidate, out _) != AfcError.Success) return candidate;
        }
        throw new IOException("Could not choose a free destination name");
    }

    private static long RemoteSize(IAfcApi afc, AfcClientHandle client, string path)
    {
        afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> values).ThrowOnError();
        for (var i = 0; i + 1 < values.Count; i += 2)
            if (values[i] == "st_size" && long.TryParse(values[i + 1], out var size)) return size;
        return -1;
    }

    private static string SafeFileName(string name)
    {
        var chars = name.Select(ch => ch is '/' or '\\' || char.IsControl(ch) ? '_' : ch).ToArray();
        var result = new string(chars).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(result) ? "document" : result.Length <= 180 ? result : result[..180];
    }

    private static void TryRemove(IAfcApi afc, AfcClientHandle client, string path)
    {
        try { afc.afc_remove_path(client, path); } catch { }
    }

    private sealed class FileSharingUnavailableException : Exception
    {
        public FileSharingUnavailableException(string message) : base(message) { }
    }

    private sealed class DocumentsSession : IDisposable
    {
        public IAfcApi Afc { get; }
        public AfcClientHandle Client { get; }
        private readonly iMobileDevice.iDevice.iDeviceHandle _device;
        private readonly HouseArrestClientHandle _house;

        public DocumentsSession(IAfcApi afcApi, iMobileDevice.iDevice.iDeviceHandle device,
            HouseArrestClientHandle house, AfcClientHandle client)
        {
            Afc = afcApi;
            _device = device;
            _house = house;
            Client = client;
        }

        public void Dispose()
        {
            Client.Dispose();
            _house.Dispose();
            _device.Dispose();
        }
    }
}
