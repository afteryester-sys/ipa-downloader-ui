namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using IPAStudio.Core.Services;

public static class DataTransferTests
{
    public static void RunAll()
    {
        TestPeerCodeNormalizationAndFormatting();
        TestPeerAesGcmEncryptionRoundtripAndTamper();
        TestLocalWebServerUploadAndDownloadAsync().GetAwaiter().GetResult();
        TestPeerDirectTcpEncryptedFileTransferAsync().GetAwaiter().GetResult();
        TestPeerPauseResumeAndCancelPreservesSessionAsync().GetAwaiter().GetResult();
        TestMultiUserLanQrFourDevicesAsync().GetAwaiter().GetResult();
        TestPeerLiveSignalingHandshakeAsync().GetAwaiter().GetResult();
    }

    private static void TestPeerCodeNormalizationAndFormatting()
    {
        var code = PeerTransferService.GenerateCode();
        AssertEqual(code.Length, 8, "Generated pairing code has 8 digits");
        AssertEqual(PeerTransferService.FormatCode(code).Length, 9, "Formatted 8-digit code has XXXX-XXXX format");
        AssertEqual(PeerTransferService.NormalizeCode("4829 - 1503"), "48291503", "NormalizeCode strips spaces and dashes");
        AssertEqual(PeerTransferService.FormatCode("123456"), "123-456", "FormatCode formats 6-digit code");
    }

    private static void TestPeerAesGcmEncryptionRoundtripAndTamper()
    {
        var key = PeerTransferService.DeriveCodeKey("48291503");
        var plain = "Привет из IPA Studio! Direct P2P payload."u8.ToArray();
        var enc = PeerTransferService.EncryptPayload(plain, key);
        var dec = PeerTransferService.DecryptPayload(enc, key);
        AssertEqual(dec.SequenceEqual(plain), true, "AES-256-GCM decrypt matches original plaintext");

        // Flip one byte and ensure authentication tag rejects it
        enc[^1] ^= 0xFF;
        var threw = false;
        try
        {
            PeerTransferService.DecryptPayload(enc, key);
        }
        catch (CryptographicException)
        {
            threw = true;
        }
        AssertEqual(threw, true, "Tampered AES-256-GCM ciphertext is rejected");
    }

    private static async Task TestLocalWebServerUploadAndDownloadAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ipastudio-lan-test-" + Guid.NewGuid().ToString("N")[..8]);
        var saveDir = Path.Combine(tempRoot, "received");
        var sourceFile = Path.Combine(tempRoot, "Исходный файл.bin");
        Directory.CreateDirectory(saveDir);

        var sourcePayload = new byte[256 * 1024 + 137];
        RandomNumberGenerator.Fill(sourcePayload);
        await File.WriteAllBytesAsync(sourceFile, sourcePayload);

        using var server = new LocalWebTransferService
        {
            DeviceName = "TestLabPC",
            SaveDirectory = saveDir,
        };

