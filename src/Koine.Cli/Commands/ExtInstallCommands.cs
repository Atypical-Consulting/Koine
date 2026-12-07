using System.ComponentModel;
using Koine.Cli.Infrastructure;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Spectre.Console.Cli;

namespace Koine.Cli.Commands;

// `koine ext search|install|uninstall|enable|disable|update|list` (issues #1941, #2237): a thin shell over
// ExtensionInstaller and the catalogues (LocalExtensionCatalogue, RemoteExtensionCatalogue). Nothing here runs an extension — install copies and
// validates, and an extension that declares capabilities stays disabled until `--yes` records consent.

/// <summary>Flags every installed-extension command shares.</summary>
internal class ExtRootSettings : CommandSettings
{
    [CommandOption("--root <dir>")]
    [Description("The extensions folder. Defaults to $KOINE_EXTENSIONS_DIR, else ~/.koine/extensions.")]
    public string? Root { get; init; }

    internal ExtensionInstaller Installer() => new(ResolveRoot());

    /// <summary><c>--root</c>, else <c>$KOINE_EXTENSIONS_DIR</c>, else <c>~/.koine/extensions</c>.</summary>
    internal string ResolveRoot() =>
        Root
        ?? Environment.GetEnvironmentVariable("KOINE_EXTENSIONS_DIR")
        ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".koine", "extensions");
}

/// <summary>Flags for commands that take an extension id.</summary>
internal class ExtIdSettings : ExtRootSettings
{
    [CommandArgument(0, "<id>")]
    [Description("The extension id.")]
    public string Id { get; init; } = "";
}

/// <summary>Flags for <c>ext enable</c>.</summary>
internal sealed class ExtEnableSettings : ExtIdSettings
{
    [CommandOption("--yes")]
    [Description("Approve every capability the extension declares.")]
    public bool Yes { get; init; }
}

/// <summary>Flags for <c>ext install</c>.</summary>
internal sealed class ExtInstallSettings : ExtRegistrySettings
{
    [CommandArgument(0, "<path>")]
    [Description("An extension folder, a .zip/.tar archive whose root holds koine-extension.json, or a registry extension id.")]
    public string Path { get; init; } = "";

    [CommandOption("--dev")]
    [Description("Register the folder in place instead of copying it, so edits show up on the next load.")]
    public bool Dev { get; init; }

    [CommandOption("--sha256 <hex>")]
    [Description("Refuse the archive unless its SHA-256 matches.")]
    public string? Sha256 { get; init; }

    [CommandOption("--yes")]
    [Description("Approve every capability the extension declares, so it installs enabled.")]
    public bool Yes { get; init; }
}

/// <summary>Flags for <c>ext update</c>.</summary>
internal sealed class ExtUpdateSettings : ExtIdSettings
{
    [CommandArgument(1, "<path>")]
    [Description("The new version's folder or archive.")]
    public string Path { get; init; } = "";

    [CommandOption("--sha256 <hex>")]
    [Description("Refuse the archive unless its SHA-256 matches.")]
    public string? Sha256 { get; init; }

    [CommandOption("--yes")]
    [Description("Approve capabilities the new version adds.")]
    public bool Yes { get; init; }
}

/// <summary>Flags for commands that read the published registry index (issue #2237).</summary>
internal class ExtRegistrySettings : ExtRootSettings
{
    [CommandOption("--index <url>")]
    [Description("The registry index. Defaults to $KOINE_EXTENSION_INDEX, else Koine's published registry.")]
    public string? Index { get; init; }

    /// <summary>Tests swap in a stub handler; the CLI uses the platform's.</summary>
    internal static HttpMessageHandler? Handler { get; set; }

    internal RemoteExtensionCatalogue Registry()
    {
        string? configured = Index ?? Environment.GetEnvironmentVariable("KOINE_EXTENSION_INDEX");
        Uri index = configured is null
            ? RemoteExtensionCatalogue.DefaultIndex
            : Uri.TryCreate(configured, UriKind.Absolute, out Uri? u) ? u : throw new ExtensionInstallException($"'{configured}' is not an absolute index URL.");
        HttpClient http = Handler is null ? new HttpClient() : new HttpClient(Handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(60);
        return new RemoteExtensionCatalogue(http, index);
    }
}

/// <summary>Flags for <c>ext search</c>.</summary>
internal sealed class ExtSearchSettings : ExtRegistrySettings
{
    [CommandArgument(0, "[query]")]
    [Description("Matched against id, name and description. Empty lists everything.")]
    public string Query { get; init; } = "";

