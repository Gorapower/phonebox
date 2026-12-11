using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>Reads the T3 Code sidebar stream, with the project CLI polls as a fallback.</summary>
public sealed class T3Sessions(ConfigStore config, ILogger<T3Sessions> log) : BackgroundService
{
    private const int IntervalMs = 10_000;
    private const int MaxBackoffMs = 120_000;
    private const int ConcurrentCommands = 6;
    private const int HistoryPerProject = 50;
    private const int MaxOutput = 2 * 1024 * 1024;
    private static readonly string UserHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string T3Home = Environment.GetEnvironmentVariable("T3CODE_HOME") is { } home && Path.IsPathFullyQualified(home)
        ? home : Path.Combine(UserHome, ".t3");
    private static readonly string RuntimeFile = Path.Combine(T3Home, "userdata", "server-runtime.json");
    private sealed record Published(int ServerPid, string[] Folders, IReadOnlyList<AgentSession> Rows, bool AllProjects = false);
    private sealed record LiveServer(int Pid, Uri Origin);
    private sealed record LiveWatch(int Pid, string[] Folders, bool AllProjects, T3LiveShell Shell,
        CancellationTokenSource Stop, Task Run, long Started);
    internal sealed record Poll(IReadOnlyList<AgentSession> Rows, long Next, int Backoff);
    private volatile Published _published = new(0, [], []);
    private volatile LiveWatch? _live;
    private volatile T3LinkedSessions? _linked;
    internal event Action? Changed;

    internal sealed record Project(string Selector, string Name)
    {
        internal static Project? Parse(string entry)
        {
            // The list output omits the project name. A label can match the name of a renamed T3 project.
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

    internal static bool Wanted(AgentConfig cfg) => cfg.T3.Sessions && (cfg.T3.AllProjects || cfg.T3.LinkedEnvironments || cfg.T3.ProjectFolders.Length != 0)
        && cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == "sessions");

    internal (int ServerPid, IReadOnlyList<AgentSession> Rows) Snapshot()
    {
        var cfg = config.Get();
        if (!Wanted(cfg)) return (0, []);
        var live = _live;
        var published = _published;
        var linked = cfg.T3.LinkedEnvironments ? _linked : null;
        IReadOnlyList<AgentSession> rows = [];
        var pid = linked?.Pid ?? 0;
        if (live?.Shell.Rows is { } local && live.AllProjects == cfg.T3.AllProjects
            && live.Folders.SequenceEqual(cfg.T3.ProjectFolders))
            (pid, rows) = (live.Pid, local);
        else if (published.ServerPid > 0 && published.AllProjects == cfg.T3.AllProjects && published.Folders.SequenceEqual(cfg.T3.ProjectFolders))
            (pid, rows) = (published.ServerPid, published.Rows);
        if (linked?.Rows is { Length: > 0 } remote && linked.Pid == pid) rows = [.. rows, .. remote];
        return (pid, ShareTitles(rows, cfg.T3.ShareSessionTitles));
    }

    internal static IReadOnlyList<AgentSession> ShareTitles(IReadOnlyList<AgentSession> rows, bool share) =>
        share ? rows : rows.Select(row => row.Title is null ? row : row with { Title = null }).ToArray();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var polls = new Dictionary<Project, Poll>();
        var pending = new Dictionary<Project, Task<Poll>>();
        var slots = new SemaphoreSlim(ConcurrentCommands);
        LiveServer? previousServer = null;
        string[] previousFolders = [];
        var previousTitles = false;
        var previousAllProjects = false;
        CancellationTokenSource? linkStop = null;
        Task? linkRun = null;
        Project[] projects = [];
        var retryLiveAt = 0L;
        var hadLiveRows = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var cfg = config.Get();
                var folders = cfg.T3.ProjectFolders;
                var titles = cfg.T3.ShareSessionTitles;
                var allProjects = cfg.T3.AllProjects;
                var server = Wanted(cfg) ? ReadLiveServer(RuntimeFile, SessionMonitor.Alive) : null;
                var pid = server?.Pid ?? 0;
                if (server != previousServer || !folders.SequenceEqual(previousFolders) || titles != previousTitles
                    || allProjects != previousAllProjects || (server is not null && cfg.T3.LinkedEnvironments) != (_linked is not null))
                {
                    _published = new(0, [], []);
                    await StopLinkedAsync();
                    await StopLiveAsync();
                    if (server is not null && cfg.T3.LinkedEnvironments)
                    {
                        linkStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        _linked = new(pid, titles, NotifyChanged, log);
                        linkRun = _linked.RunAsync(server.Origin, RunCliAsync, linkStop.Token);
                    }
                    polls.Clear();
                    pending.Clear();
                    projects = folders.Select(Project.Parse).OfType<Project>().Distinct().ToArray();
                    (previousServer, previousFolders, previousTitles, previousAllProjects) = (server, folders, titles, allProjects);
                    retryLiveAt = 0;
                    hadLiveRows = false;
                    NotifyChanged();
                }

