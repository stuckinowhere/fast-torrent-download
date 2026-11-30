using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using FastTorrentDownload.Models;
using FastTorrentDownload.Services;
using FastTorrentDownload.ViewModels;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;

internal static class LiveTransferCheck
{
    public static async Task RunAsync(bool complete)
    {
        var root = Path.Combine(Path.GetTempPath(), "fast-torrent-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var tracker = new TcpListener(IPAddress.Loopback, 0);
        tracker.Start();
        var trackerUri = new Uri($"http://127.0.0.1:{((IPEndPoint)tracker.LocalEndpoint).Port}/announce");
        var clients = new List<TcpClient>();
        var metadataSeedPort = 0;
        var servingMetadata = complete;
        var server = HoldTrackerRequestsAsync();
        try
        {
            const int pieceLength = 16_384;
            var data = RandomNumberGenerator.GetBytes(complete ? 1_000_123 : 8_000_123);
            var hashes = Enumerable.Range(0, (data.Length + pieceLength - 1) / pieceLength)
                .SelectMany(index => SHA1.HashData(data.AsSpan(index * pieceLength, Math.Min(pieceLength, data.Length - index * pieceLength)))).ToArray();
            var encoded = new BEncodedDictionary
            {
                ["info"] = new BEncodedDictionary
                {
                    ["name"] = new BEncodedString("loopback.bin"), ["length"] = new BEncodedNumber(data.Length),
                    ["piece length"] = new BEncodedNumber(pieceLength), ["pieces"] = new BEncodedString(hashes)
                }
            };
            var source = Path.Combine(root, "loopback.torrent");
            await File.WriteAllBytesAsync(source, encoded.Encode());
            var seedFolder = Path.Combine(root, "seed");
            Directory.CreateDirectory(seedFolder);
            // Rate limits do not apply on loopback, so a full seed finishes the transfer within a second. For the
            // manual-removal run the seed holds only the first half: the download can never complete on its own,
            // and Remove is tested instead of the automatic completion racing it.
            var seedData = data.ToArray();
            if (!complete) Array.Clear(seedData, seedData.Length / 2, seedData.Length - seedData.Length / 2);
            await File.WriteAllBytesAsync(Path.Combine(seedFolder, "loopback.bin"), seedData);
            using var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var seedPort = ((IPEndPoint)port.LocalEndpoint).Port;
            metadataSeedPort = seedPort;
            port.Stop();
            using var seedEngine = new ClientEngine(Settings(Path.Combine(root, "seed-cache"), seedPort));
            var seed = await seedEngine.AddAsync(Torrent.Load(source), seedFolder, new TorrentSettingsBuilder
            {
                AllowDht = false, AllowPeerExchange = false, CreateContainingDirectory = false
            }.ToSettings());
            await seed.HashCheckAsync(autoStart: true);
            await UntilAsync(() => complete ? seed.State == TorrentState.Seeding : seed.State == TorrentState.Downloading && seed.PartialProgress >= 49);

            var paths = new AppPaths(Path.Combine(root, "download-state"));
            paths.EnsureDirectories();
            using var downloadEngine = new ClientEngine(Settings(paths.CacheDirectory, null, 128 * 1024));
            var service = new TorrentEngineService(paths);
            typeof(TorrentEngineService).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, downloadEngine);
            var input = complete
                ? new MagnetLink(Torrent.Load(source).InfoHashes, "loopback.bin", [trackerUri.AbsoluteUri]).ToV1String()
                : source;
            var preview = await service.PrepareAddAsync(input, Path.Combine(root, "download"), timeout.Token);
            servingMetadata = false;
            Require(downloadEngine.Torrents.Single().State == TorrentState.Stopped,
                "Preview must not start a payload download.");
            Require(!Directory.Exists(Path.Combine(root, "download")),
                "Preview created the download folder before the user confirmed the selection.");
            await service.CommitAddAsync(preview, ["loopback.bin"], startImmediately: false);
            var manager = downloadEngine.Torrents.Single();
            var downloadedPath = manager.Files.Single().FullPath;
            var viewModel = new MainViewModel(service, new SettingsStore(paths), new ReleaseUpdateService());
            await viewModel.RefreshAsync();
            viewModel.SelectedTorrent = viewModel.Torrents.Single();
            await viewModel.StartSelectedAsync();
            await UntilAsync(() => manager.State is TorrentState.Downloading or TorrentState.Seeding);
            await viewModel.RefreshAsync();
            await manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{seedPort}")));
            await UntilAsync(() => TorrentEngineService.GetSelectedBytes(manager).Verified >= pieceLength);
            await manager.TrackerManager.AddTrackerAsync(trackerUri);
            var row = viewModel.SelectedTorrent;
            var watch = Stopwatch.StartNew();
            var pause = viewModel.PauseTorrentAsync(preview.Id);
            Require(row.IsBusy && !row.CanAct, "Pause did not immediately mark the row busy.");
            await UntilAsync(() => manager.State == TorrentState.Stopping);
            await viewModel.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(1));
            Require(row.StateLabel == "Stopping…", "The row did not keep its operation state during refresh.");
            await viewModel.PauseTorrentAsync(preview.Id); // Duplicate input must be ignored.
            await pause.WaitAsync(TimeSpan.FromSeconds(8));
            Require(watch.Elapsed < TimeSpan.FromSeconds(8) && manager.State == TorrentState.Stopped, $"Pause did not finish correctly: {manager.State}, elapsed={watch.Elapsed}.");
            Require(clients.Count > 0, "The stalled tracker was not exercised.");
            Require(File.Exists(downloadedPath), "Pause lost the downloaded file.");

            await viewModel.StartSelectedAsync();
            await UntilAsync(() => manager.State is TorrentState.Downloading or TorrentState.Seeding);
            await manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{seedPort}")));
            if (complete)
            {
                var finishing = Stopwatch.StartNew();
                while (viewModel.Torrents.Count > 0)
                {
                    if (finishing.Elapsed > TimeSpan.FromSeconds(20))
                    {
                        var peers = await manager.GetPeersAsync();
                        var stuck = viewModel.Torrents.Single();
                        throw new InvalidOperationException($"The completed torrent did not leave the queue: mgrState={manager.State}, progress={manager.PartialProgress:0.0}, " +
                            $"peers={peers.Count(peer => peer.IsConnected)}, rowState={stuck.State}, rowOp={stuck.Operation}, rowBusy={stuck.IsBusy}, " +
                            $"activity={string.Join(" | ", viewModel.Activity.Take(3).Select(entry => entry.Message))}");
                    }

                    await Task.Delay(50);
                    await viewModel.RefreshAsync();
                }
                Require((await File.ReadAllBytesAsync(downloadedPath)).SequenceEqual(data), "The completed transfer is corrupt.");
                // The row leaves the queue when the torrent is removed; the completion is queued a moment later, once the
                // removal has been saved, and the window's next refresh announces it.
                for (var wait = 0; wait < 40 && viewModel.Notification?.Message.StartsWith("Completed") != true; wait++)
                {
                    await Task.Delay(50);
                    await viewModel.RefreshAsync();
                }

                Require(viewModel.Notification?.Message.StartsWith("Completed") == true, $"The completion notification is missing: {viewModel.Notification?.Message ?? "none"}.");
            }
            else
            {
                await UntilAsync(() => TorrentEngineService.GetSelectedBytes(manager).Verified >= pieceLength * 2);
                Require(manager.PartialProgress < 100, "The transfer completed before the manual removal could be tested.");
                await viewModel.RefreshAsync(waitForPending: true);
                watch.Restart();
                var removal = viewModel.RemoveSelectedAsync();
                await UntilAsync(() => manager.State == TorrentState.Stopping);
                await viewModel.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(1));
                await viewModel.RemoveSelectedAsync(); // Repeated clicks must not enqueue more work.
                await removal.WaitAsync(TimeSpan.FromSeconds(8));
                Require(watch.Elapsed < TimeSpan.FromSeconds(8) && viewModel.Torrents.Count == 0, $"The tracker blocked removal: elapsed={watch.Elapsed}, count={viewModel.Torrents.Count}, mgrState={manager.State}, progress={manager.PartialProgress:0.0}, rowState={row.State}, rowOp={row.Operation}, rowBusy={row.IsBusy}");
                Require(File.Exists(downloadedPath), "Removal deleted the payload.");
                using var disk = File.OpenRead(downloadedPath);
                for (var piece = 0; piece < manager.Bitfield.Length; piece++)
                {
                    if (!manager.Bitfield[piece]) continue;
                    var buffer = new byte[Math.Min(pieceLength, data.Length - piece * pieceLength)];
                    disk.Position = piece * pieceLength;
                    await disk.ReadExactlyAsync(buffer);
                    Require(buffer.AsSpan().SequenceEqual(data.AsSpan(piece * pieceLength, buffer.Length)), "A verified piece was damaged.");
                }
            }
            Require(((BEncodedList)BEncodedValue.Decode<BEncodedDictionary>(await File.ReadAllBytesAsync(paths.EngineStateFile))["Torrents"]).Count == 0, "Removal was not persisted.");
            Console.WriteLine($"PASS live loopback transfer, stalled-tracker pause and {(complete ? "automatic completion" : "manual removal")}, responsive refresh and file integrity");
        }
        finally
        {
            timeout.Cancel();
            tracker.Stop();
            await server;
            foreach (var client in clients) client.Dispose();
            Directory.Delete(root, recursive: true);
        }

        async Task HoldTrackerRequestsAsync()
        {
            try
            {
                while (!timeout.IsCancellationRequested)
                {
                    var client = await tracker.AcceptTcpClientAsync(timeout.Token);
                    if (!servingMetadata)
                    {
                        clients.Add(client);
                        continue;
                    }

                    using (client)
                    {
                        var stream = client.GetStream();
                        using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                        var peers = new byte[] { 127, 0, 0, 1, (byte)(metadataSeedPort >> 8), (byte)metadataSeedPort };
                        var body = new BEncodedDictionary
                        {
                            ["interval"] = new BEncodedNumber(60),
                            ["peers"] = new BEncodedString(peers)
                        }.Encode();
                        var headers = System.Text.Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, timeout.Token);
                        await stream.WriteAsync(body, timeout.Token);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) when (timeout.IsCancellationRequested) { }
        }
        async Task UntilAsync(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(25, timeout.Token);
        }
    }

    private static EngineSettings Settings(string cache, int? listenPort, int downloadLimit = 0) => new EngineSettingsBuilder
    {
        CacheDirectory = cache, DhtEndPoint = null, AllowLocalPeerDiscovery = false, AllowPortForwarding = false,
        MaximumDownloadRate = downloadLimit,
        // MonoTorrent 3.0.3 waits 10 s, then 30 s, before redialling a peer whose connection attempt failed. After the
        // pause the single seed is redialled while the old connection is still closing, and that first attempt can
        // fail; with one peer and a test budget of seconds the default delays read as a hang.
        ConnectionRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
        ListenEndPoints = listenPort is { } port ? new Dictionary<string, IPEndPoint> { ["ipv4"] = new(IPAddress.Loopback, port) } : new()
    }.ToSettings();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