    [CommandOption("--from <dir>")]
    [Description("A folder of extension folders to search (the local catalogue) instead of the registry.")]
    public string From { get; init; } = "";
}

/// <summary>Shared output and error handling.</summary>
internal static class ExtOutput
{
    public static string Describe(ExtensionCapability c) => c switch
    {
        ExtensionCapability.FsRead r => $"read files: {string.Join(", ", r.Paths)}",
        ExtensionCapability.FsWrite w => $"write files: {string.Join(", ", w.Paths)}",
        ExtensionCapability.NetFetch n => $"fetch from: {string.Join(", ", n.Hosts)}",
        ExtensionCapability.ProcessExec p => $"run: {string.Join(' ', [p.Command, .. p.Args])}",
        ExtensionCapability.SettingsWrite s => $"change settings: {string.Join(", ", s.KeyPrefixes)}",
        _ => c.Kind,
    };

    public static void PrintCapabilities(IReadOnlyList<ExtensionCapability> capabilities)
    {
        if (capabilities.Count == 0)
        {
            Console.WriteLine("  capabilities: none (runs with no special access)");
            return;
        }

        Console.WriteLine("  capabilities:");
        foreach (ExtensionCapability c in capabilities)
        {
            Console.WriteLine($"    - {Describe(c)}");
        }
    }

    public static void PrintState(ExtensionState s) =>
        Console.WriteLine($"{s.Id} {s.Version} {(s.Enabled ? "enabled" : "disabled")}{(s.DevPath is null ? "" : $" (dev: {s.DevPath})")}");

    /// <summary>Why this Koine cannot load <paramref name="e"/>'s extension API, or <see langword="null"/> when it can.</summary>
    public static string? Unsupported(CatalogueEntry e) =>
        KoineExtensionApi.ParseApiVersion(e.ApiVersion) is { } api && KoineExtensionApi.IsSupported(api)
            ? null
            : $"targets extension API {e.ApiVersion}, and this Koine supports {KoineExtensionApi.MinVersion.ToString(3)} to {KoineExtensionApi.MaxVersion.ToString(3)}";

    /// <summary>Run <paramref name="action"/>, turning an installer refusal into a message and exit 1.</summary>
    public static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is ExtensionInstallException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            if (ex is ExtensionInstallException { Diagnostics.Count: > 0 } refusal)
            {
                DiagnosticPrinter.Print(refusal.Diagnostics, [], ExtensionManifest.FileName);
            }

            return 1;
        }
    }

    /// <summary>The state line, plus the declared capabilities and how to approve them when it is still disabled for want of consent.</summary>
    public static void Report(ExtensionInstaller installer, ExtensionState s)
    {
        PrintState(s);
        ExtensionManifest? manifest = ExtensionLoader.Load(installer.FolderOf(s.Id)!).Manifest;
        if (manifest is null)
        {
            return;
        }

        CatalogueEntry entry = CatalogueEntry.From(manifest, null);
        PrintCapabilities(entry.Capabilities);
        if (!s.Enabled && entry.Capabilities.Count > 0 && s.GrantedCapabilities.Count == 0)
        {
            Console.WriteLine($"  disabled until you approve this access: koine ext enable {s.Id} --yes");
        }
    }
}

/// <summary><c>ext list</c>: installed extensions with their enabled state.</summary>
internal sealed class ExtListCommand : Command<ExtRootSettings>
{
    public override int Execute(CommandContext context, ExtRootSettings settings, CancellationToken cancellationToken) => ExtOutput.Guard(() =>
    {
        IReadOnlyList<ExtensionState> all = settings.Installer().List();
        if (all.Count == 0)
        {
            Console.WriteLine("no extensions installed.");
        }

        foreach (ExtensionState s in all)
        {
            ExtOutput.PrintState(s);
        }

        return 0;
    });
}

