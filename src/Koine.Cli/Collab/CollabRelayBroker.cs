// The pure session broker behind `koine collab-relay` (issue #1810, ADR 0026).
//
// A line-for-line port of the `Broker` in `tooling/koine-studio/src-tauri/src/collab.rs`, whose
// behaviour is in turn pinned by the TypeScript reference broker (`src/host/collabTransport.ts`). It
// decides WHAT GOES WHERE and performs no I/O, which is what keeps every rule unit-testable; the socket
// layer (`CollabRelayHost`) carries the deliveries.
//
// TRUST MODEL — carried over verbatim from collab.rs, because this is network-facing code:
//
//   1. **Authority is a property of the CONNECTION, never of a claimed identity.** A session's authority
//      is the member id the relay minted for the creating connection. `Join` can never be the authority,
//      whatever identity it presents.
//   2. **A participant can only ever speak AS the identity it was admitted under.** Presence is re-stamped
//      from the admitted identity, and a join reusing an incumbent's participant id OR display name is
//      refused, which keeps that stamping unambiguous.
//   3. **The session secret is a bearer credential**: 128 CSPRNG bits, compared in constant time, never
//      echoed into an error message.
//   4. **Everything off the wire is hostile until validated** — identities, presence extents and member
//      counts are bounded before anything is stored.
namespace Koine.Cli.Collab;

/// <summary>Why a create/join was refused. <see cref="CollabRelayBroker.Message"/> words it.</summary>
internal enum BrokerError
{
    UnknownSession,
    SessionFull,
    TooManySessions,
    DuplicateIdentity,
    InvalidIdentity,
}

/// <summary>One frame addressed to one member.</summary>
internal readonly record struct Delivery(long Member, ServerFrame Frame);

/// <summary>The outcome of a successful create/join.</summary>
/// <param name="Secret">The session secret — the caller returns it to a CREATOR only.</param>
/// <param name="Deliveries">Peer replay for a joiner, then its announcement to the incumbents — in that order.</param>
internal sealed record Admission(long Member, string SessionId, bool Authority, Participant AdmittedAs, string Secret, IReadOnlyList<Delivery> Deliveries);

/// <summary>The outcome of a member leaving (or its connection dropping).</summary>
/// <param name="SessionClosed">The session is gone — the authority left, or that was the last member.</param>
/// <param name="Remaining">Members still connected to the closed session, so the caller can hang up on them.</param>
internal sealed record Departure(IReadOnlyList<Delivery> Deliveries, bool SessionClosed, IReadOnlyList<long> Remaining)
{
    public static readonly Departure None = new([], false, []);
}

/// <summary>The relay's session registry. Not thread-safe — the host serializes calls under one lock.</summary>
internal sealed class CollabRelayBroker
{
    private sealed record Member(long Id, Participant Identity);

    private sealed class Session(string id, string secret, long authority)
    {
        public string Id { get; } = id;

        public string Secret { get; } = secret;

        /// <summary>The creating connection's member id — never its (forgeable) participant id.</summary>
        public long Authority { get; } = authority;

        public List<Member> Members { get; } = [];
    }

    private readonly List<Session> _sessions = [];
    private long _nextMember;
    private long _nextSession;

    /// <summary>Human-readable, and deliberately free of anything a caller supplied.</summary>
    public static string Message(BrokerError error) => error switch
    {
        BrokerError.UnknownSession => "unknown or expired collaboration session token",
        BrokerError.SessionFull => "this collaboration session is full",
        BrokerError.TooManySessions => "too many collaboration sessions on this relay",
        BrokerError.DuplicateIdentity => "a participant with that identity is already in the session",
        _ => "invalid participant identity",
    };

    /// <summary>Open a session; the creating member is its document authority.</summary>
    public BrokerError? Create(Participant identity, out Admission? admission)
    {
        admission = null;
        if (!CollabFrames.IsValidIdentity(identity))
        {
            return BrokerError.InvalidIdentity;
        }

        if (_sessions.Count >= CollabLimits.MaxSessions)
        {
            return BrokerError.TooManySessions;
        }

        var member = new Member(++_nextMember, identity);
        var session = new Session($"session-{++_nextSession}", CollabFrames.NewSecret(), member.Id);
        session.Members.Add(member);
        _sessions.Add(session);
        admission = new Admission(member.Id, session.Id, true, identity, session.Secret, []);
        return null;
    }

