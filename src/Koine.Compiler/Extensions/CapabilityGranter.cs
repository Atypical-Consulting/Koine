namespace Koine.Compiler.Extensions;

/// <summary>
/// The three presentation states of an extension's capabilities (issue #1939), mirroring VS Code's
/// <c>capabilities.untrustedWorkspaces</c> mapping: each maps 1:1 to one UI state.
/// </summary>
public enum CapabilityState
{
    /// <summary>The manifest declares no capabilities: runs with no special access, no prompt.</summary>
    NoSpecialAccess,

    /// <summary>Every declared capability is granted to this extension.</summary>
    Granted,

    /// <summary>At least one declared capability is not granted: disabled until the user approves.</summary>
    NeedsApproval,
}

/// <summary>The outcome of <see cref="CapabilityGranter.Evaluate(ExtensionManifest, IReadOnlyList{ExtensionCapability})"/>.</summary>
/// <param name="State">The presentation state.</param>
/// <param name="Ungranted">
/// The declared capabilities not covered by a grant, in declaration order. A declaration that cannot be
/// typed (KOI5008/KOI5012) is never listed here, because it can never be granted; it still forces
/// <see cref="CapabilityState.NeedsApproval"/>, and the validator's diagnostic is the stated reason
/// (the extension is not loadable until the manifest is fixed).
/// </param>
public sealed record CapabilityDecision(CapabilityState State, IReadOnlyList<ExtensionCapability> Ungranted);

/// <summary>
/// Decides whether an extension's declared capabilities are granted (issue #1939). Default-deny: a
/// declared capability is granted only by an equal grant (same kind, same scope); a declaration that
/// cannot be typed (KOI5008/KOI5012) can never be granted. Grants are per extension — the host keeps
/// one grant list per extension id, never a global one.
/// </summary>
public static class CapabilityGranter
{
    /// <summary>Evaluate <paramref name="manifest"/> against the grants recorded for <b>this</b> extension.</summary>
    public static CapabilityDecision Evaluate(ExtensionManifest manifest, IReadOnlyList<ExtensionCapability> granted)
    {
        if (manifest.Capabilities.Count == 0)
        {
            return new CapabilityDecision(CapabilityState.NoSpecialAccess, []);
        }

        var typed = manifest.Capabilities.Select(d => ExtensionCapability.FromDeclaration(d, out _)).ToList();
        List<ExtensionCapability> ungranted = [.. typed.OfType<ExtensionCapability>().Where(c => !granted.Contains(c))];
        bool untypeable = typed.Contains(null);
        return new CapabilityDecision(
            ungranted.Count == 0 && !untypeable ? CapabilityState.Granted : CapabilityState.NeedsApproval,
            ungranted);
    }

    /// <summary>
    /// Evaluate <paramref name="manifest"/> against a host's per-extension grant store, keyed by
    /// extension id: only the grants recorded under <see cref="ExtensionManifest.Id"/> count.
    /// </summary>
    public static CapabilityDecision Evaluate(
        ExtensionManifest manifest, IReadOnlyDictionary<string, IReadOnlyList<ExtensionCapability>> grantsByExtension) =>
        Evaluate(manifest, grantsByExtension.TryGetValue(manifest.Id, out IReadOnlyList<ExtensionCapability>? granted) ? granted : []);
}
