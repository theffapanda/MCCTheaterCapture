using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace MCCTheaterCapture;

internal enum InstallKind { SingleFile, Folder }
internal enum UpdatePhase { Idle, Downloading, Ready, Manual }
internal sealed record UpdateStatus(UpdatePhase Phase, string Version = "", int Percent = 0, string Message = "");
internal sealed record UpdateRelease(Version Version, string AssetUrl, long Size, string Sha256);

/// <summary>
/// Finds, downloads and stages releases. Nothing installed changes until UpdateInstaller runs.
/// Staged files live in one folder inside the install folder, so the final swap is only renames.
/// </summary>
internal sealed class AppUpdater
{
    internal const string ReleasePage = "https://github.com/theffapanda/MCCTheaterCapture/releases/latest";
    private const string Feed = "https://api.github.com/repos/theffapanda/MCCTheaterCapture/releases/latest";
    private const string AssetPrefix = "https://github.com/theffapanda/MCCTheaterCapture/releases/download/";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private readonly Version current;
    private readonly Uri feed;
    private readonly Func<bool> busy;
    private readonly HttpClient http;

    internal UpdateStatus Status { get; private set; } = new(UpdatePhase.Idle);
    internal UpdatePaths Paths { get; }
    internal InstallKind Kind { get; }
    internal event Action<UpdateStatus>? Changed;
    internal event Action<string>? Log;
    /// <summary>How often to look again while a job is running, and the base delay between retries.</summary>
    internal TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(2);

    internal AppUpdater(Version current, InstallKind kind, string executable, Func<bool> busy, Uri? feed = null, HttpMessageHandler? handler = null)
    {
        this.current = Normalize(current); Kind = kind; this.busy = busy; this.feed = feed ?? new Uri(Feed);
        Paths = new UpdatePaths(executable);
        http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MCCTheaterCapture", this.current.ToString(3)));
    }

