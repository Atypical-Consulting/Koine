// `koine collab-relay`: the WebSocket relay a Koine Studio browser tab dials (issue #1810, ADR 0028).
//
// The broker decides what goes where (`CollabRelayBroker`); this file only moves frames. It is hosted on
// Kestrel — the same ASP.NET Core host `koine mcp --http` already ships — so it adds no package. One
// WebSocket endpoint, `/collab`; one JSON object per text message.
//
//   * Loopback-first: a loopback bind serves plain `ws://` (local use, or behind a TLS-terminating proxy
//     on the same machine). A non-loopback bind REQUIRES `--cert`, so a network-reachable relay is never
//     plaintext — the structural equivalent of ADR 0017's "no unencrypted code path".
//   * Every connection gets a bounded outbound queue (ADR 0018): a peer that cannot keep up is
//     disconnected instead of stalling the room.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Koine.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Koine.Cli.Collab;

/// <summary>Hosts <see cref="CollabRelay"/> over Kestrel.</summary>
internal static class CollabRelayHost
{
    /// <summary>The one WebSocket endpoint.</summary>
    public const string Path = "/collab";

    /// <summary>Prefix of the stderr line announcing the bound endpoint, for launchers to scrape.</summary>
    public const string EndpointLogPrefix = "[koine-collab-relay] ";

    /// <summary>
    /// Map the relay onto <paramref name="app"/>: on a loopback bind, a Host guard (DNS rebinding) and an
    /// Origin guard (a drive-by page opening sockets — CORS does not cover WebSockets), then WebSockets and
    /// the <see cref="Path"/> endpoint. <paramref name="allowedHosts"/> admits a TLS-terminating proxy's
    /// public name; <paramref name="allowedOrigins"/> admits the page Studio is served from. Shared by
    /// <see cref="RunAsync"/> and the in-process tests.
    /// </summary>
    public static void Map(
        IApplicationBuilder app,
        CollabRelay relay,
        bool loopbackOnly,
        IReadOnlyCollection<string>? allowedHosts = null,
        IReadOnlyCollection<string>? allowedOrigins = null)
    {
        if (loopbackOnly)
        {
            var hosts = new HashSet<string>(allowedHosts ?? [], StringComparer.OrdinalIgnoreCase);
            var origins = new HashSet<string>((allowedOrigins ?? []).Select(o => o.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);
            app.Use(async (ctx, next) =>
            {
                var host = ctx.Request.Host.Host;
                var origin = ctx.Request.Headers.Origin.ToString();
                var hostOk = HttpHost.IsLoopbackHost(host) || hosts.Contains(host);
                // No Origin: not a browser page. Otherwise it must be a loopback page or an allowed one.
                var originOk = origin.Length == 0
                    || origins.Contains(origin)
                    || (Uri.TryCreate(origin, UriKind.Absolute, out var o) && HttpHost.IsLoopbackHost(o.Host));
                if (!hostOk || !originOk)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                await next();
            });
        }

        app.UseWebSockets();
        app.Map(Path, branch => branch.Run(async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await relay.ServeAsync(socket, ctx.RequestAborted);
        }));
    }