    /// <summary>Attach to the session <paramref name="secret"/> names. Never the authority.</summary>
    public BrokerError? Join(string secret, Participant identity, out Admission? admission)
    {
        admission = null;
        if (!CollabFrames.IsValidIdentity(identity))
        {
            return BrokerError.InvalidIdentity;
        }

        var session = _sessions.FirstOrDefault(s => CollabFrames.SecretsMatch(secret ?? "", s.Secret));
        if (session is null)
        {
            return BrokerError.UnknownSession;
        }

        if (session.Members.Count >= CollabLimits.MaxMembersPerSession)
        {
            return BrokerError.SessionFull;
        }

        // Refusing a reused id makes presence stamping unambiguous; refusing a reused display name stops a
        // token-holder authoring edits everyone would attribute to the incumbent.
        if (session.Members.Any(m => m.Identity.Id == identity.Id || m.Identity.DisplayName == identity.DisplayName))
        {
            return BrokerError.DuplicateIdentity;
        }

        var member = new Member(++_nextMember, identity);
        var deliveries = new List<Delivery>();
        // Replay the room to the joiner BEFORE announcing it, so it never sees itself listed.
        deliveries.AddRange(session.Members.Select(m => new Delivery(member.Id, new ServerFrame.PeerJoinFrame(m.Identity))));
        deliveries.AddRange(session.Members.Select(m => new Delivery(m.Id, new ServerFrame.PeerJoinFrame(identity))));
        session.Members.Add(member);
        admission = new Admission(member.Id, session.Id, false, identity, session.Secret, deliveries);
        return null;
    }

    /// <summary>Fan an opaque update out to every other member — never back to the sender.</summary>
    public IReadOnlyList<Delivery> Update(long member, byte[] update) =>
        FanOut(member, _ => new ServerFrame.UpdateFrame(update));

    /// <summary>Fan a restart frame out — but ONLY when the authority sent it.</summary>
    public IReadOnlyList<Delivery> Restart(long member, byte[] frame)
    {
        var session = FindMemberSession(member);
        return session is null || session.Authority != member
            ? []
            : FanOut(member, _ => new ServerFrame.RestartFrame(frame));
    }

    /// <summary>Fan presence out, clamped and re-stamped with the sender's admitted identity.</summary>
    public IReadOnlyList<Delivery> Presence(long member, Presence presence)
    {
        var sender = FindMemberSession(member)?.Members.First(m => m.Id == member);
        if (sender is null)
        {
            return [];
        }

        var stamped = CollabFrames.StampPresence(sender.Identity, presence);
        return FanOut(member, _ => new ServerFrame.PresenceFrame(stamped));
    }

    /// <summary>Drop a member. The session ends when its authority leaves or it empties.</summary>
    public Departure Leave(long member)
    {
        var session = FindMemberSession(member);
        if (session is null)
        {
            return Departure.None;
        }

        var leaving = session.Members.First(m => m.Id == member);
        session.Members.Remove(leaving);
        var deliveries = session.Members
            .Select(m => new Delivery(m.Id, new ServerFrame.PeerLeaveFrame(leaving.Identity.Id)))
            .ToList();

        // ADR 0016: handing authority to a survivor means electing a winner across a possibly partitioned
        // network, so the session ends instead. An empty one is reclaimed so a stale token cannot reopen it.
        var closed = member == session.Authority || session.Members.Count == 0;
        if (!closed)
        {
            return new Departure(deliveries, false, []);
        }

        _sessions.Remove(session);
        return new Departure(deliveries, true, session.Members.Select(m => m.Id).ToList());
    }

    /// <summary>Members currently in the session <paramref name="secret"/> names (0 when there is none).</summary>
    public int MemberCount(string secret) =>
        _sessions.FirstOrDefault(s => CollabFrames.SecretsMatch(secret, s.Secret))?.Members.Count ?? 0;

    private Session? FindMemberSession(long member) =>
        _sessions.FirstOrDefault(s => s.Members.Any(m => m.Id == member));

    private IReadOnlyList<Delivery> FanOut(long member, Func<Member, ServerFrame> frame)
    {
        var session = FindMemberSession(member);
        return session is null
            ? []
            : session.Members.Where(m => m.Id != member).Select(m => new Delivery(m.Id, frame(m))).ToList();
    }
}
