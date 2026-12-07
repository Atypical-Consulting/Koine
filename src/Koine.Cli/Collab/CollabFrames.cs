// The WebSocket dialect of Koine Studio's collaboration wire (issue #1810, ADR 0026).
//
// The vocabulary is the one `tooling/koine-studio/src-tauri/src/collab.rs` speaks over TCP — the same
// `type` tags and camelCase fields, so a frame reads the same on either transport — with ONE deliberate
// difference: opaque byte payloads (`update`, `frame`) are base64 strings here rather than JSON number
// arrays. WebSocket supplies the message framing, so there is no length prefix either.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Koine.Cli.Collab;

/// <summary>Bounds on everything an unauthenticated peer controls — the same values as <c>collab.rs</c>.</summary>
internal static class CollabLimits
{
    /// <summary>Largest accepted message. A <c>.koi</c> model is kilobytes; this stops a peer forcing a huge allocation.</summary>
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>Participants in one session.</summary>
    public const int MaxMembersPerSession = 16;

    /// <summary>Concurrent sessions one relay hosts.</summary>
    public const int MaxSessions = 8;

    /// <summary>Bound on every free-text identity field.</summary>
    public const int MaxIdentityFieldLength = 64;

    /// <summary>Bound on a presence frame's selection ranges.</summary>
    public const int MaxSelectionRanges = 64;

    /// <summary>Hex length of a session secret (32 hex chars = 128 bits).</summary>
    public const int SecretHexLength = 32;
}

/// <summary>One participant: mirrors <c>CollabParticipant</c> in <c>src/host/types.ts</c>.</summary>
internal sealed record Participant(string Id, string DisplayName, string Color);

/// <summary>A half-open document range.</summary>
internal sealed record CollabRange(uint From, uint To);

/// <summary>One participant's cursor/selection: mirrors <c>CollabPresence</c>.</summary>
internal sealed record Presence(string ParticipantId, string DisplayName, string Color, uint Cursor, IReadOnlyList<CollabRange> Selection);

/// <summary>Frames a participant sends to the relay.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(JoinFrame), "join")]
[JsonDerivedType(typeof(CreateFrame), "create")]
[JsonDerivedType(typeof(UpdateFrame), "update")]
[JsonDerivedType(typeof(RestartFrame), "restart")]
[JsonDerivedType(typeof(PresenceFrame), "presence")]
[JsonDerivedType(typeof(LeaveFrame), "leave")]
internal abstract record ClientFrame
{
    /// <summary>Attach to an existing session by its secret. The first frame on a connection.</summary>
    public sealed record JoinFrame(string Secret, Participant Identity) : ClientFrame;

    /// <summary>Open a session on the relay; the relay mints the secret.</summary>
    public sealed record CreateFrame(Participant Identity) : ClientFrame;

    /// <summary>An opaque CRDT update (base64 on the wire).</summary>
    public sealed record UpdateFrame(byte[] Update) : ClientFrame;

    /// <summary>"Replica restarted" (#1806) — fanned out only when the authority sends it.</summary>
    public sealed record RestartFrame(byte[] Frame) : ClientFrame;

    /// <summary>Cursor/selection. Re-stamped by the relay with the sender's admitted identity.</summary>
    public sealed record PresenceFrame(Presence Presence) : ClientFrame;

    /// <summary>Leave the session.</summary>
    public sealed record LeaveFrame : ClientFrame;
}

/// <summary>Frames the relay sends to a participant.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AdmittedFrame), "admitted")]
[JsonDerivedType(typeof(RejectedFrame), "rejected")]
[JsonDerivedType(typeof(UpdateFrame), "update")]
[JsonDerivedType(typeof(RestartFrame), "restart")]
[JsonDerivedType(typeof(PresenceFrame), "presence")]
[JsonDerivedType(typeof(PeerJoinFrame), "peerJoin")]
[JsonDerivedType(typeof(PeerLeaveFrame), "peerLeave")]
internal abstract record ServerFrame
{
    /// <summary>
    /// Admission. <paramref name="Secret"/> is returned ONLY to the participant that created the session —
    /// it is the credential that participant hands to the people it invites.
    /// </summary>
    public sealed record AdmittedFrame(
        string SessionId,
        bool Authority,
        [property: JsonPropertyName("self")] Participant AdmittedAs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret) : ServerFrame;

