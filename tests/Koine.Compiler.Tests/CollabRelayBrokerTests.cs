using Koine.Cli.Collab;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #1810: the rule set of <c>koine collab-relay</c>'s broker, named after the broker tests in
/// <c>tooling/koine-studio/src-tauri/src/collab.rs</c> so the two ports cannot drift silently.
/// </summary>
public class CollabRelayBrokerTests
{
    private static Participant P(string id, string? name = null, string color = "#336699") =>
        new(id, name ?? $"Name {id}", color);

    private static Presence PresenceOf(string id, uint cursor, int ranges = 1) =>
        new(id, $"Name {id}", "#336699", cursor, Enumerable.Range(0, ranges).Select(i => new CollabRange((uint)i, (uint)i + 1)).ToArray());

    private static (CollabRelayBroker Broker, Admission Creator) WithSession()
    {
        var broker = new CollabRelayBroker();
        broker.Create(P("ada"), out var creator).ShouldBeNull();
        return (broker, creator!);
    }

    [Fact]
    public void Create_admits_the_creator_as_the_authority_with_a_128_bit_secret()
    {
        var (_, creator) = WithSession();

        creator.Authority.ShouldBeTrue();
        creator.Secret.Length.ShouldBe(32);
        creator.Secret.ShouldMatch("^[0-9a-f]{32}$");
    }

    [Fact]
    public void A_joiner_is_never_the_authority_even_presenting_the_creators_identity()
    {
        var (broker, creator) = WithSession();

        broker.Join(creator.Secret, P("ada"), out _).ShouldBe(BrokerError.DuplicateIdentity);
        broker.Join(creator.Secret, P("bob"), out var joiner).ShouldBeNull();
        joiner!.Authority.ShouldBeFalse();
    }

    [Fact]
    public void A_joiner_reusing_an_incumbents_display_name_is_refused()
    {
        var (broker, creator) = WithSession();

        broker.Join(creator.Secret, P("mallory", "Name ada"), out _).ShouldBe(BrokerError.DuplicateIdentity);
    }

    [Fact]
    public void Join_with_an_unknown_secret_is_rejected_without_echoing_the_token()
    {
        var (broker, _) = WithSession();
        const string guess = "0123456789abcdef0123456789abcdef";

        var error = broker.Join(guess, P("bob"), out _);

        error.ShouldBe(BrokerError.UnknownSession);
        CollabRelayBroker.Message(error!.Value).ShouldNotContain(guess);
    }

    [Fact]
    public void Join_replays_existing_peers_to_the_joiner_before_announcing_it()
    {
        var (broker, creator) = WithSession();

        broker.Join(creator.Secret, P("bob"), out var joiner).ShouldBeNull();

        joiner!.Deliveries.Count.ShouldBe(2);
        joiner.Deliveries[0].ShouldBe(new Delivery(joiner.Member, new ServerFrame.PeerJoinFrame(P("ada"))));
        joiner.Deliveries[1].ShouldBe(new Delivery(creator.Member, new ServerFrame.PeerJoinFrame(P("bob"))));
    }

    [Fact]
    public void A_session_is_capped_at_its_member_limit()
    {
        var (broker, creator) = WithSession();
        for (var i = 1; i < CollabLimits.MaxMembersPerSession; i++)
        {
            broker.Join(creator.Secret, P($"p{i}"), out _).ShouldBeNull();
        }

        broker.Join(creator.Secret, P("one-too-many"), out _).ShouldBe(BrokerError.SessionFull);
    }

    [Fact]
    public void A_relay_is_capped_at_its_session_limit()
    {
        var broker = new CollabRelayBroker();
        for (var i = 0; i < CollabLimits.MaxSessions; i++)
        {
            broker.Create(P($"c{i}"), out _).ShouldBeNull();
        }

        broker.Create(P("late"), out _).ShouldBe(BrokerError.TooManySessions);
    }

    [Theory]
    [InlineData("", "Ada", "#336699")]
    [InlineData("ada", "", "#336699")]
    [InlineData("ada", "Ada\u0007", "#336699")]
    [InlineData("ada", "Ada", "red;background:url(x)")]
    [InlineData("ada", "Ada", "#12345")]
    public void An_invalid_identity_or_unsafe_colour_is_refused(string id, string name, string color)
    {
        var broker = new CollabRelayBroker();

        broker.Create(new Participant(id, name, color), out _).ShouldBe(BrokerError.InvalidIdentity);
    }

    [Fact]
    public void An_over_long_identity_field_is_refused() =>
        new CollabRelayBroker().Create(P(new string('x', CollabLimits.MaxIdentityFieldLength + 1)), out _)
            .ShouldBe(BrokerError.InvalidIdentity);

