using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>The read-only sidebar stream. The snapshot schema determines compatibility.</summary>
internal sealed class T3LiveShell(string[] folders, bool allProjects, bool titles, Action changed)
{
    private readonly T3ShellProjection _projection = new(folders, allProjects, titles);
    private readonly object _gate = new();
    private volatile AgentSession[]? _rows;
    private long _wakeAt = long.MaxValue;
    internal AgentSession[]? Rows => _rows;
    internal T3Sessions.Project[]? FallbackProjects { get; private set; }
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    internal async Task RunAsync(Uri origin, Func<string[], CancellationToken, Task<string>> cli,
        ILogger log, CancellationToken ct)
    {
        try
        {
            // Renew inside the same watch. The last snapshot remains visible while a replacement socket connects.
            while (!ct.IsCancellationRequested) await ReadConnectionAsync(origin, cli, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or HttpRequestException
            or JsonException or IOException or InvalidDataException or InvalidOperationException or KeyNotFoundException
            or ArgumentException or TimeoutException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("T3 Code live shell unavailable ({Kind}). Polling {Source} with the CLI.",
                ex.GetType().Name, FallbackProjects is { Length: > 0 } ? "local projects" : "configured folders");
        }
        finally
        {
            lock (_gate)
            {
                if (_rows is not null)
                {
                    _rows = null;
                    changed();
                }
            }
        }
    }

    private async Task ReadConnectionAsync(Uri origin, Func<string[], CancellationToken, Task<string>> cli, CancellationToken ct)
    {
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(ct);
        renewal.CancelAfter(TimeSpan.FromMinutes(14));
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(renewal.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(8));
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler, disposeHandler: false) { MaxResponseContentBufferSize = MaxMessageBytes };
        using var socket = new ClientWebSocket();
        try
        {
            // The local control plane issues a short-lived credential, with only the scope that reads the shell.
            // Neither credential is stored or included in logs.
            var token = (await cli(["auth", "session", "issue", "--scope", "orchestration:read",
                "--ttl", "15m", "--label", "PhoneBox live sessions", "--token-only"], startup.Token)).Trim();
            if (token.Length == 0 || token.Any(char.IsWhiteSpace)) throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/auth/websocket-ticket"));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            http.DefaultRequestHeaders.Add("x-t3-orchestration-protocol", "2");
            using var response = await http.SendAsync(request, startup.Token);
            response.EnsureSuccessStatusCode();
            using var ticket = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(startup.Token));
            var secret = ticket.RootElement.GetProperty("ticket").GetString();
            if (string.IsNullOrEmpty(secret)) throw new InvalidDataException();

            var address = new UriBuilder(origin) { Scheme = origin.Scheme == "https" ? "wss" : "ws", Path = "/ws",
                Query = "orchestrationProtocol=2&wsTicket=" + Uri.EscapeDataString(secret) };
            using var transport = new HttpMessageInvoker(handler, disposeHandler: false);
            await socket.ConnectAsync(address.Uri, transport, startup.Token);
            await socket.SendAsync("""{"_tag":"Request","id":"1","tag":"orchestration.subscribeShell","payload":{"omitIdleSubagents":true,"omitOlderSettled":true},"headers":[]}"""u8.ToArray(),
                WebSocketMessageType.Text, true, startup.Token);

            var buffer = new byte[16 * 1024];
            var synchronized = false;
            while (!renewal.IsCancellationRequested)
            {
                // The server sends an application heartbeat every 20 seconds. A stale connection cannot mask the fallback.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(synchronized ? renewal.Token : startup.Token);
                idle.CancelAfter(TimeSpan.FromSeconds(45));
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), idle.Token);
                    if (part.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
                    if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > MaxMessageBytes)
                        throw new InvalidDataException();
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);

                using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                var frame = document.RootElement;
                switch (frame.GetProperty("_tag").GetString())
                {
                    case "Pong":
                        continue;
                    case "Chunk" when frame.GetProperty("requestId").GetString() == "1":
                        lock (_gate)
                        {
                            foreach (var item in frame.GetProperty("values").EnumerateArray())
                            {
                                if (!synchronized && (item.GetProperty("kind").GetString() != "snapshot"
                                    || item.TryGetProperty("resolvedRepositoryIdentityRoots", out _)))
                                    throw new InvalidDataException();
                                _projection.Apply(item);
                                synchronized = true;
                            }
                            if (synchronized) Publish(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        }
                        await socket.SendAsync("""{"_tag":"Ack","requestId":"1"}"""u8.ToArray(),
                            WebSocketMessageType.Text, true, idle.Token);
                        break;
                    default:
                        throw new InvalidDataException();
                }
            }
        }
        catch (OperationCanceledException) when (renewal.IsCancellationRequested && !ct.IsCancellationRequested) { }
        catch when (allProjects && !ct.IsCancellationRequested && http.DefaultRequestHeaders.Authorization is not null)
        {
            // The CLI takes one project at a time. The saved folders can omit new projects and "No project".
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var projects = JsonDocument.Parse(await http.GetByteArrayAsync(new Uri(origin, "/api/projects"), timeout.Token));
            FallbackProjects = ParseProjects(projects.RootElement);
            throw;
        }
    }

    internal static T3Sessions.Project[] ParseProjects(JsonElement root) =>
        root.GetProperty("projects").EnumerateArray()
            .Where(p => (!p.TryGetProperty("archivedAt", out var archived) || archived.ValueKind == JsonValueKind.Null)
                && (!p.TryGetProperty("deletedAt", out var deleted) || deleted.ValueKind == JsonValueKind.Null))
            .Select(p => new T3Sessions.Project(p.GetProperty("id").GetString() ?? "", p.GetProperty("title").GetString() ?? ""))
            .Where(p => p.Selector.Length > 0 && !p.Selector.StartsWith('-') && !p.Selector.Any(char.IsControl))
            .DistinctBy(p => p.Selector).ToArray();

    internal void WakeSnoozed(long now)
    {
        lock (_gate)
            if (_rows is not null && now >= _wakeAt) Publish(now);
    }

    private void Publish(long now)
    {
        var (rows, wakeAt) = _projection.Rows(now);
        _wakeAt = wakeAt;
        if (_rows is { } previous && previous.SequenceEqual(rows)) return;
        _rows = rows;
        changed();
    }
}
