using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class T3LinkedSessionsTests
{
    [Fact]
    public async Task ReadsOnlyReachableLinksAndKeepsDistinctThreadsAcrossPagesAndComputers()
    {
        using var http = new HttpClient(new LinkedServer()) { BaseAddress = new Uri("http://localhost/mcp") };
        var client = new T3LinkedSessions.Client(http);
        await client.InitializeAsync(default);
        var rows = await client.ReadAsync(false, NullLogger.Instance, default);
        Assert.Equal(["t3:a:run", "t3:a:ask", "t3:b:run", "t3:b:ask"], rows.Select(r => r.Id));
        Assert.Equal(["busy", "waiting", "busy", "waiting"], rows.Select(r => r.Status));
        Assert.All(rows, row => { Assert.Equal("Example", row.Project); Assert.Null(row.Title); });
    }

    private sealed class LinkedServer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (body.GetProperty("method").GetString() == "initialize")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Add("Mcp-Session-Id", "test");
                return response;
            }
            Assert.Equal("test", request.Headers.GetValues("Mcp-Session-Id").Single());
            if (body.GetProperty("method").GetString() == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            var id = body.GetProperty("id").GetInt32();
            var call = body.GetProperty("params");
            var args = call.GetProperty("arguments");
            var name = call.GetProperty("name").GetString();
            if (name == "t3_environment_links")
                return Result(id, new { links = new[] { new { environmentId = "a", status = "reachable" },
                    new { environmentId = "old", status = "expired" }, new { environmentId = "b", status = "reachable" } } });
            Assert.Contains(args.GetProperty("environmentId").GetString(), new[] { "a", "b" });
            if (name == "t3_project_list")
                return Result(id, new { projects = new[] { new { id = "p", title = "Example" } } });
            Assert.Equal("t3_thread_list", name);
            Assert.True(args.GetProperty("allProjects").GetBoolean());
            foreach (var key in new[] { "settled", "snoozed", "includeSubagents" }) Assert.False(args.GetProperty(key).GetBoolean());
            var first = args.GetProperty("cursor").GetInt32() == 0;
            // thread pages come as server-sent events, after a notification
            return Result(id, new { threads = new[] { new {
                threadId = first ? "run" : "ask", projectId = "p", status = "running", waitingForInput = !first,
                title = "Private", model = "test", relationshipToParent = (string?)null,
                createdAt = "2026-12-11T12:00:00Z", updatedAt = "2026-12-11T12:00:01Z"
            } }, nextCursor = first ? 1 : (int?)null }, events: true);
        }

        private static HttpResponseMessage Result(int id, object structuredContent, bool events = false)
        {
            var reply = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { structuredContent } });
            return new(HttpStatusCode.OK) { Content = new StringContent(events
                ? "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\"}\n\nevent: message\ndata: " + reply + "\n\n" : reply) };
        }
    }
}
