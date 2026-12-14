using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public sealed class T3ShellProjectionTests
{
    private static JsonElement Thread(string id, string project, string status = "completed", string? parent = null,
        string? request = null, bool settled = false, bool archived = false, bool sideChat = false,
        string? delegator = null, string? wake = null) => JsonSerializer.SerializeToElement(new
        {
            id,
            projectId = project,
            title = "Private thread",
            status,
            lineage = new { parentThreadId = parent, relationshipToParent = parent is null || sideChat ? null : "subagent", sideChat },
            delegatedFrom = delegator is null ? null : new { threadId = delegator },
            settledOverride = settled ? "settled" : "unsettled",
            archivedAt = archived ? "2026-12-11T00:00:00Z" : null,
            pendingRuntimeRequest = request is null ? null : new { kind = request, userOnly = true, createdAt = "2026-12-11T00:00:00Z" },
            snoozedUntil = wake,
            createdAt = "2026-12-11T00:00:00Z",
            modelSelection = new { model = "test" }
        });

    private static JsonElement Project(string id, string title, string root) =>
        JsonSerializer.SerializeToElement(new { id, title, workspaceRoot = root });

    private static JsonElement Snapshot(JsonElement[] projects, JsonElement[] threads, int version = 2) =>
        JsonSerializer.SerializeToElement(new { kind = "snapshot", snapshot = new { schemaVersion = version, projects, threads } });

    [Fact]
    public void CountsTheActiveSidebarAcrossProjectsAndOmitsNestedAndSettledRows()
    {
        var projection = new T3ShellProjection([], false);
        projection.Apply(Snapshot(
            [Project("regular", "Runfolio", Path.GetTempPath()), Project("scratch", "No project", Path.GetTempPath())],
            [Thread("parent", "regular", "running"), Thread("child", "regular", "running", parent: "parent", request: "user_input"),
             Thread("delegated", "regular", delegator: "parent"), Thread("remote", "regular", delegator: "absent"),
             Thread("side", "regular", parent: "parent", sideChat: true), Thread("finished", "scratch"),
             Thread("stop", "scratch", "interrupted", settled: true), Thread("fail", "regular", "failed", settled: true),
             Thread("archive", "regular", archived: true)]));
        var rows = projection.Rows(0).Rows;

        Assert.Equal(["t3:parent", "t3:remote", "t3:finished"], rows.Select(r => r.Id));
        Assert.Equal(["waiting", "completed", "completed"], rows.Select(r => r.Status));
        Assert.Equal(["Runfolio", "Runfolio", "No project"], rows.Select(r => r.Project));
        Assert.All(rows, row => Assert.Null(row.Title));
    }

    [Fact]
    public void AppliesRunTransitionsAndRemovalsWithoutClearingThreadsOnProjectEnrichment()
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var configured = OperatingSystem.IsWindows() ? root.ToUpperInvariant().Replace('\\', '/') : root;
        var projection = new T3ShellProjection([$"My label | {configured}"], true);
        projection.Apply(Snapshot([Project("project", "Regular", root), Project("extra", "Elsewhere", root + "-other")],
            [Thread("probe", "project", "preparing"), Thread("excluded", "extra")]));
        Assert.Equal("busy", Assert.Single(projection.Rows(0).Rows).Status);

        projection.Apply(JsonSerializer.SerializeToElement(new
        {
            kind = "snapshot", resolvedRepositoryIdentityRoots = new[] { root },
            snapshot = new { schemaVersion = 2, projects = new[] { Project("project", "Renamed", root) }, threads = Array.Empty<JsonElement>() }
        }));
        foreach (var (thread, expected) in new[] {
            (Thread("probe", "project", "running", request: "user_input"), "waiting"),
            (Thread("probe", "project"), "completed"), (Thread("probe", "project", "cancelled"), "stopped")
        })
        {
            projection.Apply(JsonSerializer.SerializeToElement(new { kind = "thread.updated", thread }));
            var row = Assert.Single(projection.Rows(0).Rows);
            Assert.Equal(expected, row.Status);
            Assert.Equal("My label", row.Project);
            Assert.Equal("Private thread", row.Title);
        }

        projection.Apply(JsonSerializer.SerializeToElement(new { kind = "thread.removed", threadId = "probe" }));
        Assert.Empty(projection.Rows(0).Rows);
    }

    [Fact]
    public void ShowsBackgroundTasksAsWorkOrAsUserActionOnTheParent()
    {
        var projection = new T3ShellProjection([], false);
        var child = JsonSerializer.SerializeToElement(new
        {
            id = "child", projectId = "p", status = "completed", delegatedFrom = new { threadId = "parent" },
            lineage = new { }, pendingBackgroundTasks = new[] { new { needsUserAction = true } }
        });
        var sleeper = JsonSerializer.SerializeToElement(new
        {
            id = "sleeper", projectId = "p", status = "completed", lineage = new { },
            pendingBackgroundTasks = new[] { new { kind = "command", awaited = true } }
        });
        projection.Apply(Snapshot([], [Thread("parent", "p", "running"), child, sleeper]));
        Assert.Equal(["parent:waiting", "sleeper:busy"], projection.Rows(0).Rows.Select(r => $"{r.Id[3..]}:{r.Status}").Order());
    }

    [Fact]
    public void KnowsTheFoldersOfListedProjectsAndOfTheirThreadWorktrees()
    {
        string Temp(string name) => Path.Combine(Path.GetTempPath(), name);
        JsonElement Run(string id, string project, string worktree) => JsonSerializer.SerializeToElement(new
        {
            id, projectId = project, status = "running", lineage = new { }, worktreePath = worktree
        });
        var projection = new T3ShellProjection([Temp("app")], false);
        projection.Apply(Snapshot([Project("app", "App", Temp("app")), Project("other", "Other", Temp("other"))],
            [Run("a", "app", Temp("app-worktree") + Path.DirectorySeparatorChar), Run("o", "other", Temp("other-worktree"))]));

        Assert.True(projection.Shows(Temp("app")));
        Assert.True(projection.Shows(Temp("app-worktree")));
        Assert.True(projection.Shows(Path.Combine(Temp("linked"), "app-worktree"))); // the same worktree through a link
        Assert.False(projection.Shows(Temp("other-worktree")));
        Assert.False(projection.Shows(Temp("other")));
    }

    [Fact]
    public void RechecksSnoozeAtItsExpiryAndRejectsUnknownSnapshotSchemas()
    {
        const string wake = "2026-12-12T00:00:00Z";
        var until = DateTimeOffset.Parse(wake).ToUnixTimeMilliseconds();
        var projection = new T3ShellProjection([], false);

        Assert.Throws<InvalidDataException>(() => projection.Apply(Snapshot([], [], version: 3)));
        Assert.False(projection.Ready);
        projection.Apply(Snapshot([], [Thread("snoozed", "scratch", wake: wake)]));
        Assert.Empty(projection.Rows(until - 1).Rows);
        Assert.Equal(until, projection.Rows(until - 1).WakeAt);
        Assert.Equal("completed", Assert.Single(projection.Rows(until).Rows).Status);
    }
}