    /// <summary>
    /// Bind, announce <c>ws(s)://HOST:PORT/collab</c> on stderr, and serve until Ctrl+C. Returns 1 for an
    /// out-of-range port, a non-loopback bind without a certificate, or an unreadable certificate.
    /// </summary>
    public static async Task<int> RunAsync(
        string host,
        int port,
        string? certPath,
        string? certPassword,
        IReadOnlyCollection<string>? allowedHosts = null,
        IReadOnlyCollection<string>? allowedOrigins = null)
    {
        if (!HttpHost.IsValidPort(port))
        {
            await Console.Error.WriteLineAsync($"error: port must be 0-65535 (got {port})");
            return 1;
        }

        var loopbackOnly = HttpHost.IsLoopbackHost(host);
        if (!loopbackOnly && string.IsNullOrWhiteSpace(certPath))
        {
            await Console.Error.WriteLineAsync(
                $"error: binding the collaboration relay to {host} needs --cert <pfx>: a relay reachable from the "
                + "network must serve wss:// (TLS), never plaintext. Keep it on 127.0.0.1 behind a TLS-terminating "
                + "proxy instead, or pass a certificate.");
            return 1;
        }

        X509Certificate2? certificate = null;
        if (!string.IsNullOrWhiteSpace(certPath))
        {
            try
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(certPath, certPassword);
            }
            catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
            {
                await Console.Error.WriteLineAsync($"error: could not load the certificate at {certPath}: {e.Message}");
                return 1;
            }
        }

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        if (certificate is not null)
        {
            builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = certificate));
        }

        var app = builder.Build();
        app.Urls.Clear();
        app.Urls.Add($"{(certificate is null ? "http" : "https")}://{BindHost(host)}:{port}");
        Map(app, new CollabRelay(), loopbackOnly, allowedHosts, allowedOrigins);

        try
        {
            await app.StartAsync();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            // A port in use or an unbindable address is a usage error, not a crash.
            await Console.Error.WriteLineAsync($"error: could not start the collaboration relay on {host}:{port}: {e.Message}");
            return 1;
        }

        // After Start, so a `--port 0` bind reports the real port.
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var endpoint = (address.StartsWith("https", StringComparison.Ordinal) ? "wss" : "ws") + address[address.IndexOf(':')..];
        await Console.Error.WriteLineAsync(EndpointLogPrefix + endpoint.TrimEnd('/') + Path);
        await app.WaitForShutdownAsync();
        return 0;
    }

    /// <summary>
    /// The host as Kestrel's URL wants it: <c>localhost</c> becomes <c>127.0.0.1</c> (Kestrel refuses an
    /// OS-assigned port on <c>localhost</c>) and a bare IPv6 literal is bracketed.
    /// </summary>
    internal static string BindHost(string host)
    {
        var trimmed = host.Trim();
        if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return "127.0.0.1";
        }

        return trimmed.Contains(':') && !trimmed.StartsWith('[') ? $"[{trimmed}]" : trimmed;
    }
}

/// <summary>
/// The socket half of the relay: one <see cref="CollabRelayBroker"/> behind one lock, one bounded writer
/// per connection.
/// </summary>
internal sealed class CollabRelay
{
    /// <summary>Live WebSocket connections one relay will hold (16 members × 8 sessions).</summary>
    public const int MaxConnections = 128;

    /// <summary>
    /// Outbound backlog per peer, in characters, before it is judged too slow and disconnected — the
    /// <c>MAX_OUTBOUND_BACKLOG_BYTES</c> of collab.rs (ADR 0018). A frame is always admitted to an EMPTY
    /// queue, so one legitimately large snapshot still gets through.
    /// </summary>
    public const long MaxBacklogChars = 4 * 1024 * 1024;

    /// <summary>A send that has not completed by then aborts the socket (collab.rs <c>WRITE_TIMEOUT</c>).</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly CollabRelayBroker _broker = new();
    private readonly ConcurrentDictionary<long, Connection> _connections = new();
    private readonly TimeSpan _handshakeTimeout;
    private readonly int _maxConnections;
    private int _live;

    public CollabRelay(TimeSpan? handshakeTimeout = null, int maxConnections = MaxConnections)
    {
        _handshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(10);
        _maxConnections = maxConnections;
    }

    /// <summary>Serve one accepted WebSocket until it closes.</summary>
    public async Task ServeAsync(WebSocket socket, CancellationToken aborted)
    {
        if (Interlocked.Increment(ref _live) > _maxConnections)
        {
            Interlocked.Decrement(ref _live);
            await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "relay is at capacity");
            return;
        }

        var connection = new Connection(socket);
        var writer = connection.RunWriterAsync(aborted);
        long? member = null;
        try
        {
            member = await HandshakeAsync(connection, aborted);
            if (member is null)
            {
                return;
            }

            while (await ReceiveAsync(socket, aborted) is { } message)
            {
                var frame = CollabFrames.TryParseClient(message);
                if (frame is null or ClientFrame.LeaveFrame or ClientFrame.JoinFrame or ClientFrame.CreateFrame)
                {
                    // Malformed, a second hello, or a goodbye: all end this connection.
                    break;
                }

                lock (_gate)
                {
                    Dispatch(frame switch
                    {
                        ClientFrame.UpdateFrame u => _broker.Update(member.Value, u.Update),
                        ClientFrame.RestartFrame r => _broker.Restart(member.Value, r.Frame),
                        ClientFrame.PresenceFrame p => _broker.Presence(member.Value, p.Presence),
                        _ => [],
                    });
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            // The peer vanished; the departure below is all that is left to do.
        }
        finally
        {
            if (member is { } id)
            {
                lock (_gate)
                {
                    _connections.TryRemove(id, out _);
                    var departure = _broker.Leave(id);
                    Dispatch(departure.Deliveries);
                    foreach (var remaining in departure.Remaining)
                    {
                        // The session is over: flush what they are owed, then hang up.
                        if (_connections.TryGetValue(remaining, out var other))
                        {
                            other.Complete();
                        }
                    }
                }
            }

            connection.Complete();
            await writer;
            Interlocked.Decrement(ref _live);
        }
    }

    /// <summary>The first message must be create/join within the deadline; returns the admitted member.</summary>
    private async Task<long?> HandshakeAsync(Connection connection, CancellationToken aborted)
    {
        string? hello;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted))
        {
            deadline.CancelAfter(_handshakeTimeout);
            try
            {
                hello = await ReceiveAsync(connection.Socket, deadline.Token);
            }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
            {
                return null;
            }
        }

