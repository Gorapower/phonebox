using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>The read-only sidebar stream of the local T3 Code server. The snapshot schema determines compatibility.</summary>
internal sealed class T3LiveShell(string[] folders, bool titles, Action changed)
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private readonly T3ShellProjection _projection = new(folders, titles);
    private readonly object _gate = new();
    private volatile AgentSession[]? _rows;
    private long _wakeAt = long.MaxValue;
    /// <summary>The sidebar rows, or null while the stream is down and the CLI fallback should poll.</summary>
    internal AgentSession[]? Rows => _rows;

    internal bool Shows(string folder) { lock (_gate) return _rows is not null && _projection.Shows(folder); }
    /// <summary>The server's projects, read after a failed stream when no folders are listed.</summary>
    internal T3Sessions.Project[]? FallbackProjects { get; private set; }

    internal async Task RunAsync(Uri origin, Func<string[], CancellationToken, Task<string>> cli, ILogger log, CancellationToken ct)
    {
        var delay = 5_000;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var started = Environment.TickCount64;
                try
                {
                    // Renewal keeps the last snapshot on screen while the replacement socket connects.
                    await ReadConnectionAsync(origin, cli, ct);
                    continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Any failure falls back to the CLI: a monitor must never stop the agent.
                    log.LogWarning("T3 Code live sessions unavailable ({Kind}); using the CLI", ex.GetType().Name);
                }
                Clear();
                // A server that keeps dropping the socket must not cost a new session every second.
                delay = Environment.TickCount64 - started > 60_000 ? 5_000 : Math.Min(delay * 2, T3Sessions.MaxBackoffMs);
                await Task.Delay(delay, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { Clear(); }
    }

    private void Clear()
    {
        lock (_gate)
        {
            if (_rows is null) return;
            _rows = null;
            changed();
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
            // The local control plane issues a short-lived credential that can only read. It is never stored or logged.
            var token = await IssueTokenAsync(cli, "PhoneBox live sessions", [], startup.Token);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            http.DefaultRequestHeaders.Add("x-t3-orchestration-protocol", "2");
            using var response = await http.PostAsync(new Uri(origin, "/api/auth/websocket-ticket"), null, startup.Token);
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
                // The server sends a heartbeat every 20 seconds, so a silent socket is a dead one.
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
        catch when (folders.Length == 0 && !ct.IsCancellationRequested && http.DefaultRequestHeaders.Authorization is not null)
        {
            // The CLI reads one project at a time, so the fallback needs the server's project list.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var projects = JsonDocument.Parse(await http.GetByteArrayAsync(new Uri(origin, "/api/projects"), timeout.Token));
            FallbackProjects = ParseProjects(projects.RootElement);
            throw;
        }
    }

    internal static async Task<string> IssueTokenAsync(Func<string[], CancellationToken, Task<string>> cli, string label,
        string[] extra, CancellationToken ct)
    {
        var token = (await cli(["auth", "session", "issue", "--scope", "orchestration:read", .. extra,
            "--ttl", "15m", "--label", label, "--token-only"], ct)).Trim();
        return token.Length == 0 || token.Any(char.IsWhiteSpace) ? throw new InvalidDataException() : token;
    }

    internal static T3Sessions.Project[] ParseProjects(JsonElement root) =>
        root.GetProperty("projects").EnumerateArray()
            .Where(p => T3ShellProjection.Str(p, "archivedAt") is null && T3ShellProjection.Str(p, "deletedAt") is null)
            .Select(p => new T3Sessions.Project(T3ShellProjection.Str(p, "id") ?? "", T3ShellProjection.Str(p, "title") ?? ""))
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
