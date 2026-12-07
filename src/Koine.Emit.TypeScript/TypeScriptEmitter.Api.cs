using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in API layer of <see cref="TypeScriptEmitter"/> (<c>--layers api</c>, #2109), the TS port of
/// <c>CSharpEmitter.Api.cs</c>. Per context, <c>api/&lt;Context&gt;Routes.ts</c> exports
/// <c>&lt;context&gt;Routes(app)</c>: a framework-free route table with one entry per command, factory and
/// query, each decoding its request (route values win over the body, as C#'s <c>with { … }</c> rebind does),
/// running the request's validator and calling the application-layer handler. Verb, path and auth role come
/// from <see cref="RouteDerivation"/>, the source the C# api layer and the OpenAPI document share. The runtime's
/// <c>dispatchApi</c> maps a request onto the table (401/403, 400, 404); any framework can mount it instead.
/// The api layer implies the application layer, whose handlers it calls.
/// </summary>
public sealed partial class TypeScriptEmitter
{
    /// <summary>Whether a context has anything the api layer routes (the same gates as <see cref="EmitApiLayer"/>).</summary>
    private static bool HasApiRoutes(ContextNode ctx) =>
        ctx.Types.OfType<QueryDecl>().Any()
        || ctx.Types.OfType<AggregateDecl>().Any(a => a.RootEntity() is { } root
            && (((a.Repository?.Operations ?? DefaultRepositoryOps).Contains("getById") && root.Commands.Count > 0)
                || ((a.Repository?.Operations ?? DefaultRepositoryOps).Contains("add") && root.Factories.Count > 0)));

    /// <summary>Emits one context's route table, or nothing when it has no command, factory or query to route.</summary>
    private void EmitApiLayer(TsEmitContext emit, List<EmittedFile> files, ContextNode ctx)
    {
        if (!HasApiRoutes(ctx))
        {
            return;
        }

        var context = ctx.Name;
        var routes = new StringBuilder();
        var decoders = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var extra = new List<(string Symbol, string Module)>();

        // First-wins on a duplicate (route, verb), as in C#: KOI1211 rejects it, but an emitter can run unvalidated.
        var seenRoutes = new HashSet<(string Route, string Verb)>();

        foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var rootName = TypeScriptNaming.ToPascalCase(root.Name);

            // Only behaviors the application layer wired (commands need getById, factories add).
            if (ops.Contains("getById"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    RouteInfo info = RouteDerivation.ForCommand(root, cmd);
                    var behavior = rootName + TypeScriptNaming.ToPascalCase(cmd.Name);
                    var fields = new List<(string Prop, TypeRef Type)> { (CommandIdProperty(cmd), new TypeRef(root.IdentityName)) };
                    fields.AddRange(cmd.Parameters.Select(p => (TypeScriptNaming.ToCamelCase(p.Name), p.Type)));
                    if (seenRoutes.Add((info.Route, info.Verb)))
                    {
                        WriteMutationRoute(emit, routes, decoders, extra, ctx, info, behavior, fields, CommandIdProperty(cmd), returnsValue: cmd.ReturnType is not null);
                    }
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    RouteInfo info = RouteDerivation.ForFactory(root, factory);
                    var behavior = rootName + TypeScriptNaming.ToPascalCase(factory.Name);
                    var fields = factory.Parameters.Select(p => (TypeScriptNaming.ToCamelCase(p.Name), p.Type)).ToList();
                    if (seenRoutes.Add((info.Route, info.Verb)))
                    {
                        WriteMutationRoute(emit, routes, decoders, extra, ctx, info, behavior, fields, identityProp: null, returnsValue: true);
                    }
                }
            }
        }

        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            RouteInfo info = RouteDerivation.ForQuery(query);
            if (seenRoutes.Add((info.Route, info.Verb)))
            {
                WriteQueryRoute(emit, routes, decoders, extra, ctx, query, info);
            }
        }

        var ctxPascal = TypeScriptNaming.ToPascalCase(context);
        var sb = new StringBuilder();
        // The doc names no type (Assemble imports every identifier it sees): not even the context, which a type may share.
        WriteDoc(sb, "The bounded context's HTTP routes: one per command, factory and query, each decoding its request, validating it "
            + $"and calling the generated application handler (from register{ctxPascal}Application). Framework-free: serve "
            + "them through dispatchApi, or mount each route on your framework.", "");
        sb.Append("export function ").Append(TypeScriptNaming.ToCamelCase(context)).Append("Routes(app: ").Append(ctxPascal)
          .Append("Application): readonly ApiRoute[] {\n");
        sb.Append(Indent).Append("return [\n");
        sb.Append(routes);
        sb.Append(Indent).Append("];\n");
        sb.Append("}\n");
        foreach (var decoder in decoders.Values)
        {
            sb.Append('\n').Append(decoder);
        }

        extra.Add((ctxPascal + "Application", ModulePathFor(context, KindFolder.Application, ctxPascal + "Application")));
        foreach (var symbol in ApiRuntimeSymbols)
        {
            extra.Add((symbol, TsRuntime.ModuleName));
        }

        files.Add(new EmittedFile(PathFor(context, KindFolder.Api, ctxPascal + "Routes"),
            Assemble(emit, context, KindFolder.Api, sb.ToString(), name: null, SourceSpan.None, extra)));
    }

    /// <summary>The runtime symbols a route module may reference (imported only when its body uses them).</summary>
    private static readonly string[] ApiRuntimeSymbols =
    [
        "ApiParams", "ApiRoute", "apiInput", "decodeObject", "decodeString", "decodeInt", "decodeBool", "decodeDecimal",
        "decodeInstant", "decodeOptional", "decodeList", "decodeSet", "decodeUnsupported", "ApiBadRequestError",
    ];

    /// <summary>
    /// A command or factory route: decodes <c>&lt;Behavior&gt;Request</c> from the JSON body (whatever the verb —
    /// C# binds an <c>@get</c>/<c>@delete</c> request with an explicit <c>[FromBody]</c>), validates it, and
    /// answers 200 with the handler's value when it returns one. A missing aggregate surfaces as the handler's
    /// <c>AggregateNotFoundError</c>, which <c>dispatchApi</c> maps to 404.
    /// </summary>
    private void WriteMutationRoute(
        TsEmitContext emit, StringBuilder routes, SortedDictionary<string, string> decoders, List<(string, string)> extra,
        ContextNode ctx, RouteInfo info, string behavior, IReadOnlyList<(string Prop, TypeRef Type)> fields, string? identityProp,
        bool returnsValue)
    {
        var requestType = behavior + "Request";
        var prop = TypeScriptNaming.ToCamelCase(behavior);
        extra.Add((requestType, ModulePathFor(ctx.Name, KindFolder.Application, behavior + "Handler")));
        var decoder = WriteRequestDecoder(emit, decoders, ctx.Name, requestType, "body", fields, info.TokenBindings, identityProp);

        WriteRouteOpen(routes, info);
        routes.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("const input = apiInput(() => ").Append(decoder)
          .Append("(request.body, request.params), (r) => app.validators.").Append(prop).Append(".validate(r));\n");
        routes.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append(returnsValue
            ? $"return {{ status: 200, body: await app.{prop}.handle(input) }};\n"
            : $"await app.{prop}.handle(input);\n");
        if (!returnsValue)
        {
            routes.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("return { status: 200 };\n");
        }

        WriteRouteClose(routes);
    }

    /// <summary>
    /// A query route: its criteria come from the query string for a body-less verb, or the JSON body otherwise
    /// (C#'s <c>[AsParameters]</c>/<c>[FromBody]</c> split, #1961). A by-identity query with an optional result
    /// maps its miss (<c>undefined</c>) to 404, as C#'s <c>--app-not-found nullable</c> does; with a required result
    /// the miss is the handler's <c>AggregateNotFoundError</c> (404 through <c>dispatchApi</c>).
    /// </summary>
    private void WriteQueryRoute(
        TsEmitContext emit, StringBuilder routes, SortedDictionary<string, string> decoders, List<(string, string)> extra,
        ContextNode ctx, QueryDecl query, RouteInfo info)
    {
        var name = TypeScriptNaming.ToPascalCase(query.Name);
        var prop = TypeScriptNaming.ToCamelCase(query.Name);
        extra.Add((name, ModulePathFor(ModelIndex.NamespaceOf(ctx.Name, query.ModulePath), KindFolder.Queries, name)));
        var fields = query.Criteria.Select(c => (TypeScriptNaming.ToCamelCase(c.Name), c.Type)).ToList();
        var source = RouteDerivation.BodylessVerbs.Contains(info.Verb) ? "query" : "body";
        var decoder = WriteRequestDecoder(emit, decoders, ctx.Name, name, source, fields, info.TokenBindings, identityProp: null);

        WriteRouteOpen(routes, info);
        var i4 = Indent + Indent + Indent + Indent;
        routes.Append(i4).Append("const query = apiInput(() => ").Append(decoder).Append("(request.").Append(source).Append(", request.params));\n");
        if (query.ResultType.IsOptional && ResolveByIdentityQuery(query, ctx) is not null)
        {
            routes.Append(i4).Append("const result = await app.").Append(prop).Append(".handle(query);\n");
            routes.Append(i4).Append("return result === undefined ? { status: 404 } : { status: 200, body: result };\n");
        }
        else
        {
            routes.Append(i4).Append("return { status: 200, body: await app.").Append(prop).Append(".handle(query) };\n");
        }

        WriteRouteClose(routes);
    }

    private static void WriteRouteOpen(StringBuilder routes, RouteInfo info)
    {
        var i2 = Indent + Indent;
        var i3 = i2 + Indent;
        routes.Append(i2).Append("{\n");
        routes.Append(i3).Append("method: ").Append(RuleLiteral(info.Verb.ToUpperInvariant())).Append(",\n");
        routes.Append(i3).Append("path: ").Append(RuleLiteral(info.Route)).Append(",\n");
        if (!string.IsNullOrEmpty(info.AuthRole))
        {
            routes.Append(i3).Append("auth: ").Append(RuleLiteral(info.AuthRole)).Append(",\n");
        }

        routes.Append(i3).Append("handle: async (request) => {\n");
    }

    private static void WriteRouteClose(StringBuilder routes) =>
        routes.Append(Indent).Append(Indent).Append(Indent).Append("},\n").Append(Indent).Append(Indent).Append("},\n");

    /// <summary>
    /// Writes <c>decode&lt;Request&gt;(source, params)</c>, building the request from the decoded
    /// <paramref name="source"/> object (<c>body</c> or <c>query</c>) — except each route-bound field (#1748), which reads its route value instead, so the URL and the
    /// request can never disagree. Like C#, only a scalar, enum or identity binds from the route; any other
    /// matched token stays a body field, with a comment. Returns the decoder's name.
    /// </summary>
    private static string WriteRequestDecoder(
        TsEmitContext emit, SortedDictionary<string, string> decoders, string context, string typeName, string source,
        IReadOnlyList<(string Prop, TypeRef Type)> fields, IReadOnlyList<RouteTokenBinding> bindings, string? identityProp)
    {
        var fnName = "decode" + typeName;
        var fromRoute = new Dictionary<string, string>(StringComparer.Ordinal);
        var comments = new List<string>();
        foreach (RouteTokenBinding binding in bindings.Where(b => b.Target != RouteTokenTarget.Unbound))
        {
            if (emit.Index.Classify(context, binding.Type!.Name) is not (TypeKind.Primitive or TypeKind.Enum or TypeKind.IdValueObject))
            {
                // No type name in the comment: Assemble imports every identifier it sees.
                comments.Add($"// route token '{{{binding.Token}}}': its type is not route-bindable, so it binds from the {source}");
                continue;
            }

            var prop = binding.Target == RouteTokenTarget.Identity ? identityProp! : TypeScriptNaming.ToCamelCase(binding.Member!.Name);
            fromRoute.TryAdd(prop, binding.Token);
        }

        var readsBody = fields.Any(f => !fromRoute.ContainsKey(f.Prop));
        var sb = new StringBuilder();
        sb.Append("function ").Append(fnName).Append('(').Append(readsBody ? "source" : "_source").Append(": unknown, ")
          .Append(fromRoute.Count > 0 ? "params" : "_params").Append(": ApiParams): ").Append(typeName).Append(" {\n");
        foreach (var comment in comments)
        {
            sb.Append(Indent).Append(comment).Append('\n');
        }

        if (readsBody)
        {
            sb.Append(Indent).Append("const ").Append(source).Append(" = decodeObject(source, '").Append(source).Append("');\n");
        }

        sb.Append(Indent).Append("return {");
        sb.Append(fields.Count == 0 ? "" : "\n");
        foreach (var (prop, type) in fields)
        {
            var (value, path) = fromRoute.TryGetValue(prop, out var token)
                ? ($"params[{RuleLiteral(token)}]", token)
                : ($"{source}[{RuleLiteral(prop)}]", prop);
            sb.Append(Indent).Append(Indent).Append(prop).Append(": ").Append(DecoderFor(emit, decoders, context, type))
              .Append('(').Append(value).Append(", ").Append(RuleLiteral(path)).Append("),\n");
        }

        sb.Append(fields.Count == 0 ? "" : Indent).Append("};\n");
        sb.Append("}\n");
        decoders[fnName] = sb.ToString();
        return fnName;
    }

    /// <summary>
    /// The decoder expression for <paramref name="type"/>: a runtime decoder for a primitive or collection, or a
    /// module-level <c>decode&lt;Type&gt;</c> (written once into <paramref name="decoders"/>) for an enum, an
    /// identity or a value object. Anything else (a map, a range, an entity) decodes as unsupported.
    /// </summary>
    private static string DecoderFor(TsEmitContext emit, SortedDictionary<string, string> decoders, string context, TypeRef type)
    {
        if (type.IsOptional)
        {
            return $"decodeOptional({DecoderFor(emit, decoders, context, type with { IsOptional = false })})";
        }

        switch (type.Name)
        {
            case "String": return "decodeString";
            case "Int": return "decodeInt";
            case "Bool": return "decodeBool";
            case "Decimal": return "decodeDecimal";
            case "Instant": return "decodeInstant";
            case ModelIndex.ListTypeName when type.Element is not null:
                return $"decodeList({DecoderFor(emit, decoders, context, type.Element)})";
            case ModelIndex.SetTypeName when type.Element is not null:
                return $"decodeSet({DecoderFor(emit, decoders, context, type.Element)})";
        }

        var lookup = type.Qualifier ?? context;
        var tsName = TypeScriptNaming.ToPascalCase(type.Name);
        var fnName = "decode" + tsName;
        if (decoders.ContainsKey(fnName))
        {
            return fnName;
        }

        switch (emit.Index.Classify(lookup, type.Name))
        {
            case TypeKind.Enum:
                decoders[fnName] =
                    $"function {fnName}(value: unknown, path: string): {tsName}Member {{\n"
                    + $"{Indent}const found = {tsName}TryFromName(decodeString(value, path));\n"
                    + $"{Indent}if (found === undefined) {{\n"
                    + $"{Indent}{Indent}throw new ApiBadRequestError([`${{path}}: not a known value`]);\n"
                    + $"{Indent}}}\n"
                    + $"{Indent}return found;\n"
                    + "}\n";
                return fnName;

            case TypeKind.IdValueObject:
                EntityDecl? owner = emit.Index.EntityDeclaringIdentity(lookup, type.Name);
                var numeric = owner is not null && (owner.IdStrategy == IdentityStrategy.Sequence
                    || (owner.IdStrategy == IdentityStrategy.Natural && owner.IdBackingType == "Int"));
                decoders[fnName] =
                    $"function {fnName}(value: unknown, path: string): {tsName} {{\n"
                    + $"{Indent}return new {tsName}({(numeric ? "decodeInt" : "decodeString")}(value, path));\n"
                    + "}\n";
                return fnName;

            case TypeKind.Value when emit.Index.TryGetDecl(lookup, type.Name, out TypeDecl decl) && decl is ValueObjectDecl vo:
                // Reserve the name first: a value object nesting itself (through a list) must not recurse forever.
                decoders[fnName] = "";
                var memberNames = new HashSet<string>(vo.Members.Select(m => m.Name), StringComparer.Ordinal);
                var args = OrderCtorParams(vo.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames))).Select(m =>
                {
                    var camel = TypeScriptNaming.ToCamelCase(m.Name);
                    // A defaulted member may be omitted: undefined makes the constructor apply its default.
                    var memberType = m.Initializer is not null ? m.Type with { IsOptional = true } : m.Type;
                    return $"{DecoderFor(emit, decoders, lookup, memberType)}(o[{RuleLiteral(camel)}], `${{path}}.{camel}`)";
                }).ToList();
                decoders[fnName] =
                    $"function {fnName}(value: unknown, path: string): {tsName} {{\n"
                    + (args.Count > 0 ? $"{Indent}const o = decodeObject(value, path);\n" : "")
                    + $"{Indent}return new {tsName}({string.Join(", ", args)});\n"
                    + "}\n";
                return fnName;

            default:
                return "decodeUnsupported()";
        }
    }
}