    /// <summary>Null for development builds, which carry version 0.0.0 and never update themselves.</summary>
    internal static AppUpdater? Create(string[] args, Func<bool> busy)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        if (version == null || Normalize(version) == new Version(0, 0, 0) || Environment.ProcessPath is not string executable) return null;
        // Scripted sessions must behave the same from start to finish.
        if (args.Contains("--film") || args.Contains("--auto-close-seconds")) return null;
        Uri? feed = null;
        int index = Array.IndexOf(args, "--update-feed");
        // Test hook: only a server on this computer can stand in for GitHub.
        if (index >= 0 && (index + 1 >= args.Length || !Uri.TryCreate(args[index + 1], UriKind.Absolute, out feed) || !feed.IsLoopback)) return null;
#if SINGLE_FILE_BUILD
        return new AppUpdater(version, InstallKind.SingleFile, executable, busy, feed);
#else
        return new AppUpdater(version, InstallKind.Folder, executable, busy, feed);
#endif
    }

    private static Version Normalize(Version value) => new(value.Major, value.Minor, Math.Max(0, value.Build));

    internal async Task Run(CancellationToken cancel)
    {
        while (true)
        {
            try { await CheckOnce(cancel); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // Offline, rate limited or a bad download: stay quiet and try again later.
                Log?.Invoke(error.GetType().Name + ": " + error.Message);
                Set(new(UpdatePhase.Idle));
            }
            if (Status.Phase == UpdatePhase.Ready) return;
            try { await Task.Delay(CheckInterval, cancel); } catch (OperationCanceledException) { return; }
        }
    }

    internal async Task CheckOnce(CancellationToken cancel)
    {
        var staged = ReadStaged();
        // The app has opened after an update, or is already newer than the staged files.
        if (File.Exists(Paths.Installed) || staged != null && staged <= current)
        {
            staged = null;
            await DeleteUpdateFiles(cancel);
        }
        UpdateRelease? latest = null;
        try { latest = await FetchLatest(cancel); }
        catch (Exception error) when (staged != null && !cancel.IsCancellationRequested) { Log?.Invoke(error.Message); }
        if (staged != null && (latest == null || latest.Version <= staged)) { SetReady(staged); return; }
        if (latest == null || latest.Version <= current) { Set(new(UpdatePhase.Idle)); return; }
        string version = latest.Version.ToString(3);
        if (!Paths.CanWrite())
        {
            Set(new(UpdatePhase.Manual, version, 0, "The app can't write to its own folder. Download the new version from GitHub."));
            return;
        }
        // A ZIP needs room for the download, the unpacked copy and its installer; an executable only for itself.
        long needed = Kind == InstallKind.SingleFile ? latest.Size + (256L << 20) : latest.Size * 4;
        if (new DriveInfo(Path.GetPathRoot(Paths.Install)!).AvailableFreeSpace < needed)
        {
            Set(new(UpdatePhase.Manual, version, 0, $"Updating needs {needed / 1e9:F1} GB of free space on this drive."));
            return;
        }
        string download = await Download(latest, cancel);
        while (busy()) await Task.Delay(Pause, cancel);
        await Task.Run(() => Stage(download, latest.Version), cancel);
        SetReady(latest.Version);
    }

    private async Task<UpdateRelease?> FetchLatest(CancellationToken cancel)
    {
        using var response = await http.GetAsync(feed, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return ParseRelease(json.RootElement, Kind, feed.IsLoopback);
    }

    internal static UpdateRelease? ParseRelease(JsonElement release, InstallKind kind, bool loopback = false)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        string wanted = kind == InstallKind.SingleFile ? "MCCTheaterCapture.exe" : "MCCTheaterCapture.zip";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != wanted || asset.GetProperty("state").GetString() != "uploaded") continue;
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            string digest = asset.TryGetProperty("digest", out var value) ? value.GetString() ?? "" : "";
            bool trusted = url.StartsWith(AssetPrefix, StringComparison.Ordinal) ||
                loopback && Uri.TryCreate(url, UriKind.Absolute, out var local) && local.IsLoopback;
            // Without a checksum the download cannot be verified, so it is not offered.
            if (!trusted || !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71) return null;
            return new(Normalize(version), url, asset.GetProperty("size").GetInt64(), digest[7..].ToLowerInvariant());
        }
        return null;
    }

    private async Task<string> Download(UpdateRelease release, CancellationToken cancel)
    {
        string version = release.Version.ToString(3), partial = Path.Combine(Paths.Root, release.Sha256 + ".partial");
        foreach (string stale in Directory.GetFiles(Paths.Root, "*.partial"))
            if (!stale.Equals(partial, StringComparison.OrdinalIgnoreCase)) File.Delete(stale);
        int failures = 0;
        while (true)
        {
            long have = Length(partial);
            if (have > release.Size) { File.Delete(partial); have = 0; }
            if (have == release.Size) break;
            // Recordings and exports get the whole disk and network. The download resumes where it stopped.
            while (busy()) await Task.Delay(Pause, cancel);
            Set(new(UpdatePhase.Downloading, version, (int)(have * 100 / release.Size)));
            try { await DownloadSome(release, partial, have, version, cancel); }
            catch (Exception error) when (!cancel.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
            {
                failures = Length(partial) > have ? 1 : failures + 1;
                if (failures >= 5) throw;
                await Task.Delay(Pause * failures, cancel);
            }
        }
        string actual = await Task.Run(() =>
        {
            using var file = File.OpenRead(partial);
            return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        }, cancel);
        if (actual == release.Sha256) return partial;
        File.Delete(partial);
        throw new InvalidDataException("The downloaded update did not match its checksum.");
    }

    private static long Length(string file) => File.Exists(file) ? new FileInfo(file).Length : 0;

    private async Task DownloadSome(UpdateRelease release, string partial, long have, string version, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, release.AssetUrl);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        bool resumed = response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == have;
        await using var source = await response.Content.ReadAsStreamAsync(cancel);
        await using var target = new FileStream(partial, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read);
        long total = resumed ? have : 0;
        var buffer = new byte[1 << 17];
        while (!busy())
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stall.CancelAfter(TimeSpan.FromSeconds(60));
            int read = await source.ReadAsync(buffer, stall.Token);
            if (read == 0)
            {
                if (total < release.Size) throw new IOException("The update download ended early.");
                return;
            }
            total += read;
            if (total > release.Size) { target.SetLength(0); throw new InvalidDataException("The update download is larger than expected."); }
            await target.WriteAsync(buffer.AsMemory(0, read), cancel);
            Set(new(UpdatePhase.Downloading, version, (int)(total * 100 / release.Size)));
        }
    }

    private void Stage(string download, Version version)
    {
        File.Delete(Paths.Marker); File.Delete(Paths.Failure);
        UpdatePaths.DeleteFolder(Paths.Ready); UpdatePaths.DeleteFolder(Paths.Helper);
        string executable = Path.Combine(Paths.Ready, UpdatePaths.ExecutableName);
        if (Kind == InstallKind.SingleFile)
        {
            Directory.CreateDirectory(Paths.Ready);
            File.Move(download, executable);
        }
        else
        {
            string unpacked = Path.Combine(Paths.Root, "unpacked"), package = Path.Combine(unpacked, "MCCTheaterCapture");
            UpdatePaths.DeleteFolder(unpacked);
            ZipFile.ExtractToDirectory(download, unpacked);
            foreach (string required in new[] { UpdatePaths.ExecutableName, "web/home.html", "native/NativeReplayBackend.exe", "WebView2Runtime/msedgewebview2.exe" })
                if (!File.Exists(Path.Combine(package, required))) throw new InvalidDataException("The update package is incomplete: " + required);
            Directory.Move(package, Paths.Ready);
            UpdatePaths.DeleteFolder(unpacked);
            // The installer runs from its own copy of the top-level files, so every staged file can still be moved.
            Directory.CreateDirectory(Paths.Helper);
            foreach (string file in Directory.GetFiles(Paths.Ready)) File.Copy(file, Path.Combine(Paths.Helper, Path.GetFileName(file)));
            File.Delete(download);
        }
        // A release whose files carry another version would be offered again after every restart.
        var info = FileVersionInfo.GetVersionInfo(executable);
        if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != version)
        {
            UpdatePaths.DeleteFolder(Paths.Ready);
            throw new InvalidDataException($"The {version} release contains version {info.FileVersion}.");
        }
        // Written last: its presence means staging finished.
        File.WriteAllText(Paths.Marker, version.ToString(3));
    }

    private Version? ReadStaged()
    {
        try
        {
            return File.Exists(Paths.Marker) && File.Exists(Path.Combine(Paths.Ready, UpdatePaths.ExecutableName))
                && Version.TryParse(File.ReadAllText(Paths.Marker), out var version) ? Normalize(version) : null;
        }
        catch (IOException) { return null; }
    }

    private async Task DeleteUpdateFiles(CancellationToken cancel)
    {
        // The installer or the previous version may still be closing.
        for (int attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                // Markers go last, so an interrupted cleanup is finished next time.
                foreach (string folder in Directory.GetDirectories(Paths.Root)) UpdatePaths.DeleteFolder(folder);
                UpdatePaths.DeleteFolder(Paths.Root);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Task.Delay(Pause, cancel); }
        }
        Log?.Invoke("The previous version could not be removed yet.");
    }

    private void SetReady(Version version)
    {
        string failure = "";
        try { if (File.Exists(Paths.Failure)) failure = File.ReadAllText(Paths.Failure); } catch (IOException) { }
        Set(new(UpdatePhase.Ready, version.ToString(3), 100, failure));
    }

    private void Set(UpdateStatus status) { if (status == Status) return; Status = status; Changed?.Invoke(status); }

    /// <summary>Each single-file version unpacks about 800 MB into the temp folder. Remove copies no process is using.</summary>
    internal static void DeleteOldExtractions(string baseDirectory)
    {
        var mine = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)));
        if (mine.Parent is not { } parent || parent.Parent?.Name != ".net") return;
        foreach (var other in parent.GetDirectories())
        {
            if (other.Name.Equals(mine.Name, StringComparison.OrdinalIgnoreCase)) continue;
            // .NET names the parent after the executable, so a renamed app could share it with another program.
            if (parent.Name != "MCCTheaterCapture" && !File.Exists(Path.Combine(other.FullName, "MCCTheaterCapture.dll"))) continue;
            bool discarded = other.Name.EndsWith(".old", StringComparison.Ordinal);
            // Leave a copy that may still be unpacking.
            if (!discarded && other.CreationTimeUtc > DateTime.UtcNow.AddMinutes(-10)) continue;
            try
            {
                // Windows refuses to rename a folder with open files, so a running copy is never damaged.
                string target = discarded ? other.FullName : other.FullName + ".old";
                if (!discarded) Directory.Move(other.FullName, target);
                UpdatePaths.DeleteFolder(target);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

internal sealed class UpdatePaths
{
    internal const string ExecutableName = "MCCTheaterCapture.exe";
    internal const string FolderName = ".mcc-theater-update";
    internal UpdatePaths(string executable) { Executable = Path.GetFullPath(executable); Install = Path.GetDirectoryName(Executable)!; }
    internal string Executable { get; }
    internal string Install { get; }
    internal string Root => Path.Combine(Install, FolderName);
    internal string Ready => Path.Combine(Root, "ready");
    internal string Helper => Path.Combine(Root, "helper");
    internal string Backup => Path.Combine(Root, "backup");
    internal string Marker => Path.Combine(Root, "version.txt");
    internal string Installed => Path.Combine(Root, "installed.txt");
    internal string Failure => Path.Combine(Root, "failed.txt");
    internal string RestartArguments => Path.Combine(Root, "restart.json");

    internal bool CanWrite()
    {
        try
        {
            var root = Directory.CreateDirectory(Root);
            root.Attributes |= FileAttributes.Hidden;
            // Existing files must be replaceable too, which needs access to the install folder itself.
            string probe = Path.Combine(Install, FolderName + "-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void DeleteFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        // Windows will not delete read-only files, and packaged files can carry that flag.
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
            if (file.IsReadOnly) file.IsReadOnly = false;
        Directory.Delete(path, true);
    }
}

/// <summary>Swaps staged files into place, or puts everything back.</summary>
internal static class UpdateInstaller
{
    private const string Argument = "--apply-update";
    // These hold the user's films, clips and settings. No package may touch them.
    private static readonly string[] Protected = { "UserData", "BetaUserData", UpdatePaths.FolderName };
    private static readonly string[] KeptArguments = { "--data-dir", "--movies", "--maps", "--mcc-root", "--settings-ini", "--fov", "--update-feed" };

    internal static bool ShouldRun(string[] args) => args.Contains(Argument);

    /// <summary>Called by the closing app once its window and jobs are gone.</summary>
    internal static void Begin(AppUpdater updater, bool restart, string[] args)
    {
        var paths = updater.Paths;
        string[] kept = Kept(args);
        if (updater.Kind == InstallKind.SingleFile)
        {
            // Windows lets a running executable be renamed, so this build needs no helper.
            Install(paths);
            if (restart) Launch(paths.Executable, kept);
            return;
        }
        File.WriteAllText(paths.RestartArguments, JsonSerializer.Serialize(kept));
        var helper = new ProcessStartInfo(Path.Combine(paths.Helper, UpdatePaths.ExecutableName)) { UseShellExecute = false, WorkingDirectory = paths.Helper };
        foreach (string argument in new[] { Argument, paths.Executable, Environment.ProcessId.ToString(), restart ? "restart" : "quit" }) helper.ArgumentList.Add(argument);
        using var started = Process.Start(helper);
    }

    /// <summary>Entry point of the staged copy that installs over a folder build.</summary>
    internal static void RunHelper(string[] args)
    {
        // The single-file build appends its data folder to every command line, so read by position.
        int at = Array.IndexOf(args, Argument);
        if (args.Length < at + 4) return;
        var paths = new UpdatePaths(args[at + 1]);
        try
        {
            try { using var app = Process.GetProcessById(int.Parse(args[at + 2])); app.WaitForExit(60000); } catch (ArgumentException) { }
            var clock = Stopwatch.StartNew();
            while (InUse(paths) && clock.Elapsed < TimeSpan.FromSeconds(60)) Thread.Sleep(300);
            if (InUse(paths)) File.WriteAllText(paths.Failure, "Another copy of the app was still running.");
            else Install(paths);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Install recorded the reason and restored the old files. */ }
        if (args[at + 3] != "restart") return;
        string[] kept = Array.Empty<string>();
        try { kept = JsonSerializer.Deserialize<string[]>(File.ReadAllText(paths.RestartArguments)) ?? kept; }
        catch (Exception error) when (error is IOException or JsonException) { }
        Launch(paths.Executable, kept);
    }

    internal static void Install(UpdatePaths paths)
    {
        File.Delete(paths.Failure);
        UpdatePaths.DeleteFolder(paths.Backup);
        var undo = new Stack<(string From, string To)>();
        try
        {
            // File by file, so anything else the user keeps in these folders stays where it is.
            // Subfolders go first: a file still in use is most likely there, before the app itself has moved.
            var staged = Directory.GetFiles(paths.Ready, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(paths.Ready, file))
                .Where(name => !Protected.Contains(name.Split('\\', '/')[0], StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(name => name.Contains(Path.DirectorySeparatorChar)).ToList();
            foreach (string name in staged)
            {
                // Keep the file name if the user renamed the app.
                string target = name.Equals(UpdatePaths.ExecutableName, StringComparison.OrdinalIgnoreCase) ? paths.Executable : Path.Combine(paths.Install, name);
                string source = Path.Combine(paths.Ready, name), backup = Path.Combine(paths.Backup, name);
                if (File.Exists(target)) { Move(target, backup); undo.Push((backup, target)); }
                Move(source, target); undo.Push((target, source));
            }
        }
        catch (Exception error)
        {
            // One file that cannot be restored must not stop the rest.
            while (undo.TryPop(out var step)) try { Move(step.From, step.To); } catch (Exception undoError) when (undoError is IOException or UnauthorizedAccessException) { }
            File.WriteAllText(paths.Failure, "The update could not be installed: " + error.Message);
            throw;
        }
        // The backup stays until the new version has opened.
        File.WriteAllText(paths.Installed, "");
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        // Antivirus scans and closing browser processes can hold a file for a moment.
        for (int attempt = 0; ; attempt++)
            try { File.Move(from, to); return; }
            catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(250); }
    }

    private static bool InUse(UpdatePaths paths)
    {
        string inside = Path.TrimEndingDirectorySeparator(paths.Install) + Path.DirectorySeparatorChar, own = paths.Root + Path.DirectorySeparatorChar;
        foreach (string name in new[] { "MCCTheaterCapture", "NativeReplayBackend", "msedgewebview2", "ffmpeg", "ffprobe", Path.GetFileNameWithoutExtension(paths.Executable) })
            if (Running(name, file => file.StartsWith(inside, StringComparison.OrdinalIgnoreCase) && !file.StartsWith(own, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    /// <summary>True if this exact app is also open in another process.</summary>
    internal static bool OtherCopyRunning(string executable) =>
        Running(Path.GetFileNameWithoutExtension(executable), file => file.Equals(executable, StringComparison.OrdinalIgnoreCase));

    private static bool Running(string name, Func<string, bool> matches)
    {
        bool found = false;
        foreach (var process in Process.GetProcessesByName(name))
            using (process)
                try { found |= process.Id != Environment.ProcessId && process.MainModule?.FileName is string file && matches(file); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return found;
    }

    internal static string[] Kept(string[] args)
    {
        // Folders and view settings carry over a restart; one-off actions are not repeated.
        var kept = new List<string>();
        for (int i = 0; i + 1 < args.Length; i++) if (KeptArguments.Contains(args[i])) { kept.Add(args[i]); kept.Add(args[++i]); }
        return kept.ToArray();
    }

    private static void Launch(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (string argument in args) start.ArgumentList.Add(argument);
        using var started = Process.Start(start);
    }
}
