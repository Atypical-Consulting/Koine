using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Koine.Cli.Collab;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #1810: <c>koine collab-relay</c> end to end, through its public <c>/collab</c> WebSocket endpoint
/// on an in-process <see cref="TestServer"/>, asserting only what each participant receives.
/// </summary>
public sealed class CollabRelayHostTests : IAsyncDisposable
{
    private const string Ada = """{"id":"ada","displayName":"Ada","color":"#336699"}""";
    private const string Bob = """{"id":"bob","displayName":"Bob","color":"teal"}""";
    private const string Cy = """{"id":"cy","displayName":"Cy","color":"red"}""";

    private readonly IHost _host;
    private readonly CancellationToken _ct;

    public CollabRelayHostTests()
        : this(new CollabRelay())
    {
    }

    private CollabRelayHostTests(CollabRelay relay, string[]? allowedHosts = null, string[]? allowedOrigins = null)
    {
        _host = new HostBuilder()
            .ConfigureWebHost(w => w.UseTestServer().Configure(app =>
                CollabRelayHost.Map(app, relay, loopbackOnly: true, allowedHosts, allowedOrigins)))
            .Build();
        _host.Start();
        _ct = new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<WebSocket> ConnectAsync(string host = "localhost", string? origin = null)
    {
        var client = _host.GetTestServer().CreateWebSocketClient();
        if (origin is not null)
        {
            client.ConfigureRequest = r => r.Headers.Origin = origin;
        }

        return client.ConnectAsync(new Uri($"ws://{host}/collab"), _ct);
    }

    private Task SendAsync(WebSocket ws, string json) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, _ct);

    private async Task<JsonElement?> ReceiveAsync(WebSocket ws)
    {
        try
        {
            var text = await CollabRelay.ReceiveAsync(ws, _ct);
            return text is null ? null : JsonDocument.Parse(text).RootElement;
        }
        catch (WebSocketException)
        {
            return null; // the relay dropped the connection
        }
    }

    private async Task<JsonElement> ExpectAsync(WebSocket ws, string type)
    {
        var frame = await ReceiveAsync(ws);
        frame.ShouldNotBeNull($"expected a '{type}' frame but the socket closed");
        frame.Value.GetProperty("type").GetString().ShouldBe(type);
        return frame.Value;
    }

    /// <summary>Ada creates; Bob joins with the secret. Drains the admission + peer-join frames.</summary>
    private async Task<(WebSocket Ada, WebSocket Bob, string Secret)> SessionAsync()
    {
        var ada = await ConnectAsync();
        await SendAsync(ada, $$"""{"type":"create","identity":{{Ada}}}""");
        var secret = (await ExpectAsync(ada, "admitted")).GetProperty("secret").GetString()!;

        var bob = await ConnectAsync();
        await SendAsync(bob, $$"""{"type":"join","secret":"{{secret}}","identity":{{Bob}}}""");
        await ExpectAsync(bob, "admitted");
        await ExpectAsync(bob, "peerJoin");
        await ExpectAsync(ada, "peerJoin");
        return (ada, bob, secret);
    }

    [Fact]
    public async Task Create_is_the_authority_and_a_join_is_not_and_each_side_learns_of_the_other()
    {
        var ada = await ConnectAsync();
        await SendAsync(ada, $$"""{"type":"create","identity":{{Ada}}}""");
        var created = await ExpectAsync(ada, "admitted");
        created.GetProperty("authority").GetBoolean().ShouldBeTrue();
        var secret = created.GetProperty("secret").GetString()!;
        secret.ShouldMatch("^[0-9a-f]{32}$");

        var bob = await ConnectAsync();
        await SendAsync(bob, $$"""{"identity":{{Bob}},"secret":"{{secret}}","type":"join"}""");
        var joined = await ExpectAsync(bob, "admitted");
        joined.GetProperty("authority").GetBoolean().ShouldBeFalse();
        joined.TryGetProperty("secret", out _).ShouldBeFalse();
        joined.GetProperty("self").GetProperty("id").GetString().ShouldBe("bob");

        (await ExpectAsync(bob, "peerJoin")).GetProperty("peer").GetProperty("id").GetString().ShouldBe("ada");
        (await ExpectAsync(ada, "peerJoin")).GetProperty("peer").GetProperty("id").GetString().ShouldBe("bob");
    }

    [Fact]
    public async Task An_update_reaches_the_peer_intact_and_is_never_echoed_to_the_sender()
    {
        var (ada, bob, _) = await SessionAsync();

        await SendAsync(bob, """{"type":"update","update":"AQID"}""");
        (await ExpectAsync(ada, "update")).GetProperty("update").GetString().ShouldBe("AQID");

        // Bob's next frame is Ada's presence — not his own update bounced back.
        await SendAsync(ada, """{"type":"presence","presence":{"participantId":"bob","displayName":"Bob","color":"teal","cursor":4,"selection":[]}}""");
        var presence = (await ExpectAsync(bob, "presence")).GetProperty("presence");
        presence.GetProperty("participantId").GetString().ShouldBe("ada"); // re-stamped, not as claimed
        presence.GetProperty("cursor").GetInt32().ShouldBe(4);
    }

