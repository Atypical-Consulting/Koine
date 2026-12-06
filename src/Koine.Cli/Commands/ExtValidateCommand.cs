using System.ComponentModel;
using Koine.Cli.Infrastructure;
using Koine.Compiler.Extensions;
using Spectre.Console.Cli;

namespace Koine.Cli.Commands;

/// <summary>Flags for <c>ext validate</c>.</summary>
internal sealed class ExtValidateSettings : CommandSettings
{
    [CommandArgument(0, "<path>")]
    [Description("An extension folder (holding koine-extension.json), or a folder of extension folders.")]
    public string Path { get; init; } = "";
}

/// <summary>
/// Validates declarative extensions (issue #1937): prints every manifest diagnostic and exits 1 when
/// any is an error, 0 otherwise.
/// </summary>
internal sealed class ExtValidateCommand : Command<ExtValidateSettings>
{
    public override int Execute(CommandContext context, ExtValidateSettings settings, CancellationToken cancellationToken)
    {
        string path = settings.Path;
        IReadOnlyList<LoadedExtension> extensions = File.Exists(System.IO.Path.Combine(path, ExtensionManifest.FileName))
            ? [ExtensionLoader.Load(path)]
            : ExtensionLoader.Discover(path);

        if (extensions.Count == 0)
        {
            Console.Error.WriteLine($"error: no extensions found under '{path}'.");
            return 1;
        }

        var failed = false;
        foreach (LoadedExtension ext in extensions)
        {
            string manifestPath = System.IO.Path.Combine(ext.FolderPath, ExtensionManifest.FileName);
            if (DiagnosticPrinter.Print(ext.Diagnostics, [], manifestPath))
            {
                failed = true;
            }
            else
            {
                Console.WriteLine($"ok: {ext.Manifest!.Id} {ext.Manifest.Version}");
            }
        }

        return failed ? 1 : 0;
    }
}
