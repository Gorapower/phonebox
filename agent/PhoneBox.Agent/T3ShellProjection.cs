using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Retains only the sidebar metadata used for the agent's work rows.</summary>
internal sealed class T3ShellProjection(string[] folders, bool titles)
{
    private sealed record Project(string Name, string? Folder);
    private sealed record Thread(string Id, string ProjectId, string? Model, string? Title, string Status,
        bool Active, bool Hidden, bool Settled, bool Archived, string? Parent, string? Delegator, bool SideChat,
        string? Request, bool UserOnly, bool Plan, long Asked, long Snoozed, long WakeAt, long Created,
        long Requested, long Started, long Ended, string? Worktree);

    private readonly Dictionary<string, Project> _projects = [];
    private readonly Dictionary<string, Thread> _threads = [];
    private static readonly StringComparer FolderComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, string> _selected = folders.Select(T3Sessions.Project.Parse)
        .OfType<T3Sessions.Project>().DistinctBy(p => NormalizeFolder(p.Selector), FolderComparer)
        .ToDictionary(p => NormalizeFolder(p.Selector), p => p.Name, FolderComparer);
    internal bool Ready { get; private set; }

    internal void Apply(JsonElement item)
    {
        var kind = Str(item, "kind");
        if (!Ready && kind != "snapshot") throw new InvalidDataException();
        switch (kind)
        {
            case "snapshot":
                var snapshot = item.GetProperty("snapshot");
                if (!snapshot.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 2) throw new InvalidDataException();
                // An enrichment snapshot updates project metadata only. It does not replace the thread snapshot.
                if (!item.TryGetProperty("resolvedRepositoryIdentityRoots", out _))
                {
                    _projects.Clear();
                    _threads.Clear();
                    foreach (var thread in snapshot.GetProperty("threads").EnumerateArray()) UpsertThread(thread);
                    Ready = true;
                }
                else if (!Ready) throw new InvalidDataException();
                foreach (var project in snapshot.GetProperty("projects").EnumerateArray()) UpsertProject(project);
                break;
            case "thread.updated":
                UpsertThread(item.GetProperty("thread"));
                break;
            case "thread.removed":
                _threads.Remove(Required(item, "threadId"));
                break;
            case "project.updated":
                UpsertProject(item.GetProperty("project"));
                break;
            case "project.removed":
                _projects.Remove(Required(item, "projectId"));
                break;
            case "synchronized":
                break;
            default:
                throw new InvalidDataException();
        }
    }

    internal (AgentSession[] Rows, long WakeAt) Rows(long now)
    {
        var childRequests = new Dictionary<string, long>();
        foreach (var thread in _threads.Values)
        {
            if (thread.Archived || thread.Request is null || (!thread.Active && !thread.SideChat)) continue;
            var parentId = thread.Hidden ? thread.Parent : thread.Delegator;
            var seen = new HashSet<string> { thread.Id };
            while (parentId is not null && seen.Add(parentId) && _threads.TryGetValue(parentId, out var parent) && !parent.Archived)
            {
                // A coordinator can handle its child's ordinary question. Approval and user-only input still surface.
                if (thread.Request == "user_input" && !thread.UserOnly && !thread.SideChat
                    && (parent.Active || thread.Asked > Math.Max(parent.Requested, parent.Ended))) break;
                childRequests[parent.Id] = Math.Max(childRequests.GetValueOrDefault(parent.Id), thread.Asked);
                parentId = parent.Hidden ? parent.Parent : parent.Delegator;
            }
        }

        var wakeAt = long.MaxValue;
        var rows = new List<AgentSession>();
        foreach (var thread in _threads.Values)
        {
            if (thread.Archived || thread.Hidden || thread.Settled
                || (thread.Delegator is { } owner && _threads.TryGetValue(owner, out var parent) && !parent.Archived)) continue;
            var project = _projects.GetValueOrDefault(thread.ProjectId);
            var name = project?.Name ?? "No project";
            // No folders listed means every local project, "No project" included.
            if (_selected.Count != 0)
            {
                if (project?.Folder is not { } folder || !_selected.TryGetValue(folder, out var selected)) continue;
                name = selected;
            }
            var childWaiting = childRequests.TryGetValue(thread.Id, out var childAsked);
            if (thread.WakeAt > now && !childWaiting && (thread.Request is null || (thread.Request == "user_input"
                && thread.Asked != 0 && thread.Asked <= thread.Snoozed))
                && !(thread.Status == "failed" && thread.Ended > thread.Snoozed))
            {
                wakeAt = Math.Min(wakeAt, thread.WakeAt);
                continue;
            }

            var waiting = thread.Request is not null || childWaiting || thread.Plan;
            var status = waiting ? "waiting" : thread.Active ? "busy" : thread.Status switch
            {
                "completed" => "completed",
                "failed" => "failed",
                "interrupted" or "cancelled" => "stopped",
                _ => "unknown",
            };
            var since = status switch
            {
                "waiting" => Math.Max(Math.Max(thread.Asked, childAsked), thread.Ended),
                "busy" => thread.Started != 0 ? thread.Started : thread.Requested,
                _ => thread.Ended,
            };
            rows.Add(new("t3:" + thread.Id, "t3", name, name, status, null,
                since == 0 ? thread.Created : since, thread.Created, Model: thread.Model, Title: thread.Title));
        }
        return (rows.ToArray(), wakeAt);
    }

