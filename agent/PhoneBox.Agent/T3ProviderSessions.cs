using System.Diagnostics;

namespace PhoneBox.Agent;

internal static class T3ProviderSessions
{
    internal static bool IsDescendant(int pid, int serverPid, Func<int, int?> parentPid)
    {
        if (serverPid <= 0 || pid == serverPid) return false;
        var seen = new HashSet<int>();
        while (pid > 0 && seen.Add(pid) && parentPid(pid) is > 0 and var parent)
        {
            if (parent == serverPid) return true;
            pid = parent;
        }
        return false;
    }

    internal static async Task<HashSet<string>> FindAsync(IReadOnlyList<AgentSession> sessions, int serverPid,
        ILogger log, CancellationToken ct)
    {
        // The writer exits when a run ends, but a Codex rollout can remain in the feed for hours.
        var ids = sessions.Where(s => s.FromT3 || s.Tool is "claude" or "codex" && s.Pid is { } pid
            && IsDescendant(pid, serverPid, ProcessMonitor.ParentPid)).Select(s => s.Id).ToHashSet();
        if (OperatingSystem.IsWindows() || !sessions.Any(s => s.Tool == "codex")) return ids;

        // Codex rollout records have no PID. On Unix, the process writing the exact rollout owns the row.
        var lsof = ToolProcess.Find("lsof") ?? (File.Exists("/usr/sbin/lsof") ? "/usr/sbin/lsof" : null);
        if (lsof is null) return ids;
        try
        {
            var processes = Process.GetProcessesByName("codex");
            int[] pids;
            try
            {
                pids = processes.Select(p => p.Id).Where(pid => IsDescendant(pid, serverPid, ProcessMonitor.ParentPid)).ToArray();
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
            if (pids.Length == 0) return ids;

            var start = new ProcessStartInfo(lsof) { ArgumentList = { "-nP", "-p", string.Join(",", pids), "-Ffan" } };
            var result = await ToolProcess.RunAsync(start, TimeSpan.FromSeconds(1), ct, outputLimit: 256 * 1024);
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions");
            ids.UnionWith(CodexRollouts(result.Output, root));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.LogDebug("T3 Code provider processes: {Kind}", ex.GetType().Name);
        }
        return ids;
    }

    internal static IEnumerable<string> CodexRollouts(string files, string root)
    {
        var prefix = "n" + Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        using var output = new StringReader(files);
        var writable = false;
        while (output.ReadLine() is { } line)
        {
            if (line.StartsWith('f') || line.StartsWith('p')) writable = false;
            if (line.StartsWith('a')) writable = line is "aw" or "au";
            if (!writable || !line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var name = Path.GetFileName(line);
            if (name.StartsWith("rollout-", StringComparison.Ordinal) && name.EndsWith(".jsonl", StringComparison.Ordinal))
                yield return "codex:" + name;
        }
    }
}
