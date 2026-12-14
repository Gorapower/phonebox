using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static PhoneBox.Agent.T3ShellProjection;

namespace PhoneBox.Agent;

/// <summary>
/// T3 Code threads for the AI sessions widget (off by default). Follows the local T3 Code server's sidebar stream and
/// polls the <c>t3</c> CLI while the stream is unavailable. Nothing runs unless the switch is on, a sessions widget is
/// on an enabled page and the server's runtime file names a live process.
/// </summary>
public sealed class T3Sessions(ConfigStore config, ILogger<T3Sessions> log) : BackgroundService
{
    internal const int IntervalMs = 15_000;
    internal const int MaxBackoffMs = 120_000;
    private const int HistoryPerProject = 50;
    private const int MaxOutput = 16 * 1024 * 1024; // about 14,000 threads: the CLI lists a project's whole history
    private static readonly string UserHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string T3Home = Environment.GetEnvironmentVariable("T3CODE_HOME") is { } home && Path.IsPathFullyQualified(home)
        ? home : Path.Combine(UserHome, ".t3");
    private static readonly string RuntimeFile = Path.Combine(T3Home, "userdata", "server-runtime.json");
    internal sealed record LiveServer(int Pid, Uri Origin);
    private sealed record Watch(LiveServer Server, string Folders, bool Titles, bool Linked);
    private volatile T3LiveShell? _live;
    private volatile T3LinkedSessions? _linked;
    private volatile AgentSession[] _polled = [];
    private volatile int _serverPid;
    private volatile bool _pollOk;
    internal event Action? Changed;

    internal sealed record Project(string Selector, string Name)
    {
        /// <summary>A folder entry: <c>/path</c>, <c>~/path</c> or <c>Name | /path</c>.</summary>
        internal static Project? Parse(string entry)
        {
            entry = entry.Trim();
            var parts = Path.IsPathFullyQualified(entry) || entry.StartsWith("~/", StringComparison.Ordinal)
                ? [entry] : entry.Split('|', 2, StringSplitOptions.TrimEntries);
            var folder = parts[^1];
            if (folder.StartsWith("~/", StringComparison.Ordinal)) folder = Path.Combine(UserHome, folder[2..]);
            if (!Path.IsPathFullyQualified(folder) || folder.Contains('\0')) return null;
            folder = Path.TrimEndingDirectorySeparator(folder);
            var name = parts.Length == 2 && parts[0].Length > 0 ? parts[0] : Path.GetFileName(folder);
            return new(folder, string.IsNullOrEmpty(name) ? "T3 Code" : name);
        }
    }

