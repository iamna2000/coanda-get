using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IdmFake.Core.Tests;

public class DownloadManagerTests
{
    private static Func<EngineOptions> Fast => () => new EngineOptions
    {
        BufferSize = 16 * 1024,
        WriteBlockSize = 64 * 1024,
        MinSplitSize = 64 * 1024,
        RetryBaseDelay = TimeSpan.FromMilliseconds(20),
        RetryMaxDelay = TimeSpan.FromMilliseconds(100),
        CheckpointInterval = TimeSpan.FromMilliseconds(100),
    };

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Hết thời gian chờ điều kiện.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Queue_respects_max_concurrent_downloads()
    {
        var content = TestHttpServer.RandomContent(300_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(5) };
        using var data = new TempDir();
        using var downloads = new TempDir();
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { MaxConcurrentDownloads = 1, ConnectionsPerDownload = 1, DefaultSaveDirectory = downloads.Path });
        using var manager = new DownloadManager(store, engineOptionsFactory: Fast);

        for (int i = 0; i < 3; i++) manager.Add(new AddDownloadRequest { Url = server.Url($"/f{i}.bin") });

        int maxRunning = 0;
        await WaitUntil(() =>
        {
            var snaps = manager.GetSnapshots();
            maxRunning = Math.Max(maxRunning, snaps.Count(s => s.Status is DownloadStatus.Connecting or DownloadStatus.Downloading));
            return snaps.All(s => s.Status == DownloadStatus.Completed);
        });
        Assert.Equal(1, maxRunning);
        Assert.Equal(3, Directory.GetFiles(downloads.Path).Length);
    }

    [Fact]
    public async Task Restart_of_app_resumes_unfinished_download()
    {
        var content = TestHttpServer.RandomContent(1_500_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(10) };
        using var data = new TempDir();
        using var downloads = new TempDir();
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { DefaultSaveDirectory = downloads.Path, ConnectionsPerDownload = 4 });

        Guid id;
        using (var first = new DownloadManager(store, engineOptionsFactory: Fast))
        {
            id = first.Add(new AddDownloadRequest { Url = server.Url("/big.bin") });
            await WaitUntil(() => first.GetSnapshots()[0].Downloaded > 300_000);
            await first.ShutdownAsync();
        }
        server.ChunkDelay = TimeSpan.Zero;

        using var second = new DownloadManager(new StateStore(data.Path), engineOptionsFactory: Fast);
        second.LoadSaved();
        await WaitUntil(() => second.GetSnapshots().Single().Status == DownloadStatus.Completed);
        Assert.Equal(id, second.GetSnapshots().Single().Id);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(downloads.Path, "big.bin")));
    }

    [Fact]
    public async Task Remove_deletes_partial_file_but_keeps_completed_one()
    {
        var content = TestHttpServer.RandomContent(200_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(20) };
        using var data = new TempDir();
        using var downloads = new TempDir();
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { DefaultSaveDirectory = downloads.Path, ConnectionsPerDownload = 1 });
        using var manager = new DownloadManager(store, engineOptionsFactory: Fast);

        var partial = manager.Add(new AddDownloadRequest { Url = server.Url("/p.bin") });
        await WaitUntil(() => manager.GetSnapshots().Single().Downloaded > 0);
        await manager.RemoveAsync(partial);
        Assert.Empty(Directory.GetFiles(downloads.Path));

        server.ChunkDelay = TimeSpan.Zero;
        var done = manager.Add(new AddDownloadRequest { Url = server.Url("/d.bin") });
        await WaitUntil(() => manager.GetSnapshots().Single().Status == DownloadStatus.Completed);
        await manager.RemoveAsync(done);
        Assert.True(File.Exists(Path.Combine(downloads.Path, "d.bin")));
        Assert.Empty(manager.GetSnapshots());
    }

    private static Func<EngineOptions> FastWithDisk(Func<string, (DriveSpace, IReadOnlyList<DriveSpace>)?> disk) => () =>
    {
        var o = Fast();
        o.DiskSpaceProvider = disk;
        return o;
    };

    [Fact]
    public async Task Change_folder_moves_partial_file_and_resumes_without_refetching()
    {
        var content = TestHttpServer.RandomContent(1_500_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(10), ContentDispositionName = "game.rar" };
        using var data = new TempDir();
        using var oldDir = new TempDir();
        using var newDir = new TempDir();
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { DefaultSaveDirectory = oldDir.Path, ConnectionsPerDownload = 4 });
        using var manager = new DownloadManager(store, engineOptionsFactory: Fast);

        var id = manager.Add(new AddDownloadRequest { Url = server.Url() });
        await WaitUntil(() => manager.GetSnapshots()[0].Downloaded > 300_000);
        // Đang tải vẫn đổi được: phải tự dừng, chuyển rồi tải tiếp.
        await manager.ChangeSaveDirectoryAsync(id, newDir.Path);
        long movedProgress = manager.GetSnapshots()[0].Downloaded;
        server.ResetCounters();
        server.ChunkDelay = TimeSpan.Zero;

        await WaitUntil(() => manager.GetSnapshots()[0].Status == DownloadStatus.Completed);
        var snap = manager.GetSnapshots()[0];
        Assert.Equal(newDir.Path, snap.SaveDirectory);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(newDir.Path, "game.rar")));
        Assert.Empty(Directory.GetFiles(oldDir.Path));
        Assert.True(server.BytesServed < (content.Length - movedProgress) * 1.5,
            $"không được tải lại phần đã chuyển: đã gửi {server.BytesServed}, còn thiếu {content.Length - movedProgress}");
    }

    [Fact]
    public async Task Change_folder_renames_when_name_taken_in_new_folder()
    {
        var content = TestHttpServer.RandomContent(400_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(20), ContentDispositionName = "a.zip" };
        using var data = new TempDir();
        using var oldDir = new TempDir();
        using var newDir = new TempDir();
        File.WriteAllText(Path.Combine(newDir.Path, "a.zip"), "tep cu");
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { DefaultSaveDirectory = oldDir.Path, ConnectionsPerDownload = 1 });
        using var manager = new DownloadManager(store, engineOptionsFactory: Fast);

        var id = manager.Add(new AddDownloadRequest { Url = server.Url() });
        await WaitUntil(() => manager.GetSnapshots()[0].Downloaded > 0);
        await manager.PauseAsync(id);
        await manager.ChangeSaveDirectoryAsync(id, newDir.Path);

        var snap = manager.GetSnapshots()[0];
        Assert.Equal("a (1).zip", snap.FileName);
        Assert.Equal(DownloadStatus.Paused, snap.Status);
        Assert.True(File.Exists(Path.Combine(newDir.Path, "a (1).zip.idmpart")));
        Assert.Equal("tep cu", File.ReadAllText(Path.Combine(newDir.Path, "a.zip")));
    }

    [Fact]
    public async Task Change_folder_refuses_drive_without_space_and_keeps_everything()
    {
        var content = TestHttpServer.RandomContent(400_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(20), ContentDispositionName = "b.bin" };
        using var data = new TempDir();
        using var oldDir = new TempDir();
        using var newDir = new TempDir();
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { DefaultSaveDirectory = oldDir.Path, ConnectionsPerDownload = 1 });
        // Ổ của thư mục cũ đủ chỗ; thư mục mới giả như nằm trên ổ X: gần đầy.
        var small = new DriveSpace(@"X:\", 1000);
        var big = new DriveSpace(@"C:\", long.MaxValue / 2);
        using var manager = new DownloadManager(store, engineOptionsFactory: FastWithDisk(dir =>
            dir.StartsWith(newDir.Path, StringComparison.OrdinalIgnoreCase) ? (small, new[] { small, big }) : (big, new[] { small, big })));

        var id = manager.Add(new AddDownloadRequest { Url = server.Url() });
        await WaitUntil(() => manager.GetSnapshots()[0].Downloaded > 0);
        await manager.PauseAsync(id);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ChangeSaveDirectoryAsync(id, newDir.Path));

        Assert.Contains("Không đủ chỗ trống", ex.Message);
        var snap = manager.GetSnapshots()[0];
        Assert.Equal(oldDir.Path, snap.SaveDirectory);
        Assert.True(File.Exists(Path.Combine(oldDir.Path, "b.bin.idmpart")));
        Assert.Empty(Directory.GetFiles(newDir.Path));
    }

    [Fact]
    public async Task Change_folder_refuses_completed_download()
    {
        using var server = new TestHttpServer(TestHttpServer.RandomContent(1000));
        using var data = new TempDir();
        using var dir = new TempDir();
        var store = new StateStore(data.Path);
        store.SaveSettings(new ManagerSettings { DefaultSaveDirectory = dir.Path });
        using var manager = new DownloadManager(store, engineOptionsFactory: Fast);
        var id = manager.Add(new AddDownloadRequest { Url = server.Url() });
        await WaitUntil(() => manager.GetSnapshots()[0].Status == DownloadStatus.Completed);

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ChangeSaveDirectoryAsync(id, Path.GetTempPath()));
    }

    [Fact]
    public void Rejects_non_http_links()
    {
        using var data = new TempDir();
        using var manager = new DownloadManager(new StateStore(data.Path));
        Assert.Throws<ArgumentException>(() => manager.Add(new AddDownloadRequest { Url = "file:///C:/Windows/win.ini" }));
    }
}

public class BrowserBridgeServerTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public async Task Accepts_extension_request_and_rejects_web_page()
    {
        var received = new List<BridgeDownloadRequest>();
        int port = FreePort();
        using var bridge = new BrowserBridgeServer(port, r => { lock (received) received.Add(r); return Task.CompletedTask; });
        bridge.Start();
        using var http = new HttpClient();

        HttpRequestMessage Make(string? header, string? origin)
        {
            var m = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/download")
            {
                Content = new StringContent("{\"url\":\"https://example.com/a.zip\",\"cookies\":\"s=1\"}", Encoding.UTF8, "application/json"),
            };
            if (header != null) m.Headers.Add(BridgeRequestValidator.ClientHeader, header);
            if (origin != null) m.Headers.Add("Origin", origin);
            return m;
        }

        var ok = await http.SendAsync(Make("extension", "chrome-extension://abcdef"));
        var noHeader = await http.SendAsync(Make(null, null));
        var webPage = await http.SendAsync(Make("extension", "https://evil.example"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, webPage.StatusCode);
        var only = Assert.Single(received);
        Assert.Equal("https://example.com/a.zip", only.Url);
        Assert.Equal("s=1", only.Cookies);
    }
}
