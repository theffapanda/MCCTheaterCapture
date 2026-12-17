using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MCCTheaterCapture;

internal static class Program
{
    private static int checks;
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "mcc-update-tests-" + Guid.NewGuid().ToString("N"));
    private static void Check(bool condition, string message)
    { if (!condition) throw new Exception("FAIL " + message); checks++; Console.WriteLine("PASS " + message); }

    /// <summary>Stands in for GitHub: serves one release, with optional dropped connections.</summary>
    private sealed class FakeGitHub(string version, string asset, byte[] content) : HttpMessageHandler
    {
        public bool Offline; public int Drops, Downloads; public string? Digest; public List<long> Starts = new(); public Action? OnDownload;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (Offline) throw new HttpRequestException("offline");
            if (request.RequestUri!.Host == "api.github.com")
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(Release(version, asset, content.Length, Digest ?? Hash(content))) });
            Downloads++; OnDownload?.Invoke();
            long start = request.Headers.Range?.Ranges.First().From ?? 0; Starts.Add(start);
            int end = Drops-- > 0 ? (int)(start + (content.Length - start) / 2) : content.Length;
            // No length header, so a dropped connection looks like an early end of data.
            var response = new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(content[(int)start..end])) };
            if (start > 0) response.Content.Headers.ContentRange = new(start, content.Length - 1, content.Length);
            return Task.FromResult(response);
        }
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    private static string Release(string version, string asset, long size, string hash, bool prerelease = false, string host = "https://github.com/theffapanda/MCCTheaterCapture/releases/download/") =>
        JsonSerializer.Serialize(new { tag_name = "v" + version, draft = false, prerelease, assets = new[] { new { name = asset, state = "uploaded", size, digest = "sha256:" + hash, browser_download_url = host + "v" + version + "/" + asset } } });
    private static UpdateRelease? Parse(string json, InstallKind kind) => AppUpdater.ParseRelease(JsonDocument.Parse(json).RootElement, kind);

    private static byte[] Package()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Environment.ProcessPath!, "MCCTheaterCapture/MCCTheaterCapture.exe");
            foreach (string name in new[] { "web/home.html", "native/NativeReplayBackend.exe", "WebView2Runtime/msedgewebview2.exe", "tools/ffmpeg.exe", "UserData/settings.json" })
                using (var writer = new StreamWriter(zip.CreateEntry("MCCTheaterCapture/" + name).Open())) writer.Write("new");
        }
        return memory.ToArray();
    }

    private static UpdatePaths Installation(string name, string executable = "MCCTheaterCapture.exe")
    {
        string folder = Path.Combine(Root, name);
        foreach (string file in new[] { executable, "web/home.html", "native/NativeReplayBackend.exe", "WebView2Runtime/msedgewebview2.exe", "tools/ffmpeg.exe", "tools/my-notes.txt", "UserData/settings.json" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), "old");
        }
        return new UpdatePaths(Path.Combine(folder, executable));
    }
    private static AppUpdater Updater(UpdatePaths paths, InstallKind kind, HttpMessageHandler server, string current = "1.0.0", Func<bool>? busy = null) =>
        new(new Version(current), kind, paths.Executable, busy ?? (() => false), null, server) { Pause = TimeSpan.FromMilliseconds(5) };
    private static string Text(UpdatePaths paths, string name) => File.ReadAllText(Path.Combine(paths.Install, name));
    private static async Task<bool> Rejected(AppUpdater updater)
    { try { await updater.CheckOnce(default); return false; } catch (InvalidDataException) { return updater.Status.Phase != UpdatePhase.Ready; } }

    public static async Task Main()
    {
        try
        {
            string zip = "MCCTheaterCapture.zip", exe = "MCCTheaterCapture.exe", hash = new('a', 64);
            Check(Parse(Release("2.0.0", zip, 5, hash), InstallKind.Folder)?.Version == new Version(2, 0, 0), "Release with the matching asset is accepted");
            Check(Parse(Release("2.0.0", zip, 5, hash), InstallKind.SingleFile) == null, "Release without this build's asset is ignored");
            Check(Parse(Release("2.0.0", zip, 5, hash, prerelease: true), InstallKind.Folder) == null, "Prerelease is ignored");
            Check(Parse(Release("2.0.0", zip, 5, ""), InstallKind.Folder) == null, "Release without a checksum is ignored");
            Check(Parse(Release("2.0.0", zip, 5, hash, host: "https://example.com/"), InstallKind.Folder) == null, "Download from another site is ignored");

            byte[] package = Package();
            var same = new FakeGitHub("2.0.0", zip, package);
            var currentUpdater = Updater(Installation("current"), InstallKind.Folder, same, "2.0.0");
            await currentUpdater.CheckOnce(default);
            Check(currentUpdater.Status.Phase == UpdatePhase.Idle && same.Downloads == 0, "Same version downloads nothing");
            currentUpdater = Updater(Installation("newer"), InstallKind.Folder, same, "2.1.0"); await currentUpdater.CheckOnce(default);
            Check(currentUpdater.Status.Phase == UpdatePhase.Idle && same.Downloads == 0, "Newer local version is never downgraded");

            var paths = Installation("folder"); var server = new FakeGitHub("2.0.0", zip, package) { Drops = 2 };
            var updater = Updater(paths, InstallKind.Folder, server); await updater.CheckOnce(default);
            Check(updater.Status is { Phase: UpdatePhase.Ready, Version: "2.0.0" } && server.Starts.Count == 3 && server.Starts[2] > server.Starts[1] && server.Starts[1] > 0, "Dropped download resumes where it stopped");
            Check(Text(paths, "web/home.html") == "old", "Staging changes nothing that is installed");
            server.Offline = true; updater = Updater(paths, InstallKind.Folder, server); await updater.CheckOnce(default);
            Check(updater.Status.Phase == UpdatePhase.Ready, "Staged update is offered again while offline");

            File.SetAttributes(Path.Combine(paths.Install, "tools", "ffmpeg.exe"), FileAttributes.ReadOnly);
            string locked = Path.Combine(paths.Install, "native", "NativeReplayBackend.exe");
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                try { UpdateInstaller.Install(paths); Check(false, "Locked file stops the install"); } catch (IOException) { }
            Check(new[] { exe, "web/home.html", "native/NativeReplayBackend.exe", "WebView2Runtime/msedgewebview2.exe", "tools/ffmpeg.exe" }.All(f => Text(paths, f) == "old"), "Failed install restores every file");
            updater = Updater(paths, InstallKind.Folder, server); await updater.CheckOnce(default);
            Check(updater.Status is { Phase: UpdatePhase.Ready, Message.Length: > 0 }, "Failed install is reported and can be retried");

            UpdateInstaller.Install(paths);
            Check(new[] { "web/home.html", "native/NativeReplayBackend.exe", "WebView2Runtime/msedgewebview2.exe", "tools/ffmpeg.exe" }.All(f => Text(paths, f) == "new"), "Retry installs the new files");
            Check(Text(paths, "UserData/settings.json") == "old" && Text(paths, "tools/my-notes.txt") == "old", "User data and unrelated files are untouched");
            Check(File.ReadAllText(Path.Combine(paths.Backup, "web/home.html")) == "old", "Previous version is kept until the new one opens");
            updater = Updater(paths, InstallKind.Folder, server, "2.0.0");
            try { await updater.CheckOnce(default); } catch (HttpRequestException) { }
            Check(!Directory.Exists(paths.Root), "Opening the new version removes the previous one, read-only files included");

            var bad = new FakeGitHub("2.0.0", zip, package) { Digest = hash }; paths = Installation("checksum");
            Check(await Rejected(Updater(paths, InstallKind.Folder, bad)) && !File.Exists(paths.Marker), "Damaged download is rejected");
            Check(await Rejected(Updater(Installation("mislabelled"), InstallKind.Folder, new FakeGitHub("3.0.0", zip, package))), "Release containing another version is rejected");

            bool busy = false; int waits = 0; paths = Installation("busy");
            server = new FakeGitHub("2.0.0", zip, package) { OnDownload = () => { if (waits == 0) busy = true; } };
            updater = Updater(paths, InstallKind.Folder, server, busy: () => { if (busy && ++waits > 5) busy = false; return busy; });
            await updater.CheckOnce(default);
            Check(waits > 5 && server.Downloads == 2 && updater.Status.Phase == UpdatePhase.Ready, "Download pauses for a running job, then finishes");

            byte[] app = File.ReadAllBytes(Environment.ProcessPath!); paths = Installation("single", "Theater (1).exe");
            updater = Updater(paths, InstallKind.SingleFile, new FakeGitHub("2.0.0", exe, app)); await updater.CheckOnce(default);
            UpdateInstaller.Install(paths);
            Check(Hash(File.ReadAllBytes(paths.Executable)) == Hash(app) && !File.Exists(Path.Combine(paths.Install, exe)), "Single executable keeps the name the user gave it");

            Check(UpdateInstaller.Kept(new[] { "--film", "a.film", "--data-dir", "D:\\Data", "--report", "r.json" }).SequenceEqual(new[] { "--data-dir", "D:\\Data" }), "Restart keeps folders but not one-off actions");

            string bundles = Path.Combine(Root, ".net", "MCCTheaterCapture");
            foreach (string name in new[] { "current", "old", "open", "fresh" })
            {
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(bundles, name)).FullName, "app.dll"), name);
                if (name != "fresh") Directory.SetCreationTimeUtc(Path.Combine(bundles, name), DateTime.UtcNow.AddDays(-1));
            }
            using (File.OpenRead(Path.Combine(bundles, "open", "app.dll"))) AppUpdater.DeleteOldExtractions(Path.Combine(bundles, "current") + Path.DirectorySeparatorChar);
            Check(Directory.GetDirectories(bundles).Select(Path.GetFileName).Order().SequenceEqual(new[] { "current", "fresh", "open" }), "Only unused older extractions are removed");

            bundles = Path.Combine(Root, ".net", "My Theater");
            foreach (string name in new[] { "current", "old", "other-program" })
            {
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(bundles, name)).FullName, name == "other-program" ? "other.dll" : "MCCTheaterCapture.dll"), name);
                Directory.SetCreationTimeUtc(Path.Combine(bundles, name), DateTime.UtcNow.AddDays(-1));
            }
            AppUpdater.DeleteOldExtractions(Path.Combine(bundles, "current"));
            Check(Directory.GetDirectories(bundles).Select(Path.GetFileName).Order().SequenceEqual(new[] { "current", "other-program" }), "A renamed app cleans up only its own extractions");
            Console.WriteLine($"{checks} checks passed.");
        }
        finally { try { Directory.Delete(Root, true); } catch (IOException) { } }
    }
}