        var frame = hello is null ? null : CollabFrames.TryParseClient(hello);
        lock (_gate)
        {
            Admission? admission;
            BrokerError? error;
            switch (frame)
            {
                case ClientFrame.CreateFrame c:
                    error = _broker.Create(c.Identity, out admission);
                    break;
                case ClientFrame.JoinFrame j:
                    error = _broker.Join(j.Secret, j.Identity, out admission);
                    break;
                default:
                    return null;
            }

            if (error is { } refused)
            {
                connection.Enqueue(new ServerFrame.RejectedFrame(CollabRelayBroker.Message(refused)));
                return null;
            }

            var admitted = admission!;
            _connections[admitted.Member] = connection;
            // The secret goes back ONLY to the creator: a joiner already holds it.
            connection.Enqueue(new ServerFrame.AdmittedFrame(
                admitted.SessionId,
                admitted.Authority,
                admitted.AdmittedAs,
                frame is ClientFrame.CreateFrame ? admitted.Secret : null));
            Dispatch(admitted.Deliveries);
            return admitted.Member;
        }
    }

    /// <summary>Enqueue each delivery on its member's writer. Called under <see cref="_gate"/>.</summary>
    private void Dispatch(IReadOnlyList<Delivery> deliveries)
    {
        foreach (var delivery in deliveries)
        {
            if (_connections.TryGetValue(delivery.Member, out var connection))
            {
                connection.Enqueue(delivery.Frame);
            }
        }
    }

    /// <summary>
    /// Read one text message, assembled across continuation frames and bounded BEFORE it grows past
    /// <see cref="CollabLimits.MaxFrameBytes"/>. <c>null</c> on close, a binary message, or an oversized one.
    /// </summary>
    internal static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType != WebSocketMessageType.Text)
            {
                return null;
            }

            if (message.Length + result.Count > CollabLimits.MaxFrameBytes)
            {
                await CloseQuietly(socket, WebSocketCloseStatus.MessageTooBig, "frame exceeds the wire limit");
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }

    private static async Task CloseQuietly(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(status, reason, CancellationToken.None);
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }
    }

    /// <summary>One peer: its socket and the single writer that owns sending on it.</summary>
    private sealed class Connection(WebSocket socket)
    {
        private readonly Channel<string> _outbound = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private long _backlogChars;

        public WebSocket Socket { get; } = socket;

        /// <summary>
        /// Queue a frame, charged by size. Past <see cref="MaxBacklogChars"/> (unless the queue is empty) the
        /// peer cannot keep up: drop it, never stall the room or let its backlog grow without bound.
        /// </summary>
        public void Enqueue(ServerFrame frame)
        {
            var message = CollabFrames.Serialize(frame);
            var pending = Interlocked.Read(ref _backlogChars);
            if (pending > 0 && pending + message.Length > MaxBacklogChars)
            {
                if (_outbound.Writer.TryComplete())
                {
                    Socket.Abort();
                }

                return;
            }

            if (_outbound.Writer.TryWrite(message))
            {
                Interlocked.Add(ref _backlogChars, message.Length);
            }
        }

        /// <summary>No more frames: the writer flushes what is queued, then closes the socket.</summary>
        public void Complete() => _outbound.Writer.TryComplete();

        public async Task RunWriterAsync(CancellationToken token)
        {
            try
            {
                await foreach (var message in _outbound.Reader.ReadAllAsync(token))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(WriteTimeout);
                    // A cancelled send aborts the socket, which is exactly what a stalled peer earns.
                    await Socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, deadline.Token);
                    Interlocked.Add(ref _backlogChars, -message.Length);
                }

                await CloseQuietly(Socket, WebSocketCloseStatus.NormalClosure, "");
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The socket is gone; the reader side records the departure.
                Socket.Abort();
            }
        }
    }
}