                var now = Environment.TickCount64;
                if (_live is { Run.IsCompleted: true } finished)
                {
                    if (finished.Shell.FallbackProjects is { Length: > 0 } discovered && !projects.SequenceEqual(discovered))
                    {
                        projects = discovered;
                        polls.Clear();
                        pending.Clear();
                    }
                    await StopLiveAsync();
                    retryLiveAt = hadLiveRows ? now : now + 30_000;
                    hadLiveRows = false;
                }
                if (_live is null && server is not null && now >= retryLiveAt)
                {
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var shell = new T3LiveShell(folders, allProjects, titles, NotifyChanged);
                    _live = new(pid, folders, allProjects, shell, stop,
                        shell.RunAsync(server.Origin, RunCliAsync, log, stop.Token), now);
                }

                var live = _live;
                if (live?.Shell.Rows is not null)
                {
                    if (!hadLiveRows)
                    {
                        _published = new(0, [], []);
                        polls.Clear();
                        pending.Clear();
                        hadLiveRows = true;
                    }
                    live.Shell.WakeSnoozed(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }
                else if (pid != 0 && (live is null || now - live.Started >= 8_000))
                {
                    var updated = false;
                    // A slow project must not delay publishing or refreshing any other project.
                    foreach (var project in projects)
                    {
                        if (pending.TryGetValue(project, out var task))
                        {
                            if (!task.IsCompleted) continue;
                            polls[project] = await task;
                            pending.Remove(project);
                            updated = true;
                        }
                        var previous = polls.GetValueOrDefault(project);
                        if (previous is null || previous.Next <= now)
                            pending[project] = PollProjectAsync(project, titles, previous, async args =>
                            {
                                await slots.WaitAsync(ct);
                                try
                                {
                                    var current = config.Get();
                                    if (!Wanted(current) || !folders.SequenceEqual(current.T3.ProjectFolders)
                                        || current.T3.AllProjects != allProjects
                                        || (titles && !current.T3.ShareSessionTitles) || _live?.Shell.Rows is not null
                                        || LiveServerPid(RuntimeFile, SessionMonitor.Alive) != pid)
                                        throw new OperationCanceledException();
                                    return await RunCliAsync(args, ct);
                                }
                                finally { slots.Release(); }
                            }, ct);
                    }
                    if (updated)
                    {
                        _published = new(pid, folders, polls.Values.SelectMany(p => p.Rows).DistinctBy(s => s.Id).ToArray(), allProjects);
                        NotifyChanged();
                    }
                }

                await Task.Delay(1000, ct);
            }
        }
        finally
        {
            try { await StopLinkedAsync(); }
            finally { await StopLiveAsync(); }
        }

        async Task StopLinkedAsync()
        {
            _linked = null;
            using var stop = linkStop;
            linkStop = null;
            if (stop is null) return;
            await stop.CancelAsync();
            await linkRun!;
        }

