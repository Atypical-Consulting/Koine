using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Koine.Compiler.Extensions;

namespace Koine.Compiler.Semantics;

/// <summary>
/// Loads external <see cref="IModelAnalyzer"/> plugins from assemblies named in <c>koine.config</c>'s
/// <c>analyzers</c> key (issue #69 — opening Koine as a platform). For each assembly it reflects for
/// public, concrete types implementing <see cref="IModelAnalyzer"/> with a public parameterless
/// constructor and instantiates one of each.
///
/// <para>Loading is <b>robust</b>: an assembly that cannot be loaded, a type that cannot be inspected
/// or instantiated, is skipped — never crashing the compile. The default (no <c>analyzers</c> key →
/// no paths) loads zero externals, so compiler behavior is identical to having no plugin system.</para>
/// </summary>
public static class AnalyzerLoader
{
    // Inherently incompatible with trimming and Native AOT, so the callers are told rather than the warning
    // suppressed. A CLI/MCP filesystem feature: the trimmed browser-wasm build loads no plugin.
    private const string AnalyzerPluginsAreTrimUnsafe =
        "Reflects over external plugin assemblies named in koine.config, which need a JIT and are not seen by the trimmer.";

    /// <summary>
    /// Loads every external analyzer from the given assembly paths, in path order then discovery
    /// order within each assembly. Unresolvable paths/types are skipped silently. Returns an empty
    /// list when <paramref name="assemblyPaths"/> is null or empty.
    /// </summary>
    [RequiresUnreferencedCode(AnalyzerPluginsAreTrimUnsafe)]
    [RequiresDynamicCode(AnalyzerPluginsAreTrimUnsafe)]
    public static IReadOnlyList<IModelAnalyzer> Load(IReadOnlyList<string>? assemblyPaths)
    {
        if (assemblyPaths is null || assemblyPaths.Count == 0)
        {
            return Array.Empty<IModelAnalyzer>();
        }

        var analyzers = new List<IModelAnalyzer>();
        foreach (var path in assemblyPaths)
        {
            LoadFromAssembly(path, analyzers);
        }

        return analyzers;
    }

    [RequiresUnreferencedCode(AnalyzerPluginsAreTrimUnsafe)]
    [RequiresDynamicCode(AnalyzerPluginsAreTrimUnsafe)]
    private static void LoadFromAssembly(string path, List<IModelAnalyzer> sink)
    {
        Assembly assembly;
        try
        {
            // An absolute path loads directly; a bare/relative name is resolved against the loaded
            // assemblies (so a test can point the loader at its own already-loaded assembly).
            assembly = LoadAssembly(path);
        }
        catch
        {
            return; // unloadable assembly: skip, don't crash the compile
        }

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // Partially loadable assembly: keep the types that did resolve.
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }
        catch
        {
            return;
        }

        foreach (Type type in types)
        {
            if (!IsLoadableAnalyzer(type))
            {
                continue;
            }

            try
            {
                if (Activator.CreateInstance(type) is IModelAnalyzer analyzer)
                {
                    sink.Add(analyzer);
                }
            }
            catch
            {
                // Constructor threw / type couldn't be instantiated: skip this one.
            }
        }
    }

    [RequiresUnreferencedCode(AnalyzerPluginsAreTrimUnsafe)]
    [RequiresDynamicCode(AnalyzerPluginsAreTrimUnsafe)]
    private static Assembly LoadAssembly(string path)
    {
        var name = SimpleName(path);

        // Prefer an already-loaded assembly matching by simple name. This lets a host reference an
        // analyzer baked into an assembly that is already in the load context, avoids re-loading a
        // second copy of it, and takes precedence over a same-named file in the current directory.
        Assembly? match = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        // A real assembly file on disk loads into its own collectible KoineExtensionLoadContext: its
        // dependencies resolve from its folder, the contract types are shared with the host. That is
        // dependency isolation and unload, not a security boundary — the plugin is trusted code.
        if (File.Exists(path))
        {
            return KoineExtensionLoadContext.LoadPlugin(path);
        }

        // Fall back to a by-name load (resolves against the probing path).
        return Assembly.Load(new AssemblyName(name));
    }

    /// <summary>
    /// The assembly simple name a path/name refers to: the file name, with only a real assembly
    /// extension (<c>.dll</c>/<c>.exe</c>) stripped. A bare name like <c>Koine.Compiler.Tests</c> is
    /// returned unchanged — <see cref="System.IO.Path.GetFileNameWithoutExtension(string)"/> would wrongly drop its
    /// <c>.Tests</c> suffix as if it were an extension.
    /// </summary>
    private static string SimpleName(string path)
    {
        var file = Path.GetFileName(path);
        if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return file[..^4];
        }

        return file;
    }

    [RequiresUnreferencedCode(AnalyzerPluginsAreTrimUnsafe)]
    [RequiresDynamicCode(AnalyzerPluginsAreTrimUnsafe)]
    private static bool IsLoadableAnalyzer(Type type)
    {
        try
        {
            // Publicly visible (a top-level public type or a public type nested only inside public
            // types), concrete, and constructible with no arguments.
            return IsPubliclyVisible(type)
                && type is { IsAbstract: false, IsInterface: false }
                && typeof(IModelAnalyzer).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when a type and every enclosing type in its nesting chain are publicly visible.</summary>
    private static bool IsPubliclyVisible(Type type)
    {
        for (Type? t = type; t is not null; t = t.DeclaringType)
        {
            if (t.IsNested)
            {
                if (!t.IsNestedPublic)
                {
                    return false;
                }
            }
            else if (!t.IsPublic)
            {
                return false;
            }
        }

        return true;
    }
}