        try
        {
            server.Start(preferredPort: 0);
            AssertEqual(server.IsRunning, true, "LocalWebTransferService starts on ephemeral port");
            AssertEqual(server.Port > 0, true, "LocalWebTransferService assigns valid port");

            var shared = server.AddSharedFile(sourceFile);
            AssertEqual(shared is not null, true, "Shared file added to LAN server");

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

            // 1. Web page HTML
            var html = await http.GetStringAsync("/");
            AssertEqual(html.Contains("TestLabPC", StringComparison.Ordinal), true, "LAN web page renders device name");

            // 2. Download shared file
            var downloaded = await http.GetByteArrayAsync($"/api/download/{shared!.Id}");
            AssertEqual(downloaded.SequenceEqual(sourcePayload), true, "LAN download matches shared file byte-for-byte");

            // 3. Upload file with Cyrillic name
            var uploadPayload = new byte[192 * 1024 + 73];
            RandomNumberGenerator.Fill(uploadPayload);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/upload")
            {
                Content = new ByteArrayContent(uploadPayload),
            };
            req.Headers.Add("X-File-Name", Uri.EscapeDataString("Тестовый файл.bin"));
            using var resp = await http.SendAsync(req);
            AssertEqual(resp.IsSuccessStatusCode, true, "LAN upload returns HTTP 200");

            var savedFile = Path.Combine(saveDir, "Тестовый файл.bin");
            AssertEqual(File.Exists(savedFile), true, "Uploaded file exists in SaveDirectory");
            var savedBytes = await File.ReadAllBytesAsync(savedFile);
            AssertEqual(savedBytes.SequenceEqual(uploadPayload), true, "Uploaded file matches payload byte-for-byte");

            // 4. Multi-device LAN routing (iPhone -> Android via same URL)
            using (var p1 = new StringContent("{\"id\":\"dev-iphone\",\"name\":\"iPhone 16\",\"platform\":\"iPhone\"}"))
                (await http.PostAsync("/api/presence", p1)).EnsureSuccessStatusCode();
            using (var p2 = new StringContent("{\"id\":\"dev-android\",\"name\":\"Pixel 9\",\"platform\":\"Android\"}"))
                (await http.PostAsync("/api/presence", p2)).EnsureSuccessStatusCode();

            var relayPayload = new byte[64 * 1024 + 19];
            RandomNumberGenerator.Fill(relayPayload);
            using var relayReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload")
            {
                Content = new ByteArrayContent(relayPayload),
            };
            relayReq.Headers.Add("X-File-Name", Uri.EscapeDataString("photo-from-iphone.jpg"));
            relayReq.Headers.Add("X-Sender-Name", Uri.EscapeDataString("iPhone 16"));
            relayReq.Headers.Add("X-Target-Id", "dev-android");
            using var relayResp = await http.SendAsync(relayReq);
            AssertEqual(relayResp.IsSuccessStatusCode, true, "Multi-device LAN upload iPhone -> Android returns HTTP 200");

            var androidInfoJson = await http.GetStringAsync("/api/info?clientId=dev-android");
            AssertEqual(androidInfoJson.Contains("photo-from-iphone.jpg", StringComparison.Ordinal), true, "Target device inbox lists relayed file");
            AssertEqual(androidInfoJson.Contains("iPhone 16", StringComparison.Ordinal), true, "Target device inbox shows sender name");

            // 5. Bidirectional LAN text/link transfer (Host -> Phone & Phone -> Host)
            server.SendHostText("https://afteryester.ru/test-link");
            var phoneInfoJson = await http.GetStringAsync("/api/info?clientId=dev-iphone");
            AssertEqual(phoneInfoJson.Contains("https://afteryester.ru/test-link", StringComparison.Ordinal), true, "Host text/link appears in LAN client inbox");

            DataTransferProgressEvent? receivedTextEv = null;
            server.TransferUpdated += ev => { if (ev.TextContent is not null && ev.Direction == DataTransferDirection.Incoming) receivedTextEv = ev; };
            using (var txtReq = new StringContent("{\"text\":\"Log line 1\\nLog line 2\",\"senderName\":\"iPhone 16\",\"targetId\":\"host\"}"))
                (await http.PostAsync("/api/text", txtReq)).EnsureSuccessStatusCode();
            AssertEqual(receivedTextEv is not null && receivedTextEv.TextContent == "Log line 1\nLog line 2", true, "Incoming text/log from phone arrives at host");
            AssertEqual(receivedTextEv?.SourceDevice, "iPhone 16", "Incoming text preserves sender device name");
        }
        finally
        {
            server.Stop();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task TestPeerDirectTcpEncryptedFileTransferAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ipastudio-p2p-test-" + Guid.NewGuid().ToString("N")[..8]);
        var rxDir = Path.Combine(tempRoot, "rx");
        var txFile = Path.Combine(tempRoot, "Отчёт 2026.dat");
        Directory.CreateDirectory(rxDir);

        var payload = new byte[512 * 1024 + 999];
        RandomNumberGenerator.Fill(payload);
        await File.WriteAllBytesAsync(txFile, payload);

        var sharedKey = RandomNumberGenerator.GetBytes(32);
        using var receiver = new PeerTransferService { DeviceName = "ReceiverPC", SaveDirectory = rxDir };
        using var sender = new PeerTransferService { DeviceName = "SenderPC", SaveDirectory = tempRoot };

        try
        {
            var receivedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver.TransferUpdated += ev =>
            {
                if (ev.Direction == DataTransferDirection.Incoming && ev.State == DataTransferState.Completed && ev.SavedPath is not null)
                    receivedTcs.TrySetResult(ev.SavedPath);
            };

            receiver.StartListening(enableSignaling: false);
            sender.StartListening(enableSignaling: false);

            receiver.PairDirectForTest("SenderPC", "127.0.0.1", sender.LocalTcpPort, sharedKey);
            sender.PairDirectForTest("ReceiverPC", "127.0.0.1", receiver.LocalTcpPort, sharedKey);

            await sender.SendFileAsync(txFile);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var savedPath = await receivedTcs.Task.WaitAsync(timeoutCts.Token);
            AssertEqual(File.Exists(savedPath), true, "Direct TCP peer file saved to disk");

            var rxBytes = await File.ReadAllBytesAsync(savedPath);
            AssertEqual(rxBytes.SequenceEqual(payload), true, "Direct TCP AES-256-GCM transfer matches byte-for-byte");
        }
        finally
        {
            sender.StopListening();
            receiver.StopListening();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task TestPeerLiveSignalingHandshakeAsync()
    {
        using var hostPc = new PeerTransferService { DeviceName = "AlphaPC" };
        using var clientPc = new PeerTransferService { DeviceName = "BetaPC" };

        try
        {
            var incomingReqTcs = new TaskCompletionSource<PeerConnectionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientConnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostConnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            hostPc.IncomingConnectionRequested += req => incomingReqTcs.TrySetResult(req);
            hostPc.StateChanged += (st, name, _) => { if (st == PeerConnectionState.Connected && name is not null) hostConnectedTcs.TrySetResult(name); };
            clientPc.StateChanged += (st, name, _) => { if (st == PeerConnectionState.Connected && name is not null) clientConnectedTcs.TrySetResult(name); };

            hostPc.StartListening(enableSignaling: true);
            await Task.Delay(900); // allow host SSE subscription to open

            await clientPc.ConnectByCodeAsync(hostPc.OwnCode);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var req = await incomingReqTcs.Task.WaitAsync(cts.Token);
            AssertEqual(req.PeerName, "BetaPC", "Live signaling delivered incoming request with exact peer name");

            await hostPc.ApproveIncomingAsync(req, cts.Token);

            var hostPeerName = await hostConnectedTcs.Task.WaitAsync(cts.Token);
            var clientPeerName = await clientConnectedTcs.Task.WaitAsync(cts.Token);
            AssertEqual(hostPeerName, "BetaPC", "Host PC transitioned to Connected with BetaPC");
            AssertEqual(clientPeerName, "AlphaPC", "Client PC transitioned to Connected with AlphaPC");
        }
        catch (HttpRequestException)
        {
            Console.WriteLine("  [SKIP] Live ntfy.sh signaling handshake skipped (no internet).");
        }
        finally
        {
            clientPc.StopListening();
            hostPc.StopListening();
        }
    }

    private static async Task TestPeerPauseResumeAndCancelPreservesSessionAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "IPAStudio-PeerCtrlTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var recvDir = Path.Combine(tempRoot, "recv");
        Directory.CreateDirectory(recvDir);

        using var sender = new PeerTransferService { DeviceName = "SenderPC" };
        using var receiver = new PeerTransferService { DeviceName = "ReceiverPC", SaveDirectory = recvDir };

        try
        {
            var sharedKey = PeerTransferService.DeriveCodeKey("11223344");
            receiver.StartListening(enableSignaling: false);
            sender.StartListening(enableSignaling: false);
            sender.PairDirectForTest("ReceiverPC", "127.0.0.1", receiver.LocalTcpPort, sharedKey);
            receiver.PairDirectForTest("SenderPC", "127.0.0.1", sender.LocalTcpPort, sharedKey);

            // 1. Pause before send, start send, verify it waits while paused, then Resume and verify completion
            var payload = new byte[512 * 1024];
            new Random(77).NextBytes(payload);
            var srcFile = Path.Combine(tempRoot, "pause-test.bin");
            await File.WriteAllBytesAsync(srcFile, payload);

            var recvDone = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver.TransferUpdated += ev =>
            {
                if (ev.Direction == DataTransferDirection.Incoming && ev.State == DataTransferState.Completed && ev.SavedPath is not null)
                    recvDone.TrySetResult(ev.SavedPath);
            };

            sender.PauseTransfer();
            AssertEqual(sender.IsTransferPaused, true, "Sender entered paused state");
            var sendTask = sender.SendFileAsync(srcFile);
            await Task.Delay(120);
            AssertEqual(sendTask.IsCompleted, false, "Transfer stays suspended while paused");

            sender.ResumeTransfer();
            AssertEqual(sender.IsTransferPaused, false, "Sender resumed");
            await sendTask;
            var saved = await recvDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AssertEqual(File.ReadAllBytes(saved).SequenceEqual(payload), true, "Resumed transfer matches byte-for-byte");

            // 2. Pause and CancelActiveTransfers -> cancels cleanly WITHOUT disconnecting the paired session!
            sender.PauseTransfer();
            var cancelledTask = sender.SendFileAsync(srcFile);
            await Task.Delay(80);
            sender.CancelActiveTransfers();

            var wasCancelled = false;
            try { await cancelledTask; }
            catch (OperationCanceledException) { wasCancelled = true; }

            AssertEqual(wasCancelled, true, "CancelActiveTransfers cleanly aborts in-flight send");
            AssertEqual(sender.State, PeerConnectionState.Connected, "Paired PC session stays connected after Cancel");
        }
        finally
        {
            sender.StopListening();
            receiver.StopListening();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static async Task TestMultiUserLanQrFourDevicesAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "IPAStudio-LanMultiTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        using var server = new LocalWebTransferService { SaveDirectory = tempRoot, DeviceName = "StudioPC" };
        try
        {
            server.Start(preferredPort: 0);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

            // Register 3 external devices on the same QR code (two with duplicate default name "iPhone" + one Android)
            foreach (var (id, name, plat) in new[]
            {
                ("c-iph1", "iPhone", "iPhone"),
                ("c-iph2", "iPhone", "iPhone"),
                ("c-and1", "Pixel 9", "Android"),
            })
            {
                using var p = new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(new { id, name, platform = plat }),
                    System.Text.Encoding.UTF8, "application/json");
                var r = await http.PostAsync("/api/presence", p);
                AssertEqual((int)r.StatusCode, 200, $"Registered LAN QR peer {id}");
            }

            // Query /api/info from Android -> must see totalDevices=4 and 3 peers (Host + iPhone + iPhone #2)
            var infoJson = await http.GetStringAsync("/api/info?clientId=c-and1");
            AssertEqual(infoJson.Contains("\"totalDevices\":4"), true, "LAN QR reports 4 total devices (Host + 3 clients)");
            AssertEqual(infoJson.Contains("iPhone #2"), true, "Duplicate iPhone names are disambiguated as 'iPhone #2'");

            // Send text from Android directly to iPhone #2
            using var textBody = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(new { text = "https://afteryester.ru/test", senderName = "Pixel 9", targetId = "c-iph2" }),
                System.Text.Encoding.UTF8, "application/json");
            var textResp = await http.PostAsync("/api/text", textBody);
            AssertEqual((int)textResp.StatusCode, 200, "Multi-user LAN text Android -> iPhone #2 returned 200");

            var iph2Info = await http.GetStringAsync("/api/info?clientId=c-iph2");
            var iph1Info = await http.GetStringAsync("/api/info?clientId=c-iph1");
            AssertEqual(iph2Info.Contains("https://afteryester.ru/test"), true, "iPhone #2 received targeted text");
            AssertEqual(iph1Info.Contains("https://afteryester.ru/test"), false, "iPhone #1 did NOT receive text meant for iPhone #2");
        }
        finally
        {
            server.Stop();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void AssertEqual<T>(T actual, T expected, string testName)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidOperationException($"FAILED: {testName}. Expected '{expected}', got '{actual}'.");
        Console.WriteLine($"  [PASS] {testName}");
    }
}
