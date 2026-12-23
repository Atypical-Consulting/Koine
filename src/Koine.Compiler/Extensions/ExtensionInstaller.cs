using System.Security.Cryptography;
using System.Text.Json;
using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Extensions;

/// <summary>
/// Installs, updates, enables, disables and uninstalls extensions under one root folder (issue #1941).
/// Each extension lives in <c>&lt;root&gt;/&lt;id&gt;</c>; the per-extension state (version, enabled,
/// granted capabilities, dev path) lives in <see cref="StateFileName"/> beside them.
/// <list type="bullet">
/// <item>It never runs anything: a package is copied or safely extracted, then validated by the same
/// <see cref="ExtensionLoader"/> the client and CI use. Nothing is loaded, spawned or executed.</item>
/// <item>Integrity: an archive installed with an expected SHA-256 is hashed before a single byte is
/// extracted; a mismatch is refused. Extraction goes through <see cref="SafeArchiveExtractor"/>, which
/// refuses traversal, absolute and link members (the CVE-2026-27800 sink); a folder source carrying a
/// symbolic link is refused too.</item>
/// <item>Consent: an extension declaring capabilities installs <b>disabled</b> unless the caller passes
/// the user's consent, and an update that declares a capability not yet granted never applies on its
/// own (<see cref="UpdateOutcome.NeedsApproval"/>).</item>
/// </list>
/// Every refusal throws <see cref="ExtensionInstallException"/> and leaves the root as it found it.
/// </summary>
/// <param name="root">The extensions root, created on first write.</param>
public sealed class ExtensionInstaller(string root)
{
    /// <summary>The state file's name inside the root. Dot-prefixed, so discovery never mistakes it for an extension.</summary>
    public const string StateFileName = ".koine-extensions.json";