/// <summary><c>ext search</c>: the catalogue's entries with the capabilities they declare, before anything is installed.</summary>
internal sealed class ExtSearchCommand : AsyncCommand<ExtSearchSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ExtSearchSettings settings, CancellationToken cancellationToken)
    {
        if (settings.From.Length > 0 && !Directory.Exists(settings.From))
        {
            Console.Error.WriteLine($"error: no catalogue folder at '{settings.From}'.");
            return 1;
        }

        IExtensionCatalogue catalogue = null!;
        IReadOnlyList<ExtensionState> installedStates = [];
        if (ExtOutput.Guard(() =>
            {
                catalogue = settings.From.Length > 0 ? new LocalExtensionCatalogue(settings.From) : settings.Registry();
                installedStates = settings.Installer().List();
                return 0;
            }) != 0)
        {
            return 1;
        }

        IReadOnlyList<CatalogueEntry> entries = await catalogue.SearchAsync(settings.Query, cancellationToken);
        foreach (CatalogueEntry e in entries)
        {
            string installed = installedStates.FirstOrDefault(s => s.Id == e.Id) is { } s ? $" [installed {s.Version}]" : "";
            Console.WriteLine($"{e.Id} {e.Version} - {e.Name}{installed}");
            Console.WriteLine($"  {e.Description}");
            Console.WriteLine(settings.From.Length > 0 ? $"  install: koine ext install \"{e.ArtifactUrl}\"" : $"  install: koine ext install {e.Id}");
            ExtOutput.PrintCapabilities(e.Capabilities);
            if (ExtOutput.Unsupported(e) is { } why)
            {
                Console.WriteLine($"  incompatible: {why}");
            }
        }

        IReadOnlyList<Diagnostic> diagnostics = catalogue switch
        {
            LocalExtensionCatalogue local => local.Diagnostics,
            RemoteExtensionCatalogue remote => remote.Diagnostics,
            _ => [],
        };
        return DiagnosticPrinter.Print(diagnostics, [], ExtensionManifest.FileName) ? 1 : 0;
    }
}