    [Fact]
    public async Task A_restart_from_a_joiner_reaches_nobody_and_one_from_the_authority_reaches_the_peer()
    {
        var (ada, bob, _) = await SessionAsync();

        await SendAsync(bob, """{"type":"restart","frame":"CQ=="}""");
        await SendAsync(bob, """{"type":"update","update":"AQ=="}""");
        await ExpectAsync(ada, "update"); // the joiner's restart was dropped, so the update is next

        await SendAsync(ada, """{"type":"restart","frame":"CQ=="}""");
        (await ExpectAsync(bob, "restart")).GetProperty("frame").GetString().ShouldBe("CQ==");
    }

    [Fact]
    public async Task An_unknown_secret_is_rejected_without_echoing_it()
    {
        const string guess = "0123456789abcdef0123456789abcdef";
        var bob = await ConnectAsync();

        await SendAsync(bob, $$"""{"type":"join","secret":"{{guess}}","identity":{{Bob}}}""");

        var rejected = await ExpectAsync(bob, "rejected");
        rejected.GetProperty("reason").GetString()!.ShouldNotContain(guess);
        (await ReceiveAsync(bob)).ShouldBeNull();
    }

    [Fact]
    public async Task A_first_frame_that_is_not_create_or_join_closes_the_socket()
    {
        var ws = await ConnectAsync();

        await SendAsync(ws, """{"type":"update","update":"AQID"}""");

        (await ReceiveAsync(ws)).ShouldBeNull();
    }

    [Fact]
    public async Task A_message_over_the_wire_limit_closes_the_socket()
    {
        var (ada, bob, _) = await SessionAsync();
        var chunk = new byte[1024 * 1024];
        Array.Fill(chunk, (byte)'a');

        for (var i = 0; i < 9; i++)
        {
            await bob.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: false, _ct);
        }

        // The relay hangs up on Bob, which tells Ada he left.
        (await ExpectAsync(ada, "peerLeave")).GetProperty("participantId").GetString().ShouldBe("bob");
    }

    [Fact]
    public async Task The_authority_leaving_ends_the_session_for_everyone()
    {
        var (ada, bob, secret) = await SessionAsync();

        await SendAsync(ada, """{"type":"leave"}""");

        (await ExpectAsync(bob, "peerLeave")).GetProperty("participantId").GetString().ShouldBe("ada");
        (await ReceiveAsync(bob)).ShouldBeNull();

        var late = await ConnectAsync();
        await SendAsync(late, $$"""{"type":"join","secret":"{{secret}}","identity":{{Cy}}}""");
        await ExpectAsync(late, "rejected");
    }

    [Fact]
    public async Task A_peer_that_says_nothing_is_dropped_at_the_handshake_deadline()
    {
        await using var quick = new CollabRelayHostTests(new CollabRelay(TimeSpan.FromMilliseconds(200)));

        var ws = await quick.ConnectAsync();

        (await quick.ReceiveAsync(ws)).ShouldBeNull();
    }

    [Fact]
    public async Task A_plain_http_request_to_the_endpoint_is_a_bad_request()
    {
        var response = await _host.GetTestServer().CreateClient().GetAsync("/collab", _ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_non_loopback_bind_without_a_certificate_is_refused() =>
        (await CollabRelayHost.RunAsync("0.0.0.0", 0, null, null)).ShouldBe(1);

    [Fact]
    public async Task A_forged_non_loopback_Host_is_forbidden_unless_allowed()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/collab");
        request.Headers.Host = "evil.example";
        (await _host.GetTestServer().CreateClient().SendAsync(request, _ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await using var proxied = new CollabRelayHostTests(new CollabRelay(), allowedHosts: ["relay.example"]);
        var ws = await proxied.ConnectAsync(host: "relay.example");
        await proxied.SendAsync(ws, $$"""{"type":"create","identity":{{Ada}}}""");
        await proxied.ExpectAsync(ws, "admitted");
    }

    [Fact]
    public async Task A_page_from_another_origin_cannot_open_a_socket_unless_allowed()
    {
        await Should.ThrowAsync<Exception>(() => ConnectAsync(origin: "https://evil.example"));
        (await ConnectAsync(origin: "http://127.0.0.1:5173")).State.ShouldBe(WebSocketState.Open);

        await using var hosted = new CollabRelayHostTests(new CollabRelay(), allowedOrigins: ["https://studio.example"]);
        (await hosted.ConnectAsync(origin: "https://studio.example")).State.ShouldBe(WebSocketState.Open);
    }

    [Fact]
    public async Task A_connection_past_the_cap_is_closed_with_a_policy_violation()
    {
        await using var small = new CollabRelayHostTests(new CollabRelay(handshakeTimeout: TimeSpan.FromSeconds(2), maxConnections: 2));
        // Admission, not a returned connect, proves a slot is held (the server increments after the upgrade).
        await small.SessionAsync();

        var extra = await small.ConnectAsync();

        (await small.ReceiveAsync(extra)).ShouldBeNull();
        extra.CloseStatus.ShouldBe(WebSocketCloseStatus.PolicyViolation);
    }

    [Theory]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData("::1", "[::1]")]
    [InlineData("[::1]", "[::1]")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    public void The_bind_host_is_shaped_for_Kestrel(string host, string expected) =>
        CollabRelayHost.BindHost(host).ShouldBe(expected);
}