        async Task StopLiveAsync()
        {
            var watch = _live;
            _live = null;
            if (watch is null) return;
            using (watch.Stop)
            {
                await watch.Stop.CancelAsync();
                await watch.Run;
            }
        }
    }

    private void NotifyChanged() => Changed?.Invoke();

    internal async Task<Poll> PollProjectAsync(Project project, bool titles, Poll? previous,
        Func<string[], Task<string>> run, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        List<ThreadRow> parsed;
        try
        {
            parsed = ParseList(await run(["thread", "list", "--json", "--project", project.Selector]), project.Name, titles);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new([], started + IntervalMs, IntervalMs);
        }
        catch (Exception ex) when (CliFailure(ex))
        {
            // CLI diagnostics and arguments can contain private project and thread names.
            log.LogDebug("T3 Code sessions: {Kind}", ex.GetType().Name);
            var delay = Math.Min(MaxBackoffMs, (previous?.Backoff ?? IntervalMs) * 2);
            return new([], started + delay, delay);
        }

        var waiting = (previous?.Rows ?? []).Where(row => row.Status == "waiting").Select(row => (row.Id, row.Since)).ToHashSet();
        var rows = await Task.WhenAll(parsed.Select(async thread =>
        {
            var row = thread.Row;
            if (!thread.NeedsProbe) return row;
            var id = row.Id["t3:".Length..];
            try
            {
                var output = await run(["thread", "show", "--json", "--messages", "0", id]);
                return row with { Status = HasPendingRequest(output, id) ? "waiting" : "busy" };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception ex) when (CliFailure(ex))
            {
                log.LogDebug("T3 Code pending request: {Kind}", ex.GetType().Name);
            }
            // A failed detail read cannot back off the project's list or undo a pending request on an unchanged thread.
            return waiting.Contains((row.Id, row.Since)) ? row with { Status = "waiting" } : row;
        }));
        // Keep active threads visible. A project's long history can otherwise dominate the shared sessions feed.
        if (rows.Length > HistoryPerProject)
            rows = [.. rows.Where(Active), .. rows.Where(row => !Active(row)).OrderByDescending(row => row.Since).Take(HistoryPerProject)];
        return new(rows, started + IntervalMs, IntervalMs);

        static bool Active(AgentSession row) => row.Status is "busy" or "waiting";
    }

    private static bool CliFailure(Exception ex) => ex is IOException or TimeoutException or JsonException
        or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException
        or System.ComponentModel.Win32Exception;

    internal sealed record ThreadRow(AgentSession Row, bool NeedsProbe);

    internal static List<ThreadRow> ParseList(string json, string projectName, bool titles)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseList(doc.RootElement, projectName, titles);
    }

    internal static List<ThreadRow> ParseList(JsonElement threads, string projectName, bool titles,
        IReadOnlyDictionary<string, string>? projects = null)
    {
        if (threads.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a T3 thread array");
        var rows = new List<ThreadRow>();
        foreach (var thread in threads.EnumerateArray())
        {
            try
            {
                if (thread.ValueKind != JsonValueKind.Object
                    || ReadString(thread, "threadId") is not { Length: > 0 } id || id.StartsWith('-') || id.Any(char.IsControl)
                    || ReadString(thread, "model") is not { Length: > 0 } model
                    || ReadString(thread, "status") is not { Length: > 0 } status
                    || !ReadDate(thread, "createdAt", out var created) || !ReadDate(thread, "updatedAt", out var updated)
                    || Flag(thread, "archived") == true || Flag(thread, "snoozed") == true
                    || Flag(thread, "settled") == true || ReadString(thread, "relationshipToParent") == "subagent"
                    || (thread.TryGetProperty("delegatedFrom", out var parent) && parent.ValueKind == JsonValueKind.Object))
                    continue;
                var waiting = Flag(thread, "waitingForInput");
                var state = waiting == true ? "waiting" : status switch
                {
                    "preparing" or "queued" or "starting" or "running" or "waiting" => "busy",
                    "completed" => "completed",
                    "interrupted" or "cancelled" => "stopped",
                    "failed" => "failed",
                    _ => "unknown",
                };
                var title = titles ? ReadString(thread, "title") : null;
                var name = projects?.GetValueOrDefault(ReadString(thread, "projectId") ?? "") ?? projectName;
                rows.Add(new(new("t3:" + id, "t3", name, name, state, null, updated, created,
                    Model: model, Title: string.IsNullOrWhiteSpace(title) ? null : title), waiting is null && status is "running" or "waiting"));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // One bad row must not hide the rest of the project.
            }
        }
        return rows;
    }

    internal static bool HasPendingRequest(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("thread", out var thread)
            || thread.ValueKind != JsonValueKind.Object || ReadString(thread, "threadId") != id
            || !thread.TryGetProperty("pendingRequestCount", out var count) || count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt32(out var pending) || pending < 0)
            throw new JsonException("Expected T3 thread details");
        return pending > 0;
    }

    private static string? ReadString(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new JsonException("Expected a T3 string");
        return value.GetString();
    }

    private static bool? Flag(JsonElement element, string key) => !element.TryGetProperty(key, out var value) ? null
        : value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new JsonException("Expected a T3 flag"),
        };

    private static bool ReadDate(JsonElement element, string key, out long date)
    {
        date = 0;
        if (!element.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String
            || !field.TryGetDateTimeOffset(out var value)) return false;
        date = value.ToUnixTimeMilliseconds();
        return true;
    }

    internal static int LiveServerPid(string path, Func<int, bool> alive) => ReadLiveServer(path, alive)?.Pid ?? 0;

    private static LiveServer? ReadLiveServer(string path, Func<int, bool> alive)
    {
        try
        {
            if (ReadInstallFile(path) is not { } json) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("pid", out var pid)
                || pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out var id) || id <= 0
                || !Uri.TryCreate(ReadString(root, "origin"), UriKind.Absolute, out var uri) || !uri.IsLoopback
                || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return null;
            return alive(id) ? new(id, uri) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> RunCliAsync(string[] args, CancellationToken ct)
    {
        var start = CliStart() ?? throw new FileNotFoundException();
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        var commandLength = args[0] == "auth" ? 3 : 2;
        foreach (var arg in args.Take(commandLength)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--base-dir");
        start.ArgumentList.Add(T3Home);
        foreach (var arg in args.Skip(commandLength)) start.ArgumentList.Add(arg);
        var result = await ToolProcess.RunAsync(start, TimeSpan.FromSeconds(5), ct, outputLimit: MaxOutput);
        return result.ExitCode == 0 ? result.Output : throw new IOException("T3 CLI returned an error");
    }

    private static ProcessStartInfo? CliStart()
    {
        var managedBin = Path.Combine(T3Home, "bin");
        var localBin = Path.Combine(UserHome, ".local", "bin");
        if (!OperatingSystem.IsWindows())
        {
            var t3 = new[] { Path.Combine(managedBin, "t3"), Path.Combine(localBin, "t3") }.FirstOrDefault(File.Exists);
            return t3 is null ? null : new(t3);
        }

        var native = Path.Combine(managedBin, "t3.exe");
        if (File.Exists(native)) return new(native);

        // Windows launchers are .cmd files. Read the generated targets and launch the executable directly.
        var desktopShim = Path.Combine(managedBin, "t3.cmd");
        var desktop = ReadInstallFile(desktopShim);
        if (desktop?.Contains("rem Written by T3 Code: runs the desktop app's bundled t3 CLI.", StringComparison.Ordinal) == true)
        {
            var match = Regex.Match(desktop, "^:run\\r?\\n\"([^\"\\r\\n]+)\" \"([^\"\\r\\n]+)\" %\\*\\r?$", RegexOptions.Multiline);
            if (match.Success)
            {
                var executable = match.Groups[1].Value.Replace("%%", "%");
                var entry = match.Groups[2].Value.Replace("%%", "%");
                if (Path.IsPathFullyQualified(executable) && Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var archive = Path.Combine(Path.GetDirectoryName(executable)!, "resources", "server.asar");
                    if (entry.Equals(Path.Combine(archive, "apps", "server", "dist", "bin.mjs"), StringComparison.OrdinalIgnoreCase)
                        && File.Exists(executable) && File.Exists(archive))
                    {
                        return new(executable)
                        {
                            ArgumentList = { entry },
                            Environment = { ["ELECTRON_RUN_AS_NODE"] = "1", ["T3CODE_CLI_PATH"] = desktopShim },
                        };
                    }
                }
            }
        }

        var standalone = ReadInstallFile(Path.Combine(localBin, "t3.cmd"));
        var target = Regex.Match(standalone ?? "", "\\A@echo off\\r?\\n\"([^\"\\r\\n]+)\" %\\*\\s*\\z");
        if (!target.Success || !Path.IsPathFullyQualified(target.Groups[1].Value)) return null;
        native = Path.GetFullPath(target.Groups[1].Value);
        var versions = Path.Combine(T3Home, "runtime", "versions");
        var versionDir = Path.GetDirectoryName(native);
        return versionDir is not null && string.Equals(Path.GetDirectoryName(versionDir), versions, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(native).Equals("t3.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(native) ? new(native) : null;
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
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