    [Fact]
    public void An_update_reaches_every_other_participant_but_not_the_sender()
    {
        var (broker, creator) = WithSession();
        broker.Join(creator.Secret, P("bob"), out var bob);
        broker.Join(creator.Secret, P("cy"), out var cy);

        var deliveries = broker.Update(bob!.Member, [1, 2, 3]);

        deliveries.Select(d => d.Member).ShouldBe([creator.Member, cy!.Member], ignoreOrder: true);
        deliveries.ShouldAllBe(d => ((ServerFrame.UpdateFrame)d.Frame).Update.SequenceEqual(new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public void A_restart_reaches_the_others_only_when_the_authority_sent_it()
    {
        var (broker, creator) = WithSession();
        broker.Join(creator.Secret, P("bob"), out var bob);

        broker.Restart(bob!.Member, [9]).ShouldBeEmpty();
        var fromAuthority = broker.Restart(creator.Member, [9]);

        fromAuthority.Count.ShouldBe(1);
        fromAuthority[0].Member.ShouldBe(bob.Member);
        fromAuthority[0].Frame.ShouldBeOfType<ServerFrame.RestartFrame>();
    }

    [Fact]
    public void Presence_is_restamped_with_the_admitted_identity_and_clamped()
    {
        var (broker, creator) = WithSession();
        broker.Join(creator.Secret, P("bob"), out var bob);

        // Bob claims to be Ada and sends too many ranges.
        var deliveries = broker.Presence(bob!.Member, PresenceOf("ada", 7, ranges: CollabLimits.MaxSelectionRanges + 5));

        var presence = ((ServerFrame.PresenceFrame)deliveries.Single().Frame).Presence;
        presence.ParticipantId.ShouldBe("bob");
        presence.DisplayName.ShouldBe("Name bob");
        presence.Cursor.ShouldBe(7u);
        presence.Selection.Count.ShouldBe(CollabLimits.MaxSelectionRanges);
    }

    [Fact]
    public void Null_and_inverted_selection_ranges_are_dropped_before_fan_out()
    {
        var (broker, creator) = WithSession();
        broker.Join(creator.Secret, P("bob"), out var bob);

        var deliveries = broker.Presence(bob!.Member, new Presence("bob", "Name bob", "teal", 0, [null!, new CollabRange(9, 1), new CollabRange(2, 3)]));

        ((ServerFrame.PresenceFrame)deliveries.Single().Frame).Presence.Selection.ShouldBe([new CollabRange(2, 3)]);
    }

    [Fact]
    public void A_joiner_leaving_notifies_the_rest_and_keeps_the_session()
    {
        var (broker, creator) = WithSession();
        broker.Join(creator.Secret, P("bob"), out var bob);

        var departure = broker.Leave(bob!.Member);

        departure.SessionClosed.ShouldBeFalse();
        departure.Deliveries.ShouldBe([new Delivery(creator.Member, new ServerFrame.PeerLeaveFrame("bob"))]);
        broker.Join(creator.Secret, P("cy"), out var cy).ShouldBeNull();
        cy!.Deliveries.Count(d => d.Member == cy.Member).ShouldBe(1); // only Ada is replayed: Bob is gone
    }

    [Fact]
    public void The_authority_leaving_closes_the_session_and_names_who_to_hang_up_on()
    {
        var (broker, creator) = WithSession();
        broker.Join(creator.Secret, P("bob"), out var bob);

        var departure = broker.Leave(creator.Member);

        departure.SessionClosed.ShouldBeTrue();
        departure.Remaining.ShouldBe([bob!.Member]);
        broker.Join(creator.Secret, P("cy"), out _).ShouldBe(BrokerError.UnknownSession);
    }

    [Fact]
    public void Frames_use_the_collab_rs_tags_and_camelCase_fields_with_base64_payloads()
    {
        CollabFrames.Serialize(new ServerFrame.PeerJoinFrame(new Participant("ada", "Ada", "#336699")))
            .ShouldBe("""{"type":"peerJoin","peer":{"id":"ada","displayName":"Ada","color":"#336699"}}""");
        CollabFrames.Serialize(new ServerFrame.AdmittedFrame("s-1", false, P("bob"), null))
            .ShouldBe("""{"type":"admitted","sessionId":"s-1","authority":false,"self":{"id":"bob","displayName":"Name bob","color":"#336699"}}""");
        CollabFrames.Serialize(new ServerFrame.UpdateFrame([1, 2, 3])).ShouldBe("""{"type":"update","update":"AQID"}""");
        CollabFrames.Serialize(new ServerFrame.PeerLeaveFrame("bob")).ShouldBe("""{"type":"peerLeave","participantId":"bob"}""");

        // A browser may write the tag anywhere in the object.
        CollabFrames.TryParseClient("""{"frame":"CQ==","type":"restart"}""")
            .ShouldBe(new ClientFrame.RestartFrame([9]), new RestartComparer());
        CollabFrames.TryParseClient("""{"type":"leave"}""").ShouldBeOfType<ClientFrame.LeaveFrame>();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"type":"teleport"}""")]
    [InlineData("""{"type":"join","secret":"x"}""")]
    [InlineData("""{"type":"join","secret":"x","identity":{"id":null,"displayName":"A","color":"red"}}""")]
    [InlineData("""{"type":"update","update":"%%%"}""")]
    public void Malformed_client_frames_parse_to_null(string json) =>
        CollabFrames.TryParseClient(json).ShouldBeNull();

    private sealed class RestartComparer : IEqualityComparer<ClientFrame?>
    {
        public bool Equals(ClientFrame? x, ClientFrame? y) =>
            x is ClientFrame.RestartFrame a && y is ClientFrame.RestartFrame b && a.Frame.SequenceEqual(b.Frame);

        public int GetHashCode(ClientFrame? obj) => 0;
    }
}
