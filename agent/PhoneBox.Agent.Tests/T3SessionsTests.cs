using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class T3SessionsTests
{
    [Theory]
    [InlineData("{}", false, false)]
    [InlineData("""{"t3":{"sessions":"true","linkedEnvironments":"true","shareSessionTitles":{"enabled":true}}}""", false, false)]
    [InlineData("""{"t3":{"sessions":true,"linkedEnvironments":true,"shareSessionTitles":true,"projectFolders":["private-folder"]}}""", true, true)]
    public void OnlyLiteralOptInValuesEnableReadingAndSharing(string json, bool watch, bool titles)
    {
        var config = JsonSerializer.Deserialize<AgentConfig>(json, ConfigStore.ReadOpts)!;
        Assert.Equal(watch, config.T3.Sessions);
        Assert.Equal(watch, config.T3.LinkedEnvironments);
        Assert.Equal(titles, config.T3.ShareSessionTitles);
        Assert.DoesNotContain("t3", JsonSerializer.SerializeToElement(config.ToPublic(), ConfigStore.WriteOpts)
            .EnumerateObject().Select(p => p.Name));
    }

    [Theory]
    [InlineData(false, true, """[{"type":"sessions"}]""", false)]
    [InlineData(true, false, """[{"type":"sessions"}]""", false)]
    [InlineData(true, true, """[{"type":"clock"}]""", false)]
    [InlineData(true, true, """[{"type":"sessions"}]""", true)]
    [InlineData(true, true, """[{"type":"stack","options":{"widgets":[{"type":"sessions"}]}}]""", true)]
    [InlineData(true, true, """[{"type":"stack","options":{"widgets":[{"type":"sessions","enabled":false}]}}]""", false)]
    public void DemandIncludesEnabledStackChildren(bool watch, bool page, string widgets, bool expected)
    {
        var config = JsonSerializer.Deserialize<AgentConfig>($$"""
            {"pages":[{"enabled":{{(page ? "true" : "false")}},"widgets":{{widgets}}}]}
            """, ConfigStore.ReadOpts)!;
        config.T3.Sessions = watch;
        Assert.False(T3Sessions.Wanted(config));
        config.T3.ProjectFolders = [Path.GetTempPath()];
        Assert.Equal(expected, T3Sessions.Wanted(config));
    }

    [Fact]
    public void RequiresADecodableLocalRuntimeFileAndALivePid()
    {
        var path = Path.Combine(Path.GetTempPath(), "pb-t3-runtime-" + Guid.NewGuid());
        try
        {
            Assert.Equal(0, T3Sessions.LiveServerPid(path, _ => true));
            File.WriteAllText(path, """{"pid":123,"origin":"http://127.0.0.1:3773"}""");
            Assert.Equal(0, T3Sessions.LiveServerPid(path, _ => false));
            Assert.Equal(123, T3Sessions.LiveServerPid(path, id => id == 123));
            foreach (var bad in new[] { """{"pid":-1,"origin":"http://localhost"}""", """{"pid":123,"origin":"https://example.org"}""", "{" })
            {
                File.WriteAllText(path, bad);
                Assert.Equal(0, T3Sessions.LiveServerPid(path, _ => true));
            }
        }
        finally { File.Delete(path); }
    }

    private static string Thread(string id, string status, string extra = "") => $$"""
        {"threadId":"{{id}}","status":"{{status}}","model":"gpt-6.1-terra","title":"Private title",
         "createdAt":"2026-12-10T12:00:00Z","updatedAt":"2026-12-10T12:00:01Z"{{extra}}}
        """;

    [Theory]
    [InlineData("queued", "", "busy", false)]
    [InlineData("preparing", "", "busy", false)]
    [InlineData("starting", "", "busy", false)]
    [InlineData("running", "", "busy", true)]
    [InlineData("running", ""","waitingForInput":false""", "busy", false)]
    [InlineData("running", ""","waitingForInput":true""", "waiting", false)]
    [InlineData("waiting", ""","waitingForInput":true""", "waiting", false)]
    [InlineData("waiting", ""","waitingForInput":false""", "busy", false)]
    [InlineData("completed", ""","settled":false""", "completed", false)]
    [InlineData("interrupted", "", "stopped", false)]
    [InlineData("cancelled", "", "stopped", false)]
    [InlineData("failed", "", "failed", false)]
    [InlineData("idle", "", "unknown", false)]
    [InlineData("waiting", "", "busy", true)]
    [InlineData("future-state", "", "unknown", false)]
    public void MapsStatusAndProbesActiveThreadsWithoutTheFlag(
        string status, string extra, string expected, bool needsProbe)
    {
        var thread = Assert.Single(T3Sessions.ParseList("[" + Thread("id", status, extra) + "]", "Renamed project", true));
        Assert.Equal(expected, thread.Row.Status);
        Assert.Equal(needsProbe, thread.NeedsProbe);
        Assert.Equal("t3:id", thread.Row.Id);
        Assert.Equal("t3", thread.Row.Tool);
        Assert.Equal("Renamed project", thread.Row.Name);
        Assert.Equal(thread.Row.Name, thread.Row.Project);
        Assert.Equal("gpt-6.1-terra", thread.Row.Model);
        Assert.Null(thread.Row.Pid);
    }

    [Fact]
    public void SkipsMalformedHiddenAndSettledCompletedRowsIndividually()
    {
        var rows = new[] {
            "123", """{"threadId":false}""", Thread("bad", "running", ",\"waitingForInput\":\"true\""),
            Thread("bad-unicode", "running").Replace("Private title", @"\uD800"),
            Thread("archived", "running", ""","archived":true"""),
            Thread("snoozed", "running", ""","snoozed":true"""),
            Thread("settled", "completed", ""","settled":true"""),
            Thread("settled-failure", "failed", ""","settled":true"""),
            Thread("settled-stop", "interrupted", ""","settled":true"""),
            Thread("visible", "completed")
        };
        Assert.Equal("t3:visible", Assert.Single(T3Sessions.ParseList("[" + string.Join(",", rows) + "]", "Project", true)).Row.Id);
        Assert.ThrowsAny<JsonException>(() => T3Sessions.ParseList("{", "Project", false));
        Assert.Throws<JsonException>(() => T3Sessions.ParseList("""{"threads":[]}""", "Project", false));
    }

    [Fact]
    public void TitlesAreRemovedFromAlreadyReadRowsWhenSharingIsOff()
    {
        var json = "[" + Thread("id", "completed") + "]";
        Assert.Null(Assert.Single(T3Sessions.ParseList(json, "Project", false)).Row.Title);
        var cached = Assert.Single(T3Sessions.ParseList(json, "Project", true)).Row;
        Assert.Equal("Private title", Assert.Single(T3Sessions.ShareTitles([cached], true)).Title);
        var hidden = Assert.Single(T3Sessions.ShareTitles([cached], false));
        Assert.Null(hidden.Title);
        Assert.Equal("Project", hidden.Name);
        Assert.Equal("Project", hidden.Project);
    }

    [Fact]
    public void PendingRequestCountDetectsQuestionsAndApprovals()
    {
        Assert.True(T3Sessions.HasPendingRequest("""{"thread":{"threadId":"id","pendingRequestCount":1},"messages":[]}""", "id"));
        Assert.False(T3Sessions.HasPendingRequest("""{"thread":{"threadId":"id","pendingRequestCount":0}}""", "id"));
        Assert.Throws<JsonException>(() => T3Sessions.HasPendingRequest("""{"thread":{"threadId":"other","pendingRequestCount":1}}""", "id"));
    }

    [Fact]
    public async Task AllProjectsFallbackPollsByIdWithoutNeedingASavedFolder()
    {
        using var doc = JsonDocument.Parse("""
            {"projects":[{"id":"scratch","title":"No project","archivedAt":null,"deletedAt":null},
                         {"id":"old","title":"Old","archivedAt":"2026-12-11T00:00:00Z"},
                         {"id":"gone","title":"Gone","deletedAt":"2026-12-11T00:00:00Z"},
                         {"id":"--help","title":"Invalid"}]}
            """);
        var project = Assert.Single(T3LiveShell.ParseProjects(doc.RootElement));
        var monitor = new T3Sessions(new ConfigStore("unused.json"), NullLogger<T3Sessions>.Instance);
        var poll = await monitor.PollProjectAsync(project, false, null, args =>
        {
            Assert.Equal(["thread", "list", "--json", "--project", "scratch"], args);
            return Task.FromResult("[" + Thread("id", "completed") + "]");
        }, default);
        Assert.Equal("No project", Assert.Single(poll.Rows).Project);
    }

    [Fact]
    public async Task EveryRunningThreadIsCheckedOnEachPollAndCompletesWithoutAnotherProbe()
    {
        var monitor = new T3Sessions(new ConfigStore("unused.json"), NullLogger<T3Sessions>.Instance);
        var project = new T3Sessions.Project(Path.GetTempPath(), "Project");
        var threads = "[" + string.Join(",", new[] { "a", "b", "c" }.Select(id => Thread(id, "running"))) + "]";
        var pending = 1;
        var probes = new System.Collections.Concurrent.ConcurrentBag<string>();
        Task<string> Run(string[] args)
        {
            if (args[1] == "list") return Task.FromResult(threads);
            var id = args[^1];
            probes.Add(id);
            return Task.FromResult(JsonSerializer.Serialize(new { thread = new { threadId = id, pendingRequestCount = id == "c" ? pending : 0 } }));
        }

        var first = await monitor.PollProjectAsync(project, false, null, Run, default);
        Assert.Equal(new[] { "a", "b", "c" }, probes.Order());
        Assert.Equal("waiting", Assert.Single(first.Rows, row => row.Id == "t3:c").Status);
        pending = 0;
        probes.Clear();

        var second = await monitor.PollProjectAsync(project, false, first, Run, default);
        Assert.Equal(new[] { "a", "b", "c" }, probes.Order());
        Assert.Equal("busy", Assert.Single(second.Rows, row => row.Id == "t3:c").Status);
        probes.Clear();
        threads = threads.Replace(Thread("c", "running"), Thread("c", "completed"));

        var third = await monitor.PollProjectAsync(project, false, second, Run, default);
        Assert.Equal(new[] { "a", "b" }, probes.Order());
        Assert.Equal("completed", Assert.Single(third.Rows, row => row.Id == "t3:c").Status);
    }

    [Fact]
    public async Task AFailedDetailReadDoesNotDelayOtherThreadsOrBackOffTheProject()
    {
        var monitor = new T3Sessions(new ConfigStore("unused.json"), NullLogger<T3Sessions>.Instance);
        var project = new T3Sessions.Project(Path.GetTempPath(), "Project");
        var threads = "[" + Thread("a", "running") + "," + Thread("b", "running") + "]";
        var fail = false;
        Task<string> Run(string[] args) => args[1] switch
        {
            "list" => Task.FromResult(threads),
            _ when fail && args[^1] == "a" => throw new TimeoutException(),
            _ => Task.FromResult(JsonSerializer.Serialize(new { thread = new { threadId = args[^1], pendingRequestCount = 1 } })),
        };

        var first = await monitor.PollProjectAsync(project, false, null, Run, default);
        fail = true;
        threads = threads.Replace(Thread("b", "running"), Thread("b", "completed"));
        var second = await monitor.PollProjectAsync(project, false, first, Run, default);

        Assert.Equal(first.Backoff, second.Backoff);
        Assert.Equal("waiting", Assert.Single(second.Rows, row => row.Id == "t3:a").Status);
        Assert.Equal("completed", Assert.Single(second.Rows, row => row.Id == "t3:b").Status);
    }

    [Fact]
    public void RequiresAProcessChainToTheLiveT3Server()
    {
        var parents = new Dictionary<int, int?> { [20] = 10, [30] = 20, [40] = 1, [60] = 70, [70] = 60 };
        int? Parent(int pid) => parents.GetValueOrDefault(pid);

        Assert.True(T3ProviderSessions.IsDescendant(20, 10, Parent));
        Assert.True(T3ProviderSessions.IsDescendant(30, 10, Parent));
        Assert.False(T3ProviderSessions.IsDescendant(30, 0, Parent));
        Assert.False(T3ProviderSessions.IsDescendant(30, 99, Parent));
        Assert.False(T3ProviderSessions.IsDescendant(10, 10, Parent));
        Assert.False(T3ProviderSessions.IsDescendant(40, 10, Parent));
        Assert.False(T3ProviderSessions.IsDescendant(60, 10, Parent));
    }

    [Fact]
    public void MatchesWritableCodexRolloutsUnderTheSessionsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "a home", ".codex", "sessions");
        var rollout = Path.Combine("2026", "12", "10", "rollout-example.jsonl");
        var files = $"""
            p20
            f10
            au
            n{Path.Combine(root, rollout)}
            f11
            aw
            n{Path.Combine(root + "-other", rollout)}
            f12
            aw
            n{Path.Combine(root, "history.jsonl")}
            f13
            ar
            n{Path.Combine(root, "rollout-read-only.jsonl")}
            f14
            n{Path.Combine(root, "rollout-unknown-access.jsonl")}
            """;
        Assert.Equal("codex:rollout-example.jsonl", Assert.Single(T3ProviderSessions.CodexRollouts(files, root)));
    }

    [Fact]
    public async Task KeepsActiveThreadsAndTheNewestHistoryRows()
    {
        var monitor = new T3Sessions(new ConfigStore("unused.json"), NullLogger<T3Sessions>.Instance);
        var project = new T3Sessions.Project(Path.GetTempPath(), "Project");
        var history = Enumerable.Range(0, 60).Select(i => Thread($"finished-{i}", "completed")
            .Replace("12:00:01Z", $"12:00:{i:00}Z", StringComparison.Ordinal));
        var threads = history.Append(Thread("busy", "running", ""","waitingForInput":false"""))
            .Append(Thread("waiting", "running", ""","waitingForInput":true"""));
        var json = "[" + string.Join(",", threads) + "]";
        var poll = await monitor.PollProjectAsync(project, false, null, _ => Task.FromResult(json), default);

        Assert.Equal(50, poll.Rows.Count(row => row.Status == "completed"));
        Assert.Contains(poll.Rows, row => row.Id == "t3:busy" && row.Status == "busy");
        Assert.Contains(poll.Rows, row => row.Id == "t3:waiting" && row.Status == "waiting");
        Assert.Contains(poll.Rows, row => row.Id == "t3:finished-10");
        Assert.DoesNotContain(poll.Rows, row => row.Id == "t3:finished-9");
    }
}
