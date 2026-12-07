namespace Koine.Compiler.Extensions;

/// <summary>One installed extension as the installer records it (issue #1941).</summary>
/// <param name="Id">The extension id.</param>
/// <param name="Version">The installed version.</param>
/// <param name="Enabled">Whether its contributions are active. Disabling keeps the folder and the grants.</param>
/// <param name="GrantedCapabilities">The capabilities the user approved for THIS extension.</param>
public sealed record ExtensionState(string Id, string Version, bool Enabled, IReadOnlyList<ExtensionCapability> GrantedCapabilities)
{
    /// <summary>The author's own folder for a dev install (registered in place, never copied); <see langword="null"/> otherwise.</summary>
    public string? DevPath { get; init; }
}

/// <summary>What <see cref="ExtensionInstaller.Update"/> did.</summary>
public enum UpdateOutcome
{
    /// <summary>The new version replaced the old one.</summary>
    Updated,

    /// <summary>The offered version is the one already installed; nothing changed.</summary>
    UpToDate,

    /// <summary>
    /// The new version declares capabilities the user has not granted. Nothing changed: an update never
    /// escalates access silently — re-run with consent.
    /// </summary>
    NeedsApproval,
}

/// <summary>An install, update or state change was refused; nothing was written.</summary>
public sealed class ExtensionInstallException(string message, IReadOnlyList<Diagnostics.Diagnostic>? diagnostics = null)
    : Exception(message)
{
    /// <summary>The validation diagnostics behind the refusal, when the package's manifest was the problem.</summary>
    public IReadOnlyList<Diagnostics.Diagnostic> Diagnostics { get; } = diagnostics ?? [];
}
