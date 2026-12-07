using System.Text.RegularExpressions;

namespace Koine.Compiler.Extensions;

/// <summary>
/// A typed, scoped capability an extension may be granted (issue #1939, Stage 1 of the extension
/// epic #1936, ADR 0020). Every kind is <b>deny by default</b> and carries an explicit scope; there
/// is deliberately no "all capabilities" value and no wildcard scope (the validator refuses <c>*</c>
/// and <c>**</c>, KOI5012), so "grant everything" cannot be expressed. Capabilities compare by
/// value, scope lists included, so a grant covers a declaration only when it names the same scope.
/// </summary>
public abstract partial record ExtensionCapability
{
    private ExtensionCapability()
    {
    }

    /// <summary>The manifest <c>kind</c> string (<c>fs:read</c>, <c>net:fetch</c>, …).</summary>
    public abstract string Kind { get; }

    /// <summary>The scope values, in declaration order, that make up this capability's identity.</summary>
    private protected abstract IEnumerable<string?> Scope { get; }

    /// <inheritdoc/>
    public virtual bool Equals(ExtensionCapability? other) =>
        other is not null && Kind == other.Kind && Scope.SequenceEqual(other.Scope, StringComparer.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind, StringComparer.Ordinal);
        foreach (string? part in Scope)
        {
            hash.Add(part, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    /// <summary>Read files matching <paramref name="Paths"/> (globs relative to the workspace).</summary>
    public sealed record FsRead(IReadOnlyList<string> Paths) : ExtensionCapability
    {
        /// <inheritdoc/>
        public override string Kind => "fs:read";

        /// <inheritdoc/>
        private protected override IEnumerable<string?> Scope => Paths;

        /// <inheritdoc/>
        public bool Equals(FsRead? other) => base.Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => base.GetHashCode();
    }

    /// <summary>Write files matching <paramref name="Paths"/> (globs relative to the workspace).</summary>
    public sealed record FsWrite(IReadOnlyList<string> Paths) : ExtensionCapability
    {
        /// <inheritdoc/>
        public override string Kind => "fs:write";

        /// <inheritdoc/>
        private protected override IEnumerable<string?> Scope => Paths;

        /// <inheritdoc/>
        public bool Equals(FsWrite? other) => base.Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => base.GetHashCode();
    }

    /// <summary>Fetch from the listed <paramref name="Hosts"/> only.</summary>
    public sealed record NetFetch(IReadOnlyList<string> Hosts) : ExtensionCapability
    {
        /// <inheritdoc/>
        public override string Kind => "net:fetch";

        /// <inheritdoc/>
        private protected override IEnumerable<string?> Scope => Hosts;

        /// <inheritdoc/>
        public bool Equals(NetFetch? other) => base.Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => base.GetHashCode();
    }

    /// <summary>Launch exactly <paramref name="Command"/> with exactly <paramref name="Args"/>.</summary>
    public sealed record ProcessExec(string Command, IReadOnlyList<string> Args) : ExtensionCapability
    {
        /// <inheritdoc/>
        public override string Kind => "process:exec";

        /// <inheritdoc/>
        private protected override IEnumerable<string?> Scope => Args.Prepend(Command);

        /// <inheritdoc/>
        public bool Equals(ProcessExec? other) => base.Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => base.GetHashCode();
    }

    /// <summary>Write settings whose keys start with one of <paramref name="KeyPrefixes"/>.</summary>
    public sealed record SettingsWrite(IReadOnlyList<string> KeyPrefixes) : ExtensionCapability
    {
        /// <inheritdoc/>
        public override string Kind => "settings:write";

        /// <inheritdoc/>
        private protected override IEnumerable<string?> Scope => KeyPrefixes;

        /// <inheritdoc/>
        public bool Equals(SettingsWrite? other) => base.Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => base.GetHashCode();
    }

    /// <summary>
    /// Type a raw manifest declaration. Returns <see langword="null"/> — with the reason in
    /// <paramref name="problem"/> — for an unknown kind, a missing scope, a field that does not apply
    /// to the kind, or a wildcard scope; such a declaration can never be granted.
    /// </summary>
    public static ExtensionCapability? FromDeclaration(ExtensionCapabilityDeclaration declaration, out string? problem)
    {
        problem = null;
        string kind = declaration.Kind;
        (string Field, bool Present)[] fields =
        [
            ("paths", declaration.Paths is not null),
            ("hosts", declaration.Hosts is not null),
            ("command", declaration.Command is not null),
            ("args", declaration.Args is not null),
            ("keyPrefixes", declaration.KeyPrefixes is not null),
        ];
        string[] allowed = kind switch
        {
            "fs:read" or "fs:write" => ["paths"],
            "net:fetch" => ["hosts"],
            "process:exec" => ["command", "args"],
            "settings:write" => ["keyPrefixes"],
            _ => [],
        };
        if (allowed.Length == 0)
        {
            problem = $"Capability kind '{kind}' is unknown.";
            return null;
        }

        if (fields.FirstOrDefault(f => f.Present && !allowed.Contains(f.Field)) is { Field: { } stray })
        {
            problem = $"Capability '{kind}': '{stray}' does not apply to this kind (it takes {string.Join(" and ", allowed.Select(a => $"'{a}'"))}).";
            return null;
        }

        // The required scope: process:exec needs its command (args may be empty); every other kind
        // needs a non-empty list, because an empty scope would read as "nothing" to one host and
        // "everything" to another.
        IReadOnlyList<string>? list = kind switch
        {
            "fs:read" or "fs:write" => declaration.Paths,
            "net:fetch" => declaration.Hosts,
            "settings:write" => declaration.KeyPrefixes,
            _ => declaration.Args ?? [],
        };
        string required = kind == "process:exec" ? "command" : allowed[0];
        if ((kind == "process:exec" ? string.IsNullOrWhiteSpace(declaration.Command) : list is null or { Count: 0 }))
        {
            problem = $"Capability '{kind}' requires '{required}' to name what it reaches.";
            return null;
        }

        if (kind != "process:exec" && list!.FirstOrDefault(IsWildcard) is { } wildcard)
        {
            problem = $"Capability '{kind}' scope '{wildcard}' is a wildcard; a capability must name what it reaches, so a grant can never mean 'everything'.";
            return null;
        }

        if (kind is "fs:read" or "fs:write" && list!.FirstOrDefault(EscapesWorkspace) is { } escaping)
        {
            problem = $"Capability '{kind}' path '{escaping}' is not relative to the workspace: no absolute paths, '~' or '..' segments.";
            return null;
        }

        if (kind == "net:fetch" && list!.FirstOrDefault(IsBroadHost) is { } broad)
        {
            problem = $"Capability '{kind}' host '{broad}' is a wildcard; only a leading '*.' over a registrable domain (e.g. '*.acme.dev') is allowed.";
            return null;
        }

        return kind switch
        {
            "fs:read" => new FsRead(list!),
            "fs:write" => new FsWrite(list!),
            "net:fetch" => new NetFetch(list!),
            "settings:write" => new SettingsWrite(list!),
            _ => new ProcessExec(declaration.Command!, list!),
        };
    }

    // A scope made only of glob/wildcard characters, separators and whitespace (`*`, `**`, `/**`,
    // `*.*`, `* *`, …) names nothing in particular and so would grant everything. The same pattern
    // the published schema's `capScope` refuses, so the two validators agree.
    private static bool IsWildcard(string scope) => WildcardOnly().IsMatch(scope);

    [GeneratedRegex(@"^[*/\\.?\s]*$")]
    private static partial Regex WildcardOnly();

    // fs scopes are globs relative to the workspace: refuse anything rooted or climbing out of it.
    private static bool EscapesWorkspace(string glob) =>
        glob.StartsWith('/') || glob.StartsWith('\\') || glob.StartsWith('~')
        || (glob.Length >= 2 && glob[1] == ':')
        || glob.Split('/', '\\').Contains("..");

    // A host allowlist entry may be exact, or `*.` followed by a name holding at least one dot
    // (`*.acme.dev`); `*.com`, `a*b.dev` or a bare `*` would reach far more than the author can name.
    private static bool IsBroadHost(string host) =>
        host.StartsWith("*.", StringComparison.Ordinal)
            ? host[2..].Contains('*') || !host[2..].Contains('.')
            : host.Contains('*');
}
