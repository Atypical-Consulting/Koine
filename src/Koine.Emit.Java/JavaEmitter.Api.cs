using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in API layer of the Java backend (<c>--layers api</c>, #2191), the Java port of
/// <c>CSharpEmitter.Api.cs</c> by way of the TypeScript one. Per context, <c>&lt;context&gt;.api</c> (or
/// <c>&lt;base&gt;.api.&lt;context&gt;</c> under the layer-first layout) holds <c>&lt;Context&gt;Routes</c>, whose static
/// <c>routes(app)</c> returns a framework-free route table with one entry per command, factory and query, each
/// decoding its request (route values win over the body, as C#'s <c>with { … }</c> rebind does), running the
/// request's validator and calling the application-layer handler. Verb, path and auth role come from
/// <see cref="RouteDerivation"/>, the source the C# api layer and the OpenAPI document share. The runtime's
/// <c>KoineApi.dispatch</c> maps a call onto the table (401/403, 400, 404).
/// <para>
/// No HTTP framework: the TypeScript layer sets the precedent (a route table any framework mounts), and the
/// conformance toolchain is plain <c>javac</c>, so a Spring/JAX-RS binding would need a dependency no other
/// generated Java needs. A request body is the parsed JSON tree any JSON library produces.
/// </para>
/// </summary>
public sealed partial class JavaEmitter
{
    private const string KoineApi = JavaRuntime.Package + ".KoineApi";

    private void EmitApi(JavaEmitContext emit, KoineModel model, List<EmittedFile> files)
    {
        var start = files.Count;
        foreach (ContextNode ctx in model.Contexts)
        {
            EmitApiLayer(emit, files, ctx);
        }

        if (files.Count > start)
        {
            files.Add(new EmittedFile(JavaRuntime.KoineApiFileName, JavaRuntime.KoineApiSource + "\n"));
        }
    }

    /// <summary>Whether a context has anything the api layer routes: a query, or a behavior the application layer wires.</summary>
    private static bool HasApiRoutes(ContextNode ctx) => ctx.Types.OfType<QueryDecl>().Any() || AppBehaviorNames(ctx).Count > 0;

    /// <summary>Emits one context's route table, or nothing when it has no command, factory or query to route.</summary>
    private void EmitApiLayer(JavaEmitContext emit, List<EmittedFile> files, ContextNode ctx)
    {
        if (!HasApiRoutes(ctx))
        {
            return;
        }

        var className = JavaNaming.Type(ctx.Name) + "Routes";
        var api = new ApiEmit(emit, new JavaTypeMapper(emit.Index, ctx.Name, PackageFor), ctx.Name, className);
        var behaviors = AppBehaviorNames(ctx);
        var routes = new List<string>();

        // First-wins on a duplicate (route, verb), as in C#: KOI1211 rejects it, but an emitter can run unvalidated.
        var seen = new HashSet<(string Route, string Verb)>();
        foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            if (ops.Contains("getById"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    RouteInfo info = RouteDerivation.ForCommand(root, cmd);
                    var idProp = CommandIdProperty(cmd);
                    var fields = new List<(string Prop, TypeRef Type)> { (idProp, new TypeRef(root.IdentityName)) };
                    fields.AddRange(cmd.Parameters.Select(p => (JavaNaming.Member(p.Name), p.Type)));
                    if (seen.Add((info.Route, info.Verb)))
                    {
                        routes.Add(MutationRoute(api, info, behaviors[cmd], fields, idProp, returnsValue: cmd.ReturnType is not null));
                    }
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    RouteInfo info = RouteDerivation.ForFactory(root, factory);
                    var fields = factory.Parameters.Select(p => (JavaNaming.Member(p.Name), p.Type)).ToList();
                    if (seen.Add((info.Route, info.Verb)))
                    {
                        routes.Add(MutationRoute(api, info, behaviors[factory], fields, identityProp: null, returnsValue: true));
                    }
                }
            }
        }

        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            RouteInfo info = RouteDerivation.ForQuery(query);
            if (seen.Add((info.Route, info.Verb)))
            {
                routes.Add(QueryRoute(api, ctx, query, info));
            }
        }

        var appType = ApplicationShape(ctx, emit.Index);
        var sb = new StringBuilder();
        WriteJavadoc(sb, $"The {ctx.Name} bounded context's HTTP routes: one per command, factory and query, each decoding its "
            + $"request, validating it and calling the generated application handler. Framework-free: serve them through "
            + "KoineApi.dispatch, or mount each route on your framework.", string.Empty);
        sb.Append("public final class ").Append(className).Append(" {\n");
        sb.Append(Indent).Append("private ").Append(className).Append("() {\n").Append(Indent).Append("}\n\n");
        WriteJavadoc(sb, $"The route table over the wired application layer (from {appType}.create).", Indent);
        // Qualified: a domain type of the same name would make the bare name ambiguous across the two star imports.
        sb.Append(Indent).Append("public static java.util.List<").Append(KoineApi).Append(".Route> routes(")
          .Append(PackageForLayer(ctx.Name, JavaLayer.Application)).Append('.').Append(appType).Append(" app) {\n");
        sb.Append(Indent).Append(Indent).Append("return java.util.List.of(\n");
        sb.Append(string.Join(",\n", routes)).Append(");\n");
        sb.Append(Indent).Append("}\n");
        foreach (var decoder in api.Decoders.Values)
        {
            sb.Append('\n').Append(decoder);
        }

        sb.Append("}\n");
        files.Add(TypeFile(ctx.Name, className, sb.ToString(), JavaLayer.Api));
    }

    /// <summary>The state one context's route table is rendered with: its decoder methods, keyed by name.</summary>
    private sealed record ApiEmit(JavaEmitContext Emit, JavaTypeMapper TypeMapper, string Context, string ClassName)
    {
        public SortedDictionary<string, string> Decoders { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// A command or factory route: decodes <c>&lt;Behavior&gt;Request</c> from the JSON body (whatever the verb — C#
    /// binds an <c>@get</c>/<c>@delete</c> request with an explicit <c>[FromBody]</c>), validates it, and answers 200
    /// with the handler's value when it returns one. A missing aggregate fails the handler's future with
    /// <c>AggregateNotFoundException</c>, which <c>dispatch</c> maps to 404.
    /// </summary>
    private static string MutationRoute(
        ApiEmit api, RouteInfo info, string behavior, IReadOnlyList<(string Prop, TypeRef Type)> fields, string? identityProp, bool returnsValue)
    {
        var requestType = behavior + "Request";
        var component = JavaNaming.Member(behavior);
        var decoder = WriteRequestDecoder(api, requestType, "body", fields, info.TokenBindings, identityProp);
        var i4 = Indent + Indent + Indent + Indent;
        var sb = new StringBuilder();
        WriteRouteOpen(sb, info);
        sb.Append(i4).Append(requestType).Append(" input = ").Append(KoineApi).Append(".input(() -> ").Append(decoder)
          .Append("(request.body(), request.params()), app.").Append(component).Append("Validator());\n");
        sb.Append(i4).Append("return app.").Append(component).Append("().handle(input).thenApply(")
          .Append(returnsValue ? "result" : "ignored").Append(" -> new ").Append(KoineApi).Append(".Response(200, ")
          .Append(returnsValue ? "result" : "null").Append("));\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("})");
        return sb.ToString();
    }

    /// <summary>
    /// A query route: its criteria come from the query string for a body-less verb, or the JSON body otherwise
    /// (C#'s <c>[AsParameters]</c>/<c>[FromBody]</c> split, #1961). A by-identity query with an optional result maps
    /// its miss to 404, as C#'s <c>--app-not-found nullable</c> does; with a required result the miss is the
    /// handler's <c>AggregateNotFoundException</c> (404 through <c>dispatch</c>).
    /// </summary>
    private static string QueryRoute(ApiEmit api, ContextNode ctx, QueryDecl query, RouteInfo info)
    {
        var name = JavaNaming.Type(query.Name);
        var component = JavaNaming.Member(name);
        var fields = query.Criteria.Select(c => (JavaNaming.Member(c.Name), c.Type)).ToList();
        var source = RouteDerivation.BodylessVerbs.Contains(info.Verb) ? "query" : "body";
        var decoder = WriteRequestDecoder(api, name, source, fields, info.TokenBindings, identityProp: null);
        var i4 = Indent + Indent + Indent + Indent;
        var response = KoineApi + ".Response";
        var result = $"app.{component}().handle(query)";
        var answer = !query.ResultType.IsOptional ? $"new {response}(200, {result})"
            : ResolveByIdentityQuery(query, ctx) is not null
                ? $"{result}\n{i4}{Indent}.map(found -> new {response}(200, found))\n{i4}{Indent}.orElseGet(() -> new {response}(404, null))"
                : $"new {response}(200, {result}.orElse(null))";

        var sb = new StringBuilder();
        WriteRouteOpen(sb, info);
        sb.Append(i4).Append(name).Append(" query = ").Append(KoineApi).Append(".input(() -> ").Append(decoder)
          .Append("(request.").Append(source).Append("(), request.params()), null);\n");
        sb.Append(i4).Append("return java.util.concurrent.CompletableFuture.completedFuture(").Append(answer).Append(");\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("})");
        return sb.ToString();
    }

    private static void WriteRouteOpen(StringBuilder sb, RouteInfo info) =>
        sb.Append(Indent).Append(Indent).Append(Indent).Append("new ").Append(KoineApi).Append(".Route(")
          .Append(JavaStringLiteral(info.Verb.ToUpperInvariant())).Append(", ").Append(JavaStringLiteral(info.Route)).Append(", ")
          .Append(string.IsNullOrEmpty(info.AuthRole) ? "null" : JavaStringLiteral(info.AuthRole)).Append(", request -> {\n");

    /// <summary>
    /// Writes <c>decode&lt;Request&gt;(source, params)</c>, building the request from the decoded <paramref name="source"/>
    /// object (<c>body</c> or <c>query</c>) — except each route-bound field (#1748), which reads its route value
    /// instead, so the URL and the request can never disagree. Like C#, only a scalar, enum or identity binds from
    /// the route; any other matched token stays a body field, with a comment. Returns the decoder's name.
    /// </summary>
    private static string WriteRequestDecoder(
        ApiEmit api, string typeName, string source, IReadOnlyList<(string Prop, TypeRef Type)> fields,
        IReadOnlyList<RouteTokenBinding> bindings, string? identityProp)
    {
        var fnName = "decode" + typeName;
        var fromRoute = new Dictionary<string, string>(StringComparer.Ordinal);
        var comments = new List<string>();
        foreach (RouteTokenBinding binding in bindings.Where(b => b.Target != RouteTokenTarget.Unbound))
        {
            if (api.Emit.Index.Classify(api.Context, binding.Type!.Name) is not (TypeKind.Primitive or TypeKind.Enum or TypeKind.IdValueObject))
            {
                comments.Add($"// route token '{{{binding.Token}}}': its type is not route-bindable, so it binds from the {source}");
                continue;
            }

            var prop = binding.Target == RouteTokenTarget.Identity ? identityProp! : JavaNaming.Member(binding.Member!.Name);
            fromRoute.TryAdd(prop, binding.Token);
        }

        var i2 = Indent + Indent;
        var sb = new StringBuilder();
        sb.Append(Indent).Append("private static ").Append(typeName).Append(' ').Append(fnName)
          .Append("(Object source, java.util.Map<String, String> params) {\n");
        foreach (var comment in comments)
        {
            sb.Append(i2).Append(comment).Append('\n');
        }

        if (fields.Any(f => !fromRoute.ContainsKey(f.Prop)))
        {
            sb.Append(i2).Append("java.util.Map<String, Object> ").Append(source).Append(" = ").Append(KoineApi)
              .Append(".decodeObject(source, \"").Append(source).Append("\");\n");
        }

        var args = fields.Select(f => fromRoute.TryGetValue(f.Prop, out var token)
            ? DecodeCall(api, api.Context, f.Type, $"params.get({JavaStringLiteral(token)})", JavaStringLiteral(token))
            : DecodeCall(api, api.Context, f.Type, $"{source}.get({JavaStringLiteral(JsonKey(f.Prop))})", JavaStringLiteral(JsonKey(f.Prop))));
        sb.Append(i2).Append("return new ").Append(typeName).Append('(')
          .Append(fields.Count == 0 ? "" : "\n" + string.Join(",\n", args.Select(a => i2 + Indent + a))).Append(");\n");
        sb.Append(Indent).Append("}\n");
        api.Decoders[fnName] = sb.ToString();
        return fnName;
    }

    /// <summary>
    /// The JSON key of a Java member: the camelCase name without the reserved-word escape (<c>package_</c> reads
    /// <c>"package"</c>), the key the C#/TypeScript layers and the OpenAPI document use.
    /// </summary>
    private static string JsonKey(string member) =>
        member.EndsWith('_') && JavaNaming.EscapeIdentifier(member[..^1]) == member ? member[..^1] : member;

    /// <summary>The call decoding <paramref name="value"/> (a Java expression) as <paramref name="type"/>; <paramref name="path"/> is a Java string expression.</summary>
    private static string DecodeCall(ApiEmit api, string context, TypeRef type, string value, string path)
    {
        var decoder = DecoderRef(api, context, type);
        // A bare method reference (`T::decodeX`) is called directly; a composed decoder through `.decode`.
        return !decoder.Contains('(', StringComparison.Ordinal)
            ? $"{decoder.Replace("::", ".", StringComparison.Ordinal)}({value}, {path})"
            : $"{decoder}.decode({value}, {path})";
    }

    /// <summary>
    /// A <c>KoineApi.Decoder</c> for <paramref name="type"/>: a runtime decoder for a primitive or collection, or a
    /// <c>decode&lt;Type&gt;</c> method (written once into the routes class) for an enum, an identity or a value
    /// object. Anything else (a map, a range, an entity) decodes as unsupported.
    /// </summary>
    private static string DecoderRef(ApiEmit api, string context, TypeRef type)
    {
        if (type.IsOptional)
        {
            return $"{KoineApi}.decodeOptional({DecoderRef(api, context, type with { IsOptional = false })})";
        }

        switch (type.Name)
        {
            case "String": return KoineApi + "::decodeString";
            case "Int": return KoineApi + "::decodeInt";
            case "Bool": return KoineApi + "::decodeBool";
            case "Decimal": return KoineApi + "::decodeDecimal";
            case "Instant": return KoineApi + "::decodeInstant";
            case ModelIndex.ListTypeName when type.Element is not null:
                return $"{KoineApi}.decodeList({DecoderRef(api, context, type.Element)})";
            case ModelIndex.SetTypeName when type.Element is not null:
                return $"{KoineApi}.decodeSet({DecoderRef(api, context, type.Element)})";
        }

        // The context that owns the type (a value object imported from, or nested in a type of, another context
        // resolves there, not through the flat last-declaration-wins view); a foreign type's decoder is named for it.
        var lookup = api.Emit.Index.ResolveOwner(type.Name, type.Qualifier, context).Owner ?? context;
        var javaType = api.TypeMapper.Map(type with { Qualifier = lookup });
        var fnName = "decode" + (lookup == api.Context ? "" : JavaNaming.Type(lookup) + "_") + JavaNaming.Type(type.Name);
        var reference = api.ClassName + "::" + fnName;
        if (api.Decoders.ContainsKey(fnName))
        {
            return reference;
        }

        var open = $"{Indent}private static {javaType} {fnName}(Object value, String path) {{\n";
        var i2 = Indent + Indent;
        switch (api.Emit.Index.Classify(lookup, type.Name))
        {
            case TypeKind.Enum:
                api.Decoders[fnName] = open + $"{i2}return {KoineApi}.decodeEnum({javaType}.class, value, path);\n{Indent}}}\n";
                return reference;

            case TypeKind.IdValueObject:
                // The identity's own entity in its owning context decides the backing; an identity no entity there
                // declares is the branded record the referencing context emits, whose backing is resolved model-wide.
                var backing = (api.Emit.Index.EntityDeclaringIdentity(lookup, type.Name) is { } owner
                    ? JavaIdBacking(owner).JavaType
                    : UnownedIdBackingType(api.Emit, type.Name)) switch
                {
                    "long" => "decodeInt",
                    "String" => "decodeString",
                    _ => "decodeUuid",
                };
                api.Decoders[fnName] = open + $"{i2}return new {javaType}({KoineApi}.{backing}(value, path));\n{Indent}}}\n";
                return reference;

            case TypeKind.Value when api.Emit.Index.TryGetDecl(lookup, type.Name, out TypeDecl decl) && decl is ValueObjectDecl vo:
                // Reserve the name first: a value object nesting itself (through a list) must not recurse forever.
                api.Decoders[fnName] = "";
                var memberNames = new HashSet<string>(vo.Members.Select(m => m.Name), StringComparer.Ordinal);
                var stored = vo.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
                string Decode(Member m)
                {
                    var key = JsonKey(JavaNaming.Member(m.Name));
                    return DecodeCall(api, lookup, m.Type, $"o.get({JavaStringLiteral(key)})", $"path + {JavaStringLiteral("." + key)}");
                }

                string body;
                if (stored.Any(m => m.Initializer is not null))
                {
                    // A defaulted member is optional in the request, as in TS: build the defaulting constructor's
                    // instance from the required members, then take each defaulted member from the request when
                    // present and from that instance (its default) when omitted.
                    var required = stored.Where(m => m.Initializer is null).ToList();
                    var first = string.Join(", ", required.Select(Decode));
                    var ctorArgs = stored.Select(m => m.Initializer is null
                        ? $"d.{JavaNaming.Member(m.Name)}()"
                        : $"o.containsKey({JavaStringLiteral(JsonKey(JavaNaming.Member(m.Name)))}) ? {Decode(m)} : d.{JavaNaming.Member(m.Name)}()");
                    body = $"{i2}java.util.Map<String, Object> o = {KoineApi}.decodeObject(value, path);\n"
                        + $"{i2}{javaType} d = new {javaType}({first});\n"
                        + $"{i2}return new {javaType}({string.Join(", ", ctorArgs)});\n";
                }
                else
                {
                    var ctorArgs = stored.Select(Decode).ToList();
                    body = (ctorArgs.Count > 0 ? $"{i2}java.util.Map<String, Object> o = {KoineApi}.decodeObject(value, path);\n" : "")
                        + $"{i2}return new {javaType}({string.Join(", ", ctorArgs)});\n";
                }

                api.Decoders[fnName] = open + body + $"{Indent}}}\n";
                return reference;

            default:
                return $"{KoineApi}.<{api.TypeMapper.MapBoxed(type)}>decodeUnsupported()";
        }
    }
}
