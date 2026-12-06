# Koine.Compiler

The [Koine](https://github.com/Atypical-Consulting/Koine) compiler as a library. It is the target-agnostic
front end for the Koine DSL for Domain-Driven Design: parser, semantic model and validators. Emitters live in
separate `Koine.Emit.*` packages.

## Install

```bash
dotnet add package Koine.Compiler
dotnet add package Koine.Emit.All     # the built-in emitters (C#, TypeScript, Python, ...)
```

If you only want the command-line tool, install [`Koine.Cli`](https://www.nuget.org/packages/Koine.Cli) instead.

## Pipeline

```
.koi source -> parser -> semantic model -> validators (diagnostics with line/column) -> IEmitter -> files
```

`KoineCompiler` (namespace `Koine.Compiler.Services`) runs the whole pipeline:

```csharp
using Koine.Compiler;
using Koine.Compiler.Services;

var compiler = new KoineCompiler();
CompileResult result = compiler.Compile(File.ReadAllText("domain.koi"), new CSharpEmitter());

foreach (var d in result.Diagnostics)
    Console.WriteLine($"{d.Severity}: {d.Message}");

if (result.Success)
    foreach (var f in result.Files)
        File.WriteAllText(Path.Combine("generated", f.RelativePath), f.Contents);
```

`CSharpEmitter` comes from `Koine.Emit.CSharp` (included in `Koine.Emit.All`). To stop before emitting, use
`Parse` (model plus diagnostics) or `Diagnose` / `DiagnoseWorkspace`. Several files compile into one model with
the `IReadOnlyList<SourceFile>` overloads.

## Extension points

- `IModelAnalyzer` (`Koine.Compiler.Semantics`): add your own semantic checks. Pass them to
  `new KoineCompiler(analyzers)`.
- `IEmitterProvider` / `IEmitter` (`Koine.Compiler.Emit`): ship your own target. A new target is a new
  assembly; the parser and semantic model never change.

## Public API

The public surface is declared in `PublicAPI.Shipped.txt` and enforced at build time, so what ships is what is
intended. Internals are exposed only to Koine's own assemblies and are not supported for consumers.

## Links

- Documentation: https://atypical-consulting.github.io/Koine/
- Source and issues: https://github.com/Atypical-Consulting/Koine

Licensed under Apache-2.0.
