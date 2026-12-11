using System.Net.Http.Headers;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>The local shell omits other computers. Ask T3's local MCP server to read its existing links.</summary>
internal sealed class T3LinkedSessions(int pid, bool titles, Action changed, ILogger log)
{
    internal int Pid => pid;
    private volatile AgentSession[] _rows = [];
    internal AgentSession[] Rows => _rows;

    internal async Task RunAsync(Uri origin, Func<string[], CancellationToken, Task<string>> cli, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                {
                    BaseAddress = new Uri(origin, "/mcp"), Timeout = TimeSpan.FromSeconds(15),
                    MaxResponseContentBufferSize = 4 * 1024 * 1024
                };
                var token = (await cli(["auth", "session", "issue", "--scope", "orchestration:read",
                    "--subject", "mcp-client", "--ttl", "15m", "--label", "PhoneBox linked sessions", "--token-only"], ct)).Trim();
                if (token.Length == 0 || token.Any(char.IsWhiteSpace)) throw new InvalidDataException();
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
                var until = Environment.TickCount64 + 14 * 60_000;
                var client = new Client(http);
                await client.InitializeAsync(ct);
                while (Environment.TickCount64 < until)
                {
                    Publish(await client.ReadAsync(titles, log, ct));
                    await Task.Delay(3000, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (Unavailable(ex))
            {
                log.LogWarning("T3 Code linked sessions unavailable ({Kind})", ex.GetType().Name);
                Publish([]);
                await Task.Delay(30_000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private void Publish(AgentSession[] rows)
    {
        if (_rows.SequenceEqual(rows)) return;
        _rows = rows;
        changed();
    }

    private static bool Unavailable(Exception ex) => ex is OperationCanceledException or HttpRequestException
        or JsonException or IOException or InvalidDataException or InvalidOperationException or KeyNotFoundException
        or ArgumentException or TimeoutException or FormatException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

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
            using var response = await http.PostAsJsonAsync("", new { jsonrpc = "2.0", id = ++_id,
                method = "tools/call", @params = new { name, arguments } }, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return body.GetProperty("result").GetProperty("structuredContent");
        }

        internal async Task<AgentSession[]> ReadAsync(bool titles, ILogger log, CancellationToken ct)
        {
            if (Environment.TickCount64 >= _refresh)
            {
                var result = await CallAsync("t3_environment_links", new { }, ct);
                _links = result.GetProperty("links").EnumerateArray()
                    .Where(l => l.GetProperty("status").GetString() == "reachable")
                    .Select(l => l.GetProperty("environmentId").GetString()).OfType<string>().Distinct().ToArray();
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
                            .Select(t => t.Row with { Id = $"t3:{environmentId}:{t.Row.Id[3..]}" }));
                    _recent[environmentId] = (Environment.TickCount64, current.ToArray());
                    rows.AddRange(current);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && Unavailable(ex))
                {
                    // A single slow relay request should not clear a whole computer from the display.
                    if (_recent.TryGetValue(environmentId, out var last) && Environment.TickCount64 - last.At < 30_000)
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
                var next = page.GetProperty("nextCursor");
                if (next.ValueKind == JsonValueKind.Null) yield break;
                if (!next.TryGetInt32(out var offset) || offset <= cursor) throw new InvalidDataException();
                cursor = offset;
            }
        }
    }
}