    /// <summary>Refusal, worded by the relay and never containing anything the caller supplied.</summary>
    public sealed record RejectedFrame(string Reason) : ServerFrame;

    /// <summary>An opaque CRDT update from a peer.</summary>
    public sealed record UpdateFrame(byte[] Update) : ServerFrame;

    /// <summary>A restart frame from the document authority.</summary>
    public sealed record RestartFrame(byte[] Frame) : ServerFrame;

    /// <summary>A peer's (re-stamped) presence.</summary>
    public sealed record PresenceFrame(Presence Presence) : ServerFrame;

    /// <summary>A peer joined (on join, also replays the peers already present).</summary>
    public sealed record PeerJoinFrame(Participant Peer) : ServerFrame;

    /// <summary>A peer left.</summary>
    public sealed record PeerLeaveFrame(string ParticipantId) : ServerFrame;
}

/// <summary>Codec and validation for the wire frames — the C# twin of <c>collab.rs</c>'s free functions.</summary>
internal static class CollabFrames
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // A browser's JSON.stringify writes keys in insertion order, so the `type` tag is not
        // guaranteed to come first.
        AllowOutOfOrderMetadataProperties = true,
        // A missing or null identity field is a malformed frame, not an empty string.
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    /// <summary>Serialize a relay frame to its JSON text.</summary>
    public static string Serialize(ServerFrame frame) => JsonSerializer.Serialize(frame, Options);

    /// <summary>Serialize a client frame (used by tests and any C# client).</summary>
    public static string Serialize(ClientFrame frame) => JsonSerializer.Serialize(frame, Options);

    /// <summary>Parse one client message; <c>null</c> for anything malformed or of an unknown type.</summary>
    public static ClientFrame? TryParseClient(string json) => TryParse<ClientFrame>(json);

    /// <summary>Parse one relay message; <c>null</c> for anything malformed or of an unknown type.</summary>
    public static ServerFrame? TryParseServer(string json) => TryParse<ServerFrame>(json);

    private static T? TryParse<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or FormatException)
        {
            // Hostile input is a dropped frame, never an exception that reaches the socket loop.
            return null;
        }
    }

    /// <summary>
    /// A participant colour lands inside a <c>style</c> attribute, so its SYNTAX is bounded, not just its
    /// length: hex (<c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>) or a bare alphabetic keyword.
    /// Mirrors <c>is_safe_color</c> in <c>collab.rs</c>.
    /// </summary>
    public static bool IsSafeColor(string color)
    {
        if (color.StartsWith('#'))
        {
            var hex = color.AsSpan(1);
            return hex.Length is 3 or 4 or 6 or 8 && !hex.ContainsAnyExcept("0123456789abcdefABCDEF");
        }

        return color.Length is > 0 and <= 32 && color.All(char.IsAsciiLetter);
    }

    /// <summary>Non-empty, bounded, no control characters, and a safe colour.</summary>
    public static bool IsValidIdentity(Participant identity)
    {
        static bool Ok(string? field) =>
            !string.IsNullOrEmpty(field)
            && field.Length <= CollabLimits.MaxIdentityFieldLength
            && !field.Any(char.IsControl);

        return Ok(identity.Id) && Ok(identity.DisplayName) && Ok(identity.Color) && IsSafeColor(identity.Color);
    }

    /// <summary>Clamp a presence frame and stamp it with the identity the sender was admitted under.</summary>
    public static Presence StampPresence(Participant identity, Presence presence) =>
        new(
            identity.Id,
            identity.DisplayName,
            identity.Color,
            presence.Cursor,
            (presence.Selection ?? []).Take(CollabLimits.MaxSelectionRanges).ToArray());

    /// <summary>128 bits from the OS CSPRNG, lowercase hex — the one credential guarding edit access.</summary>
    public static string NewSecret() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(CollabLimits.SecretHexLength / 2));

    /// <summary>Constant-time secret comparison — no early exit on the first differing byte.</summary>
    public static bool SecretsMatch(string a, string b) =>
        a.Length > 0
        && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(a),
            System.Text.Encoding.UTF8.GetBytes(b));
}
