using System.Net.Http.Headers;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Threads on the computers linked in T3 Code, which the local sidebar stream omits. The local T3 Code
/// server's MCP endpoint reads them over T3 Code's own links; PhoneBox only talks to loopback.</summary>
internal sealed class T3LinkedSessions(bool titles, Action changed, ILogger log)
{
    private volatile AgentSession[] _rows = [];
    internal AgentSession[] Rows => _rows;

    internal async Task RunAsync(Uri origin, Func<string[], CancellationToken, Task<string>> cli, CancellationToken ct)
    {
        var delay = T3Sessions.IntervalMs;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                {
                    BaseAddress = new Uri(origin, "/mcp"), Timeout = TimeSpan.FromSeconds(15),
                    MaxResponseContentBufferSize = 4 * 1024 * 1024
                };
                var token = await T3LiveShell.IssueTokenAsync(cli, "PhoneBox linked sessions", ["--subject", "mcp-client"], ct);
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
                var client = new Client(http);
                await client.InitializeAsync(ct);
                // The session lasts 15 minutes: a new one is issued before it ends.
                for (var until = Environment.TickCount64 + 14 * 60_000; Environment.TickCount64 < until;)
                {
                    Publish(await client.ReadAsync(titles, log, ct));
                    delay = T3Sessions.IntervalMs;
                    await Task.Delay(T3Sessions.IntervalMs, ct);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogWarning("T3 Code linked sessions unavailable ({Kind})", ex.GetType().Name);
                Publish([]);
                await Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                delay = Math.Min(delay * 2, T3Sessions.MaxBackoffMs);
            }
        }
        Publish([]);
    }

    private void Publish(AgentSession[] rows)
    {
        if (_rows.SequenceEqual(rows)) return;
        _rows = rows;
        changed();
    }

    internal sealed class Client(HttpClient http)
    {
        private int _id;
        private readonly Dictionary<string, Dictionary<string, string>> _projects = [];
        private readonly Dictionary<string, (long At, AgentSession[] Rows)> _recent = [];
        private string[] _links = [];
        private long _refresh;

        internal async Task InitializeAsync(CancellationToken ct)
        {
            using var response = await http.PostAsJsonAsync("", new { jsonrpc = "2.0", id = ++_id, method = "initialize",
                @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "PhoneBox", version = "1" } } }, ct);
            response.EnsureSuccessStatusCode();
            http.DefaultRequestHeaders.Add("Mcp-Session-Id", response.Headers.GetValues("Mcp-Session-Id").Single());
            using var ready = await http.PostAsJsonAsync("", new { jsonrpc = "2.0", method = "notifications/initialized" }, ct);
            ready.EnsureSuccessStatusCode();
        }

        private async Task<JsonElement> CallAsync(string name, object arguments, CancellationToken ct)
        {
            var id = ++_id;
            using var response = await http.PostAsJsonAsync("", new { jsonrpc = "2.0", id,
                method = "tools/call", @params = new { name, arguments } }, ct);
            response.EnsureSuccessStatusCode();
            // A streamable HTTP server may answer with server-sent events: the reply is the data line with this id.
            var text = await response.Content.ReadAsStringAsync(ct);
            foreach (var data in text.TrimStart().StartsWith('{') ? new[] { text }
                : text.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal)).Select(line => line[5..]))
            {
                using var message = JsonDocument.Parse(data);
                if (message.RootElement.TryGetProperty("id", out var reply) && reply.ValueKind == JsonValueKind.Number && reply.GetInt32() == id)
                    return message.RootElement.GetProperty("result").GetProperty("structuredContent").Clone();
            }
            throw new InvalidDataException();
        }

        internal async Task<AgentSession[]> ReadAsync(bool titles, ILogger log, CancellationToken ct)
        {
            if (Environment.TickCount64 >= _refresh)
            {
                var result = await CallAsync("t3_environment_links", new { }, ct);
                _links = result.GetProperty("links").EnumerateArray()
                    .Where(l => T3ShellProjection.Str(l, "status") == "reachable")
                    .Select(l => T3ShellProjection.Str(l, "environmentId")).OfType<string>().Distinct().ToArray();
                _projects.Clear();
                foreach (var removed in _recent.Keys.Except(_links).ToArray()) _recent.Remove(removed);
                _refresh = Environment.TickCount64 + 60_000;
            }
            var rows = new List<AgentSession>();
            foreach (var environmentId in _links)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!_projects.TryGetValue(environmentId, out var names))
                    {
                        names = [];
                        await foreach (var page in Pages("projects", environmentId, ct))
                            foreach (var project in T3LiveShell.ParseProjects(page))
                                names[project.Selector] = project.Name;
                        _projects[environmentId] = names;
                    }
                    var current = new List<AgentSession>();
                    await foreach (var page in Pages("threads", environmentId, ct))
                        current.AddRange(T3Sessions.ParseList(page.GetProperty("threads"), "No project", titles, names)
                            .Select(row => row with { Id = $"t3:{environmentId}:{row.Id[3..]}" }));
                    _recent[environmentId] = (Environment.TickCount64, current.ToArray());
                    rows.AddRange(current);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // One slow relay request should not blank a whole computer: its last rows stay for a minute.
                    if (_recent.TryGetValue(environmentId, out var last) && Environment.TickCount64 - last.At < 60_000)
                        rows.AddRange(last.Rows);
                    else log.LogWarning("T3 Code linked computer unavailable ({Kind})", ex.GetType().Name);
                }
            }
            return rows.DistinctBy(s => s.Id).ToArray();
        }

        private async IAsyncEnumerable<JsonElement> Pages(string kind, string environmentId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var cursor = 0;
            while (true)
            {
                var page = kind == "projects"
                    ? await CallAsync("t3_project_list", new { environmentId, cursor, limit = 100 }, ct)
                    : await CallAsync("t3_thread_list", new { environmentId, cursor, limit = 100,
                        allProjects = true, settled = false, snoozed = false, includeSubagents = false }, ct);
                yield return page;
                if (!page.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null) yield break;
                if (!next.TryGetInt32(out var offset) || offset <= cursor) throw new InvalidDataException();
                cursor = offset;
            }
        }
    }
}