    /// <summary>Whether a session working in <paramref name="folder"/> belongs to a listed project: its root, or the
    /// worktree of one of its threads. A worktree is matched by its name, which T3 Code makes unique per thread, because
    /// the session may see the folder through a link that T3 Code does not.</summary>
    internal bool Shows(string folder)
    {
        folder = NormalizeFolder(folder);
        return _selected.ContainsKey(folder) || _threads.Values.Any(t => t.Worktree is { } w
            && FolderComparer.Equals(Path.GetFileName(w), Path.GetFileName(folder))
            && _projects.GetValueOrDefault(t.ProjectId)?.Folder is { } root && _selected.ContainsKey(root));
    }

    private void UpsertProject(JsonElement project)
    {
        var id = Required(project, "id");
        if (Str(project, "archivedAt") is not null) { _projects.Remove(id); return; }
        var root = Str(project, "workspaceRoot");
        _projects[id] = new(Required(project, "title"), root is null ? null : NormalizeFolder(root));
    }

    private static string NormalizeFolder(string path) =>
        Path.TrimEndingDirectorySeparator(path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));

    private void UpsertThread(JsonElement thread)
    {
        var id = Required(thread, "id");
        var status = Str(thread, "activityRunStatus") ?? Required(thread, "status");
        var lineage = thread.GetProperty("lineage");
        var request = Obj(thread, "pendingRuntimeRequest");
        var kind = Str(request, "kind");
        var asked = Date(request, "createdAt");
        bool userAction = false, working = false;
        if (thread.TryGetProperty("pendingBackgroundTasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
            foreach (var task in tasks.EnumerateArray())
            {
                // T3 keeps a thread working while it awaits a background task, as its sidebar does.
                working |= Flag(task, "awaited") || Str(task, "kind") is "subagent" or "background_task";
                if (Flag(task, "needsUserAction"))
                {
                    userAction = true;
                    if (kind is null or "auth_refresh") kind = "user_input";
                    asked = Math.Max(asked, Date(task, "needsUserActionAt"));
                }
            }
        var sideChat = Flag(lineage, "sideChat");
        var active = userAction || (working && status != "failed") || Str(thread, "activeRunId") is not null || Flag(thread, "blockedOnThreadWait")
            || status is "preparing" or "queued" or "starting" or "running" or "waiting";
        _threads[id] = new(id, Required(thread, "projectId"), Str(Obj(thread, "modelSelection"), "model"),
            titles ? Str(thread, "title") : null, status, active, sideChat || Str(lineage, "relationshipToParent") == "subagent",
            Str(thread, "settledOverride") == "settled", Str(thread, "archivedAt") is not null || Str(thread, "deletedAt") is not null,
            Str(lineage, "parentThreadId"), Str(Obj(thread, "delegatedFrom"), "threadId"), sideChat,
            kind == "auth_refresh" ? null : kind, userAction || Flag(request, "userOnly"),
            !active && Str(thread, "interactionMode") == "plan" && Flag(thread, "hasActionableProposedPlan"),
            asked, Date(thread, "snoozedAt"), Date(thread, "snoozedUntil"), Date(thread, "createdAt"),
            Date(thread, "latestRunRequestedAt"), Date(thread, "latestRunStartedAt"), Date(thread, "latestRunCompletedAt"),
            Str(thread, "worktreePath") is { } worktree ? NormalizeFolder(worktree) : null);
    }

    // Shared with the CLI fallback and linked computers: a missing or mistyped field reads as absent.
    internal static JsonElement Obj(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
    internal static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static string Required(JsonElement e, string key) => Str(e, key) ?? throw new InvalidDataException();
    internal static bool Flag(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    internal static long Date(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
        && value.TryGetDateTimeOffset(out var time) ? time.ToUnixTimeMilliseconds() : 0;
}
