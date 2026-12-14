using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class T3SessionsTests
{
    [Theory]
    [InlineData("{}", false, false, 0)]
    [InlineData("""{"t3":false}""", false, false, 0)]
    [InlineData("""{"t3":{"sessions":"true","shareSessionTitles":{"enabled":true},"projectFolders":"/work"}}""", false, false, 0)]
    [InlineData("""{"t3":{"sessions":true,"shareSessionTitles":true,"projectFolders":[" /work ","",7,"/work"]}}""", true, true, 1)]
    public void OnlyLiteralOptInValuesEnableReadingAndSharing(string json, bool watch, bool titles, int folders)
    {
        var store = new ConfigStore(Path.Combine(Path.GetTempPath(), "pb-t3-" + Guid.NewGuid() + ".json"));
        try
        {
            File.WriteAllText(store.Path, json);
            var config = store.Get();
            Assert.Equal(watch, config.T3.Sessions);
            Assert.Equal(titles, config.T3.ShareSessionTitles);
            Assert.Equal(folders, config.T3.ProjectFolders.Count);
            Assert.DoesNotContain("t3", JsonSerializer.SerializeToElement(config.ToPublic(), ConfigStore.WriteOpts)
                .EnumerateObject().Select(p => p.Name));
        }
        finally { File.Delete(store.Path); }
    }

    [Theory]
    [InlineData(false, true, """[{"type":"sessions"}]""", false)]
    [InlineData(true, false, """[{"type":"sessions"}]""", false)]
    [InlineData(true, true, """[{"type":"clock"}]""", false)]
    [InlineData(true, true, """[{"type":"sessions"}]""", true)]
    [InlineData(true, true, """[{"type":"stack","options":{"widgets":[{"type":"sessions"}]}}]""", true)]
    [InlineData(true, true, """[{"type":"stack","options":{"widgets":[{"type":"sessions","enabled":false}]}}]""", false)]
    public void RunsOnlyWithTheSwitchAndASessionsWidgetOnAnEnabledPage(bool watch, bool page, string widgets, bool expected)
    {
        var config = JsonSerializer.Deserialize<AgentConfig>($$"""
            {"pages":[{"enabled":{{(page ? "true" : "false")}},"widgets":{{widgets}}}]}
            """, ConfigStore.ReadOpts)!;
        config.T3.Sessions = watch;
        Assert.Equal(expected, T3Sessions.Wanted(config));
    }

    [Fact]
    public void RequiresADecodableLocalRuntimeFileAndALivePid()
    {
        var path = Path.Combine(Path.GetTempPath(), "pb-t3-runtime-" + Guid.NewGuid());
        try
        {
            Assert.Null(T3Sessions.ReadLiveServer(path, _ => true));
            File.WriteAllText(path, """{"pid":123,"origin":"http://127.0.0.1:3773"}""");
            Assert.Null(T3Sessions.ReadLiveServer(path, _ => false));
            Assert.Equal(new(123, new Uri("http://127.0.0.1:3773")), T3Sessions.ReadLiveServer(path, id => id == 123));
            foreach (var bad in new[] { """{"pid":-1,"origin":"http://localhost"}""", """{"pid":123,"origin":"https://example.org"}""",
                """{"pid":123,"origin":"http://user@127.0.0.1"}""", "{" })
            {
                File.WriteAllText(path, bad);
                Assert.Null(T3Sessions.ReadLiveServer(path, _ => true));
            }
        }
        finally { File.Delete(path); }
    }

    private static string Thread(string id, string status, string extra = "") => $$"""
        {"threadId":"{{id}}","status":"{{status}}","model":"gpt-6.1-terra","title":"Private title",
         "createdAt":"2026-12-10T12:00:00Z","updatedAt":"2026-12-10T12:00:01Z"{{extra}}}
        """;

    [Theory]
    [InlineData("queued", "", "busy")]
    [InlineData("running", ""","waitingForInput":false""", "busy")]
    [InlineData("running", ""","waitingForInput":true""", "waiting")]
    [InlineData("waiting", ""","waitingForInput":false""", "busy")]
    [InlineData("running", "", "unknown")] // an older CLI lists a question as running
    [InlineData("waiting", "", "unknown")]
    [InlineData("completed", ""","settled":false""", "completed")]
    [InlineData("interrupted", "", "stopped")]
    [InlineData("cancelled", "", "stopped")]
    [InlineData("failed", "", "failed")]
    [InlineData("future-state", "", "unknown")]
    public void MapsTheListedStatus(string status, string extra, string expected)
    {
        var row = Assert.Single(T3Sessions.ParseList("[" + Thread("id", status, extra) + "]", "Renamed project", true));
        Assert.Equal(expected, row.Status);
        Assert.Equal(("t3:id", "t3", "Renamed project", "Renamed project", "gpt-6.1-terra", "Private title", null),
            (row.Id, row.Tool, row.Name, row.Project, row.Model, row.Title, row.Pid));
        // a row read while titles were shared loses its title as soon as sharing is off
        Assert.Null(Assert.Single(T3Sessions.ShareTitles([row], false)).Title);
    }

    [Fact]
    public void SkipsMalformedHiddenAndSettledRowsIndividually()
    {
        var rows = new[] {
            "123", """{"threadId":false}""", Thread("bad", "running", ",\"waitingForInput\":\"true\""),
            Thread("no-date", "running").Replace("2026-12-10T12:00:00Z", "yesterday"),
            Thread("archived", "running", ""","archived":true"""), Thread("snoozed", "running", ""","snoozed":true"""),
            Thread("settled", "completed", ""","settled":true"""), Thread("subagent", "running", ""","relationshipToParent":"subagent" """),
            Thread("delegated", "running", ""","delegatedFrom":{"threadId":"parent"}"""), Thread("visible", "completed"),
        };
        var visible = Assert.Single(T3Sessions.ParseList("[" + string.Join(",", rows) + "]", "Project", false));
        Assert.Equal(("t3:visible", null), (visible.Id, visible.Title));
        Assert.ThrowsAny<JsonException>(() => T3Sessions.ParseList("{", "Project", false));
        Assert.Throws<JsonException>(() => T3Sessions.ParseList("""{"threads":[]}""", "Project", false));
    }

    [Fact]
    public async Task APollKeepsActiveThreadsAndTheNewestHistoryAndBacksOffOnlyWhenEveryProjectFails()
    {
        var monitor = new T3Sessions(new ConfigStore("unused.json"), NullLogger<T3Sessions>.Instance);
        var history = Enumerable.Range(0, 60).Select(i => Thread($"finished-{i}", "completed").Replace("12:00:01Z", $"12:00:{i:00}Z"));
        var json = "[" + string.Join(",", history.Append(Thread("busy", "running", ""","waitingForInput":false"""))) + "]";
        T3Sessions.Project[] projects = [new("/work/a", "A"), new("/work/b", "B")];
        Task<string> Run(string[] args, CancellationToken _) => args[^1] == "/work/a" ? Task.FromResult(json) : throw new IOException();

        var rows = (await monitor.PollAsync(projects, false, Run, default))!.Select(row => row.Id).ToArray();
        Assert.Equal(51, rows.Length);
        Assert.Subset(rows.ToHashSet(), new HashSet<string> { "t3:busy", "t3:finished-10" });
        Assert.DoesNotContain("t3:finished-9", rows);
        Assert.Null(await monitor.PollAsync(projects[1..], false, Run, default));
    }

    // A folder entry must be fully qualified, which "/work/app" is not on Windows.
    private static readonly string AppFolder = OperatingSystem.IsWindows() ? @"C:\work\app" : "/work/app";

    [Fact]
    public void ParsesTheServersProjectsForTheFallback()
    {
        using var doc = JsonDocument.Parse("""
            {"projects":[{"id":"scratch","title":"No project","archivedAt":null},{"id":"old","title":"Old","archivedAt":"2026-12-11T00:00:00Z"},
                         {"id":"gone","title":"Gone","deletedAt":"2026-12-11T00:00:00Z"},{"id":"--help","title":"Invalid"}]}
            """);
        Assert.Equal(new T3Sessions.Project("scratch", "No project"), Assert.Single(T3LiveShell.ParseProjects(doc.RootElement)));
        Assert.Equal(new T3Sessions.Project(AppFolder, "My app"), T3Sessions.Project.Parse($" My app | {AppFolder}{Path.DirectorySeparatorChar} "));
        Assert.Null(T3Sessions.Project.Parse("relative/folder"));
    }

    [Fact]
    public void AProviderIsAStreamJsonDescendantOfTheLiveServer()
    {
        var parents = new Dictionary<int, int?> { [20] = 10, [30] = 20, [40] = 1, [60] = 70, [70] = 60 };
        string Args(int pid) => pid == 20 ? "--verbose" : "--output-format stream-json --verbose";
        bool Provider(int pid, int server) => T3Sessions.IsProvider(pid, server, p => parents.GetValueOrDefault(p), Args);

        Assert.True(Provider(30, 10));
        Assert.False(Provider(20, 10)); // claude typed into a T3 Code terminal
        Assert.False(Provider(30, 0));
        Assert.False(Provider(30, 99));
        Assert.False(Provider(10, 10));
        Assert.False(Provider(40, 10));
        Assert.False(Provider(60, 10)); // a parent loop ends

        // With a folder list, only the stream knows which folders stand for a listed project: the CLI fallback hides nothing.
        foreach (var (json, folder, covered) in new[] { ("""{"t3":{}}""", "/other", true), ("""{"t3":{"projectFolders":["work/app"]}}""", "/other", true),
            ("""{"t3":{"projectFolders":[""" + JsonSerializer.Serialize(AppFolder) + "]}}", AppFolder, false) })
        {
            var store = new ConfigStore(Path.Combine(Path.GetTempPath(), "pb-t3-" + Guid.NewGuid() + ".json"));
            try
            {
                File.WriteAllText(store.Path, json);
                Assert.Equal(covered, new T3Sessions(store, NullLogger<T3Sessions>.Instance).Covers(folder));
            }
            finally { File.Delete(store.Path); }
        }
    }

    [Fact]
    public void FindsTheCliBehindBothWindowsLaunchers()
    {
        var root = Directory.CreateTempSubdirectory("pb-t3-cli-").FullName;
        try
        {
            var (t3Home, userHome) = (Path.Combine(root, ".t3"), Path.Combine(root, "home"));
            Directory.CreateDirectory(Path.Combine(t3Home, "bin"));
            Directory.CreateDirectory(Path.Combine(userHome, ".local", "bin"));
            Assert.Null(T3Sessions.CliStart(t3Home, userHome, windows: true));

            // The standalone installer: a launcher in ~/.local/bin that names a versioned t3.exe under the T3 home.
            var native = Path.Combine(t3Home, "runtime", "versions", "0.1.16", "t3.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(native)!);
            File.WriteAllText(native, "");
            File.WriteAllText(Path.Combine(userHome, ".local", "bin", "t3.cmd"), $"@echo off\r\n\"{native}\" %*\r\n");
            Assert.Equal(native, T3Sessions.CliStart(t3Home, userHome, windows: true)!.FileName);
            File.WriteAllText(Path.Combine(userHome, ".local", "bin", "t3.cmd"), $"@echo off\r\n\"{Path.Combine(root, "t3.exe")}\" %*\r\n");
            Assert.Null(T3Sessions.CliStart(t3Home, userHome, windows: true));

            // The desktop app: a launcher in ~/.t3/bin that runs the bundled CLI through the app's own executable.
            var app = Path.Combine(root, "T3 Code", "T3 Code.exe");
            var archive = Path.Combine(root, "T3 Code", "resources", "server.asar");
            var entry = Path.Combine(archive, "apps", "server", "dist", "bin.mjs");
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            File.WriteAllText(app, "");
            File.WriteAllText(archive, "");
            var shim = Path.Combine(t3Home, "bin", "t3.cmd");
            File.WriteAllText(shim, $"@echo off\r\nrem Written by T3 Code: runs the desktop app's bundled t3 CLI.\r\n:run\r\n\"{app}\" \"{entry}\" %*\r\n");
            var desktop = T3Sessions.CliStart(t3Home, userHome, windows: true)!;
            Assert.Equal(app, desktop.FileName);
            Assert.Equal([entry], desktop.ArgumentList);
            Assert.Equal("1", desktop.Environment["ELECTRON_RUN_AS_NODE"]);
            Assert.Equal(shim, desktop.Environment["T3CODE_CLI_PATH"]);
            File.WriteAllText(shim, $"@echo off\r\nrem Written by T3 Code: runs the desktop app's bundled t3 CLI.\r\n:run\r\n\"{app}\" \"{Path.Combine(root, "other.mjs")}\" %*\r\n");
            Assert.Null(T3Sessions.CliStart(t3Home, userHome, windows: true));
        }
        finally { Directory.Delete(root, true); }
    }
}