/// <summary><c>ext install</c>: copy (or register with <c>--dev</c>) and validate; enabled only with consent when it declares capabilities.</summary>
internal sealed class ExtInstallCommand : AsyncCommand<ExtInstallSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ExtInstallSettings settings, CancellationToken cancellationToken)
    {
        // A bare extension id (kebab-case: no separator, no extension) names a registry entry; anything else is
        // a path. So `acme-dark` is never silently satisfied by a same-named folder in the current directory —
        // pass `./acme-dark` for that — and a mistyped path never turns into a registry lookup.
        bool registry = !settings.Dev && ExtensionManifestValidator.IdPattern().IsMatch(settings.Path);
        return registry ? await InstallFromRegistryAsync(settings, cancellationToken) : InstallLocal(settings);
    }

    // A registry id: resolved through the index, refused before download when this Koine cannot load its
    // extension API, downloaded with a size cap, and installed only if its SHA-256 matches the index's digest.
    private static async Task<int> InstallFromRegistryAsync(ExtInstallSettings settings, CancellationToken ct)
    {
        RemoteExtensionCatalogue registry = null!;
        if (ExtOutput.Guard(() =>
            {
                if (settings.Sha256 is not null)
                {
                    throw new ExtensionInstallException($"--sha256 verifies a local archive, and '{settings.Path}' is a registry id (pass ./{settings.Path} for a local file); a registry install checks the digest the index pins.");
                }

                registry = settings.Registry();
                return 0;
            }) != 0)
        {
            return 1;
        }

        CatalogueEntry? entry = await registry.GetAsync(settings.Path, ct);
        if (entry is null)
        {
            Console.Error.WriteLine($"error: no registry extension '{settings.Path}' (pass ./{settings.Path} for a local folder).");
            DiagnosticPrinter.Print(registry.Diagnostics, [], ExtensionManifest.FileName);
            return 1;
        }

        if (ExtOutput.Unsupported(entry) is { } why)
        {
            Console.Error.WriteLine($"error: {entry.Id} {why}; nothing was downloaded.");
            return 1;
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("koine-ext-");
        try
        {
            string archive = System.IO.Path.Combine(temp.FullName, entry.Id + System.IO.Path.GetExtension(new Uri(entry.ArtifactUrl!).AbsolutePath));
            try
            {
                await using FileStream file = File.Create(archive);
                await registry.DownloadAsync(entry, file, ct);
            }
            catch (ExtensionInstallException ex)
            {
                Console.Error.WriteLine($"error: {ex.Message}");
                return 1;
            }

            return ExtOutput.Guard(() =>
            {
                ExtensionInstaller installer = settings.Installer();
                ExtensionState state = installer.Install(archive, settings.Yes, entry.Sha256);
                Console.Write("installed: ");
                ExtOutput.Report(installer, state);
                Console.WriteLine($"  sha256: {entry.Sha256} (verified against the registry index)");
                return 0;
            });
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static int InstallLocal(ExtInstallSettings settings) => ExtOutput.Guard(() =>
    {
        ExtensionInstaller installer = settings.Installer();
        if (settings.Dev && settings.Sha256 is not null)
        {
            throw new ExtensionInstallException("--sha256 verifies an archive; --dev registers a folder in place.");
        }

        ExtensionState state = settings.Dev
            ? installer.InstallDev(settings.Path, settings.Yes)
            : installer.Install(settings.Path, settings.Yes, settings.Sha256);
        Console.Write("installed: ");
        ExtOutput.Report(installer, state);
        if (File.Exists(settings.Path))
        {
            // The digest the archive was installed from, verified or not, so it can be compared out of band.
            using FileStream archive = File.OpenRead(settings.Path);
            Console.WriteLine($"  sha256: {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(archive))}");
        }
        return 0;
    });
}

/// <summary><c>ext update</c>: replace with a new version; refuses a capability escalation without <c>--yes</c>.</summary>
internal sealed class ExtUpdateCommand : Command<ExtUpdateSettings>
{
    public override int Execute(CommandContext context, ExtUpdateSettings settings, CancellationToken cancellationToken) => ExtOutput.Guard(() =>
    {
        ExtensionInstaller installer = settings.Installer();
        switch (installer.Update(settings.Id, settings.Path, settings.Yes, settings.Sha256))
        {
            case UpdateOutcome.UpToDate:
                Console.WriteLine($"{settings.Id} is already up to date.");
                return 0;
            case UpdateOutcome.NeedsApproval:
                Console.Error.WriteLine($"error: the new version of {settings.Id} asks for access it was not granted; nothing changed.");
                Console.Error.WriteLine($"  review it, then: koine ext update {settings.Id} {settings.Path} --yes");
                return 1;
            default:
                Console.Write("updated: ");
                ExtOutput.Report(installer, installer.GetState(settings.Id)!);
                return 0;
        }
    });
}

/// <summary><c>ext enable</c>.</summary>
internal sealed class ExtEnableCommand : Command<ExtEnableSettings>
{
    public override int Execute(CommandContext context, ExtEnableSettings settings, CancellationToken cancellationToken) => ExtOutput.Guard(() =>
    {
        ExtensionInstaller installer = settings.Installer();
        ExtOutput.Report(installer, installer.SetEnabled(settings.Id, true, settings.Yes));
        return 0;
    });
}

/// <summary><c>ext disable</c>: keeps the folder and the grants; withdraws the contributions.</summary>
internal sealed class ExtDisableCommand : Command<ExtIdSettings>
{
    public override int Execute(CommandContext context, ExtIdSettings settings, CancellationToken cancellationToken) => ExtOutput.Guard(() =>
    {
        ExtOutput.PrintState(settings.Installer().SetEnabled(settings.Id, false));
        return 0;
    });
}

/// <summary><c>ext uninstall</c>: removes the folder (never a dev install's) and every recorded grant.</summary>
internal sealed class ExtUninstallCommand : Command<ExtIdSettings>
{
    public override int Execute(CommandContext context, ExtIdSettings settings, CancellationToken cancellationToken) => ExtOutput.Guard(() =>
    {
        if (!settings.Installer().Uninstall(settings.Id))
        {
            throw new ExtensionInstallException($"Extension '{settings.Id}' is not installed.");
        }

        Console.WriteLine($"uninstalled: {settings.Id}");
        return 0;
    });
}