    private static readonly ExtensionJson Json = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    });

    internal sealed record Entry(string Version, bool Enabled, string? DevPath, IReadOnlyList<ExtensionCapabilityDeclaration> Granted);

    private string StatePath => Path.Combine(root, StateFileName);

    /// <summary>Every installed extension, in ordinal id order.</summary>
    public IReadOnlyList<ExtensionState> List() =>
        [.. Read().OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => ToState(kv.Key, kv.Value))];

    /// <summary>The recorded state of <paramref name="id"/>, or <see langword="null"/> when it is not installed.</summary>
    public ExtensionState? GetState(string id) => Read().TryGetValue(id, out Entry? e) ? ToState(id, e) : null;

    /// <summary>Where <paramref name="id"/>'s files live (its dev folder for a dev install), or <see langword="null"/>.</summary>
    public string? FolderOf(string id) => Read().TryGetValue(id, out Entry? e) ? FolderOf(id, e) : null;

    /// <summary>
    /// Load every <b>enabled</b> extension, in id order: the set whose contributions a host merges. A
    /// disabled extension is simply absent, which is how disabling withdraws its contributions.
    /// </summary>
    /// A dev install whose manifest has since gained an ungranted capability is skipped too.
    public IReadOnlyList<LoadedExtension> LoadEnabled() =>
        [.. Read().Where(kv => kv.Value.Enabled).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (Loaded: ExtensionLoader.Load(FolderOf(kv.Key, kv.Value)), kv.Value.Granted))
            .Where(x => x.Loaded.Manifest is not { } m
                || CapabilityGranter.Evaluate(m, Typed(x.Granted)).State != CapabilityState.NeedsApproval)
            .Select(x => x.Loaded)];

    /// <summary>
    /// Install the package at <paramref name="source"/> — an extension folder, or a <c>.zip</c>/<c>.tar</c>
    /// archive whose root holds <c>koine-extension.json</c>.
    /// </summary>
    /// <param name="source">The package.</param>
    /// <param name="grantCapabilities">The user saw the declared capabilities and approved them all.</param>
    /// <param name="expectedSha256">The archive's expected SHA-256 (hex). Required to be correct when given.</param>
    public ExtensionState Install(string source, bool grantCapabilities = false, string? expectedSha256 = null)
    {
        Dictionary<string, Entry> state = Read();
        (string staging, string staged, ExtensionManifest manifest) = Stage(source, expectedSha256);
        try
        {
            string target = Under(root, manifest.Id);
            if (state.ContainsKey(manifest.Id) || Directory.Exists(target))
            {
                throw new ExtensionInstallException($"Extension '{manifest.Id}' is already installed; update it instead.");
            }

            Directory.Move(staged, target);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }

        try
        {
            return Record(state, manifest, grantCapabilities, devPath: null);
        }
        catch
        {
            Directory.Delete(Under(root, manifest.Id), recursive: true); // no folder without a state entry
            throw;
        }
    }

    /// <summary>
    /// Register the author's own <paramref name="folder"/> in place — nothing is copied, so edits show up
    /// on the next load (<c>koine ext install --dev</c>).
    /// </summary>
    public ExtensionState InstallDev(string folder, bool grantCapabilities = false)
    {
        Dictionary<string, Entry> state = Read();
        ExtensionManifest manifest = Validated(ExtensionLoader.Load(folder));
        if (state.ContainsKey(manifest.Id))
        {
            throw new ExtensionInstallException($"Extension '{manifest.Id}' is already installed; uninstall it first.");
        }

        return Record(state, manifest, grantCapabilities, devPath: Path.GetFullPath(folder));
    }

    /// <summary>
    /// Replace <paramref name="id"/> with the package at <paramref name="source"/>. Same-capability
    /// updates apply; one declaring a capability not yet granted returns
    /// <see cref="UpdateOutcome.NeedsApproval"/> and changes nothing unless <paramref name="grantCapabilities"/>.
    /// </summary>
    public UpdateOutcome Update(string id, string source, bool grantCapabilities = false, string? expectedSha256 = null)
    {
        Dictionary<string, Entry> state = Read();
        Entry current = Installed(state, id);
        if (current.DevPath is not null)
        {
            throw new ExtensionInstallException($"Extension '{id}' is a dev install: it already reads the author's folder in place.");
        }

        (string staging, string staged, ExtensionManifest manifest) = Stage(source, expectedSha256);
        try
        {
            if (manifest.Id != id)
            {
                throw new ExtensionInstallException($"The package is '{manifest.Id}', not '{id}'.");
            }

            if (Core(manifest.Version) == Core(current.Version))
            {
                return UpdateOutcome.UpToDate;
            }

            if (Older(manifest.Version, current.Version))
            {
                throw new ExtensionInstallException(
                    $"The package is {id} {manifest.Version}, older than the installed {current.Version}; uninstall first to downgrade.");
            }

            // Escalation = a capability the new version declares that is neither granted nor declared by the
            // installed version. An extension installed disabled (never approved) still takes a same-capability
            // update; it simply stays disabled.
            string target = Under(root, id);
            IReadOnlyList<ExtensionCapability> newDeclared = Typed(Stripped(manifest));
            IReadOnlyList<ExtensionCapability> covered = grantCapabilities
                ? newDeclared
                : [.. Typed(current.Granted), .. Typed(ExtensionLoader.Load(target).Manifest is { } old ? Stripped(old) : [])];
            if (newDeclared.Count != manifest.Capabilities.Count || newDeclared.Any(c => !covered.Contains(c)))
            {
                return UpdateOutcome.NeedsApproval;
            }

            string previous = Under(staging, ".previous");
            Directory.Move(target, previous);
            try
            {
                Directory.Move(staged, target);
            }
            catch
            {
                Directory.Move(previous, target); // a failed swap must not lose the installed version
                throw;
            }

            IReadOnlyList<ExtensionCapabilityDeclaration> granted = grantCapabilities
                ? Stripped(manifest)
                : [.. current.Granted.Where(g => ExtensionCapability.FromDeclaration(g, out _) is { } c && newDeclared.Contains(c))];
            state[id] = current with { Version = manifest.Version, Granted = granted };
            Write(state);
            return UpdateOutcome.Updated;
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>
    /// Turn <paramref name="id"/> on or off. Enabling an extension whose declared capabilities are not all
    /// granted is refused unless <paramref name="grantCapabilities"/> records the user's approval.
    /// </summary>
    public ExtensionState SetEnabled(string id, bool enabled, bool grantCapabilities = false)
    {
        Dictionary<string, Entry> state = Read();
        Entry entry = Installed(state, id);
        if (enabled)
        {
            ExtensionManifest manifest = Validated(ExtensionLoader.Load(FolderOf(id, entry)));
            IReadOnlyList<ExtensionCapabilityDeclaration> grants = grantCapabilities ? Stripped(manifest) : entry.Granted;
            CapabilityDecision decision = CapabilityGranter.Evaluate(manifest, Typed(grants));
            if (decision.State == CapabilityState.NeedsApproval)
            {
                string wanted = string.Join(", ", decision.Ungranted.Select(c => c.Kind));
                throw new ExtensionInstallException($"Extension '{id}' needs your approval before it can be enabled: {wanted}.");
            }

            entry = entry with { Granted = grants };
        }

        state[id] = entry with { Enabled = enabled };
        Write(state);
        return ToState(id, state[id]);
    }

    /// <summary>
    /// Remove <paramref name="id"/>: its folder (never a dev install's — that is the author's) and its
    /// recorded state, grants included. Returns <see langword="false"/> when it was not installed.
    /// </summary>
    public bool Uninstall(string id)
    {
        Dictionary<string, Entry> state = Read();
        if (!state.Remove(id, out Entry? entry))
        {
            return false;
        }

        if (entry.DevPath is null && Directory.Exists(Under(root, id)))
        {
            Directory.Delete(Under(root, id), recursive: true);
        }

        Write(state);
        return true;
    }

    private string FolderOf(string id, Entry e) => e.DevPath ?? Under(root, id);

    /// <summary>
    /// <paramref name="name"/> under <paramref name="parent"/>, proven contained by
    /// <see cref="ContainedPath.TryResolve(string, string, out string, out PathEscapeReason)"/>: an id read
    /// from a manifest or the state file, or an entry name, never composes a path outside the root.
    /// </summary>
    private static string Under(string parent, string name)
    {
        Directory.CreateDirectory(parent); // containment is proven against a parent that exists (the root, or a staging folder)
        return ContainedPath.TryResolve(parent, name, out string resolved, out PathEscapeReason reason)
            ? resolved
            : throw new ExtensionInstallException($"'{name}' would land outside '{parent}' ({reason}).");
    }

    private ExtensionState Record(Dictionary<string, Entry> state, ExtensionManifest manifest, bool grant, string? devPath)
    {
        IReadOnlyList<ExtensionCapabilityDeclaration> grants = grant ? Stripped(manifest) : [];
        bool enabled = CapabilityGranter.Evaluate(manifest, Typed(grants)).State != CapabilityState.NeedsApproval;
        state[manifest.Id] = new Entry(manifest.Version, enabled, devPath, grants);
        Write(state);
        return ToState(manifest.Id, state[manifest.Id]);
    }

    /// <summary>Copy or extract <paramref name="source"/> into a private staging folder and validate it there.</summary>
    private (string Staging, string Staged, ExtensionManifest Manifest) Stage(string source, string? expectedSha256)
    {
        string staging = Under(root, $".staging-{Guid.NewGuid():N}");
        string package = Under(staging, ".package"); // dot-prefixed: never a valid extension id
        try
        {
            if (Directory.Exists(source))
            {
                if (expectedSha256 is not null)
                {
                    throw new ExtensionInstallException("An expected SHA-256 verifies an archive; a folder has no single digest.");
                }

                CopyFolder(source, package);
            }
            else if (File.Exists(source))
            {
                Extract(source, package, expectedSha256);
            }
            else
            {
                throw new ExtensionInstallException($"No extension folder or archive at '{source}'.");
            }

            // The folder must be named for the id before the validator will accept it, and the id must be
            // a safe folder name before it is used as one.
            LoadedExtension first = ExtensionLoader.Load(package);
            if (first.Manifest is null || !ExtensionManifestValidator.IdPattern().IsMatch(first.Manifest.Id))
            {
                throw new ExtensionInstallException("The package's manifest is invalid.", first.Diagnostics);
            }

            string staged = Under(staging, first.Manifest.Id);
            Directory.Move(package, staged);
            return (staging, staged, Validated(ExtensionLoader.Load(staged)));
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            throw;
        }
    }

    private static void Extract(string archive, string destination, string? expectedSha256)
    {
        ArchiveKind kind = Path.GetExtension(archive).ToLowerInvariant() switch
        {
            ".zip" => ArchiveKind.Zip,
            ".tar" => ArchiveKind.Tar,
            _ => throw new ExtensionInstallException($"'{archive}' is not a .zip or .tar archive."),
        };

        using FileStream stream = File.OpenRead(archive);
        if (expectedSha256 is not null)
        {
            string actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ExtensionInstallException($"Integrity check failed: '{archive}' has SHA-256 {actual}, expected {expectedSha256}.");
            }

            stream.Position = 0;
        }

        ExtractResult result = SafeArchiveExtractor.Extract(stream, kind, destination);
        if (!result.Succeeded)
        {
            throw new ExtensionInstallException($"The archive was refused ({result.Reason}{(result.OffendingMember is null ? "" : $": {result.OffendingMember}")}).");
        }
    }

    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (FileSystemInfo item in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (item.LinkTarget is not null)
            {
                throw new ExtensionInstallException($"The extension folder contains a symbolic link ('{item.Name}'), which is never installed.");
            }

            string target = Under(destination, item.Name);
            if (item is DirectoryInfo)
            {
                CopyFolder(item.FullName, target);
            }
            else
            {
                File.Copy(item.FullName, target);
            }
        }
    }

    private static ExtensionManifest Validated(LoadedExtension loaded) =>
        loaded.Manifest is not null && !loaded.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)
            ? loaded.Manifest
            : throw new ExtensionInstallException("The package's manifest is invalid.", loaded.Diagnostics);

    private static Entry Installed(Dictionary<string, Entry> state, string id) =>
        state.TryGetValue(id, out Entry? e) ? e : throw new ExtensionInstallException($"Extension '{id}' is not installed.");

    /// <summary>What a user grants is the kind and scope, never the author's rationale.</summary>
    private static IReadOnlyList<ExtensionCapabilityDeclaration> Stripped(ExtensionManifest m) =>
        [.. m.Capabilities.Select(d => d with { Description = null })];

    private static IReadOnlyList<ExtensionCapability> Typed(IReadOnlyList<ExtensionCapabilityDeclaration> grants) =>
        [.. grants.Select(d => ExtensionCapability.FromDeclaration(d, out _)).OfType<ExtensionCapability>()];

    /// <summary>The version without its <c>+build</c> metadata, which semver precedence ignores.</summary>
    private static string Core(string version) => version.Split('+')[0];

    /// <summary>Semver precedence: lower numbers, or a pre-release of the same numbers, is older.</summary>
    private static bool Older(string a, string b)
    {
        int c = Comparer<Version?>.Default.Compare(KoineExtensionApi.ParseApiVersion(a), KoineExtensionApi.ParseApiVersion(b));
        return c < 0 || (c == 0 && Core(a).Contains('-') && !Core(b).Contains('-'));
    }

    private static ExtensionState ToState(string id, Entry e) => new(id, e.Version, e.Enabled, Typed(e.Granted)) { DevPath = e.DevPath };

    private Dictionary<string, Entry> Read()
    {
        if (!File.Exists(StatePath))
        {
            return new(StringComparer.Ordinal);
        }

        try
        {
            Dictionary<string, Entry> state = JsonSerializer.Deserialize(File.ReadAllText(StatePath), Json.DictionaryStringEntry) ?? [];
            return new(state, StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            throw new ExtensionInstallException($"The extension state file '{StatePath}' is unreadable: {ex.Message}");
        }
    }

    private void Write(Dictionary<string, Entry> state)
    {
        Directory.CreateDirectory(root);
        string temp = StatePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, Json.DictionaryStringEntry));
        File.Move(temp, StatePath, overwrite: true);
    }
}