    internal static bool Wanted(AgentConfig cfg) => cfg.T3.Sessions && cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == "sessions");

    internal IReadOnlyList<AgentSession> Snapshot()
    {
        var cfg = config.Get();
        if (!Wanted(cfg)) return [];
        IReadOnlyList<AgentSession> rows = _live?.Rows ?? _polled;
        if (cfg.T3.LinkedEnvironments && _linked?.Rows is { Length: > 0 } remote) rows = [.. rows, .. remote];
        return ShareTitles(rows, cfg.T3.ShareSessionTitles);
    }

    /// <summary>The live T3 Code server's pid while its threads reach the phone, otherwise 0.</summary>
    internal int ServerPid => Wanted(config.Get()) && (_live?.Rows is not null || _pollOk) ? _serverPid : 0;

    /// <summary>Whether a session working in <paramref name="folder"/> has a T3 Code row to stand in for it: always
    /// with an empty folder list, otherwise only in a listed project's folder or worktree, which the stream knows.</summary>
    internal bool Covers(string? folder) => config.Get().T3.ProjectFolders.All(f => Project.Parse(f) is null)
        || (folder is not null && _live?.Shows(folder) == true);

    /// <summary>
    /// A Claude Code session that T3 Code runs for one of its threads: a descendant of the live server started in
    /// stream-json mode. The thread list carries no provider pid or session id, but the process table is exact; a
    /// claude typed into one of T3 Code's own terminals is not started that way and keeps its own row.
    /// </summary>
    internal static bool IsProvider(int pid, int serverPid, Func<int, int?> parentPid, Func<int, string?> args)
    {
        var seen = new HashSet<int>();
        for (var at = pid; serverPid > 0 && at > 0 && at != serverPid && seen.Add(at);)
            if ((at = parentPid(at) ?? 0) == serverPid) return args(pid)?.Contains("stream-json", StringComparison.Ordinal) == true;
        return false;
    }

    internal static IReadOnlyList<AgentSession> ShareTitles(IReadOnlyList<AgentSession> rows, bool share) =>
        share ? rows : rows.Select(row => row.Title is null ? row : row with { Title = null }).ToArray();

    private void NotifyChanged() => Changed?.Invoke();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Watch? watch = null;
        CancellationTokenSource? stop = null;
        Task? liveRun = null;
        Task<AgentSession[]?>? poll = null;
        long started = 0, nextPoll = 0;
        var backoff = IntervalMs;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var cfg = config.Get();
                var server = Wanted(cfg) ? ReadLiveServer(RuntimeFile, SessionMonitor.Alive) : null;
                var wanted = server is null ? null : new Watch(server, string.Join('\n', cfg.T3.ProjectFolders),
                    cfg.T3.ShareSessionTitles, cfg.T3.LinkedEnvironments);
                if (wanted != watch)
                {
                    await StopAsync();
                    watch = wanted;
                    _serverPid = watch?.Server.Pid ?? 0;
                    if (watch is not null)
                    {
                        stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var shell = new T3LiveShell([.. cfg.T3.ProjectFolders], watch.Titles, NotifyChanged);
                        _live = shell;
                        _linked = watch.Linked ? new(watch.Titles, NotifyChanged, log) : null;
                        liveRun = Task.WhenAll(shell.RunAsync(watch.Server.Origin, RunCliAsync, log, stop.Token),
                            _linked?.RunAsync(watch.Server.Origin, RunCliAsync, stop.Token) ?? Task.CompletedTask);
                        (started, nextPoll, backoff) = (Environment.TickCount64, 0, IntervalMs);
                    }
                    NotifyChanged();
                }

                if (watch is not null && _live is { } live)
                {
                    var now = Environment.TickCount64;
                    if (poll is { IsCompleted: true })
                    {
                        var rows = await poll;
                        poll = null;
                        backoff = rows is null ? Math.Min(backoff * 2, MaxBackoffMs) : IntervalMs;
                        nextPoll = now + backoff;
                        _pollOk = rows is not null;
                        if (rows is not null && live.Rows is null) { _polled = rows; NotifyChanged(); }
                    }
                    if (live.Rows is not null)
                    {
                        _polled = [];
                        live.WakeSnoozed(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    }
                    // The stream gets a few seconds to connect before the CLI is asked.
                    else if (poll is null && now >= nextPoll && now - started >= 8_000)
                    {
                        Project[] projects = watch.Folders.Length != 0
                            ? cfg.T3.ProjectFolders.Select(Project.Parse).OfType<Project>().Distinct().ToArray()
                            : live.FallbackProjects ?? [];
                        poll = PollAsync(projects, watch.Titles, RunCliAsync, stop!.Token);
                    }
                }
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { await StopAsync(); }

        async Task StopAsync()
        {
            (_live, _linked, _polled, _pollOk) = (null, null, [], false);
            if (stop is null) return;
            await stop.CancelAsync();
            try { await Task.WhenAll(liveRun ?? Task.CompletedTask, poll ?? Task.CompletedTask); }
            catch (Exception) { } // each reader logs its own failures; stopping may end them with any error
            stop.Dispose();
            (stop, liveRun, poll) = (null, null, null);
        }
    }

    /// <summary>One CLI round over every project; null when every project failed, so the next round backs off.</summary>
    internal async Task<AgentSession[]?> PollAsync(Project[] projects, bool titles,
        Func<string[], CancellationToken, Task<string>> run, CancellationToken ct)
    {
        using var slots = new SemaphoreSlim(4);
        var results = await Task.WhenAll(projects.Select(async project =>
        {
            await slots.WaitAsync(ct);
            try
            {
                var rows = ParseList(await run(["thread", "list", "--json", "--project", project.Selector], ct), project.Name, titles);
                // A long history must not crowd the active threads out of the shared feed.
                return rows.Where(Active).Concat(rows.Where(row => !Active(row)).OrderByDescending(row => row.Since).Take(HistoryPerProject));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // CLI diagnostics and arguments can contain private project and thread names.
                log.LogDebug("T3 Code CLI: {Kind}", ex.GetType().Name);
                return null;
            }
            finally { slots.Release(); }
        }));
        return results.All(r => r is null) ? null
            : results.OfType<IEnumerable<AgentSession>>().SelectMany(r => r).DistinctBy(s => s.Id).ToArray();

        static bool Active(AgentSession row) => row.Status is "busy" or "waiting" or "unknown";
    }

    internal static List<AgentSession> ParseList(string json, string projectName, bool titles)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseList(doc.RootElement, projectName, titles);
    }

    /// <summary>Rows from <c>t3 thread list --json</c>. A malformed thread is skipped, not the list.</summary>
    internal static List<AgentSession> ParseList(JsonElement threads, string projectName, bool titles,
        IReadOnlyDictionary<string, string>? projects = null)
    {
        if (threads.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a T3 thread array");
        var rows = new List<AgentSession>();
        foreach (var thread in threads.EnumerateArray())
        {
            var (created, updated) = (Date(thread, "createdAt"), Date(thread, "updatedAt"));
            if (Str(thread, "threadId") is not { Length: > 0 } id || Str(thread, "model") is not { Length: > 0 } model
                || Str(thread, "status") is not { Length: > 0 } status || created == 0 || updated == 0
                || Flag(thread, "archived") || Flag(thread, "snoozed") || Flag(thread, "settled")
                || Str(thread, "relationshipToParent") == "subagent" || Obj(thread, "delegatedFrom").ValueKind == JsonValueKind.Object
                || (thread.TryGetProperty("waitingForInput", out var flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                continue;
            // Older CLIs list a thread waiting for an answer as running, so without the flag it cannot be told apart.
            var state = flag.ValueKind == JsonValueKind.True ? "waiting" : status switch
            {
                "running" or "waiting" when flag.ValueKind == JsonValueKind.Undefined => "unknown",
                "preparing" or "queued" or "starting" or "running" or "waiting" => "busy",
                "completed" => "completed",
                "interrupted" or "cancelled" => "stopped",
                "failed" => "failed",
                _ => "unknown",
            };
            var title = titles ? Str(thread, "title") : null;
            var name = projects?.GetValueOrDefault(Str(thread, "projectId") ?? "") ?? projectName;
            rows.Add(new("t3:" + id, "t3", name, name, state, null, updated, created,
                Model: model, Title: string.IsNullOrWhiteSpace(title) ? null : title));
        }
        return rows;
    }

    /// <summary>The server named by T3 Code's runtime file: a loopback origin and a live process, or null.</summary>
    internal static LiveServer? ReadLiveServer(string path, Func<int, bool> alive)
    {
        try
        {
            if (ReadInstallFile(path) is not { } json) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("pid", out var pid)
                || pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out var id) || id <= 0
                || !Uri.TryCreate(Str(root, "origin"), UriKind.Absolute, out var uri) || !uri.IsLoopback
                || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return null;
            return alive(id) ? new(id, uri) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static async Task<string> RunCliAsync(string[] args, CancellationToken ct)
    {
        var start = CliStart(T3Home, UserHome, OperatingSystem.IsWindows()) ?? throw new FileNotFoundException();
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        var command = args[0] == "auth" ? 3 : 2;
        foreach (var arg in args.Take(command)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--base-dir");
        start.ArgumentList.Add(T3Home);
        foreach (var arg in args.Skip(command)) start.ArgumentList.Add(arg);
        var result = await ToolProcess.RunAsync(start, TimeSpan.FromSeconds(5), ct, outputLimit: MaxOutput);
        return result.ExitCode == 0 ? result.Output : throw new IOException("T3 CLI returned an error");
    }

    /// <summary>The installed <c>t3</c>, never one found on PATH. On Windows the launchers are .cmd files, so their
    /// target is read and started directly, without a shell.</summary>
    internal static ProcessStartInfo? CliStart(string t3Home, string userHome, bool windows)
    {
        var managedBin = Path.Combine(t3Home, "bin");
        var localBin = Path.Combine(userHome, ".local", "bin");
        if (!windows)
        {
            var t3 = new[] { Path.Combine(managedBin, "t3"), Path.Combine(localBin, "t3") }.FirstOrDefault(File.Exists);
            return t3 is null ? null : new(t3);
        }

        var native = Path.Combine(managedBin, "t3.exe");
        if (File.Exists(native)) return new(native);

        // The desktop app's launcher runs its bundled CLI through the app's own Electron executable.
        var desktopShim = Path.Combine(managedBin, "t3.cmd");
        var desktop = ReadInstallFile(desktopShim);
        if (desktop?.Contains("rem Written by T3 Code: runs the desktop app's bundled t3 CLI.", StringComparison.Ordinal) == true)
        {
            var match = Regex.Match(desktop, "^:run\\r?\\n\"([^\"\\r\\n]+)\" \"([^\"\\r\\n]+)\" %\\*\\r?$", RegexOptions.Multiline);
            var executable = match.Groups[1].Value.Replace("%%", "%");
            var entry = match.Groups[2].Value.Replace("%%", "%");
            if (match.Success && Path.IsPathFullyQualified(executable)
                && Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var archive = Path.Combine(Path.GetDirectoryName(executable)!, "resources", "server.asar");
                if (entry.Equals(Path.Combine(archive, "apps", "server", "dist", "bin.mjs"), StringComparison.OrdinalIgnoreCase)
                    && File.Exists(executable) && File.Exists(archive))
                    return new(executable)
                    {
                        ArgumentList = { entry },
                        Environment = { ["ELECTRON_RUN_AS_NODE"] = "1", ["T3CODE_CLI_PATH"] = desktopShim },
                    };
            }
        }

        // The standalone installer's launcher points at a versioned t3.exe under the T3 home.
        var standalone = ReadInstallFile(Path.Combine(localBin, "t3.cmd"));
        var target = Regex.Match(standalone ?? "", "\\A@echo off\\r?\\n\"([^\"\\r\\n]+)\" %\\*\\s*\\z");
        if (!target.Success || !Path.IsPathFullyQualified(target.Groups[1].Value)) return null;
        native = Path.GetFullPath(target.Groups[1].Value);
        var versionDir = Path.GetDirectoryName(native);
        return versionDir is not null && string.Equals(Path.GetDirectoryName(versionDir), Path.Combine(t3Home, "runtime", "versions"),
            StringComparison.OrdinalIgnoreCase) && Path.GetFileName(native).Equals("t3.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(native) ? new(native) : null;
    }

    private static string? ReadInstallFile(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> data = stackalloc byte[8193];
            var read = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return read == data.Length ? null : Encoding.UTF8.GetString(data[..read]);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
