using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in API layer of <see cref="PythonEmitter"/> (issue #2121, <c>--layers api</c>), the Python port of
/// <c>CSharpEmitter.Api.cs</c>. Per context with application handlers it emits <c>&lt;ctx&gt;/api/router.py</c>:
/// a <c>create_&lt;ctx&gt;_router(handlers)</c> returning one FastAPI <c>APIRouter</c> with an endpoint per handler,
/// its verb/path/auth taken from the shared <see cref="RouteDerivation"/> (<c>@route</c>, <c>@get</c>…, <c>@auth</c>).
/// Routes are registered with <c>add_api_route</c>, so the module type-checks with or without FastAPI installed;
/// an <c>@auth</c> role becomes <c>Depends(require_role("&lt;role&gt;"))</c> over a consumer-supplied dependency factory.
/// </summary>
public sealed partial class PythonEmitter
{
    /// <summary>True once the API layer emitted a router: the tree then declares and type-checks against FastAPI.</summary>
    private static bool UsesFastApi(IEnumerable<EmittedFile> files) =>
        files.Any(f => f.Contents.Contains("from fastapi import ", StringComparison.Ordinal));

    /// <summary>One route token lifted into a path parameter: its Python name, annotation, the value it rebinds, and the member it fills (null for the aggregate identity).</summary>
    private sealed record PyPathParam(string Name, string Annotation, string Value, Param? Member);

    // Names an endpoint already uses (its request, the closure over the handlers, the router, `replace`).
    private static readonly HashSet<string> ReservedEndpointNames =
        new(StringComparer.Ordinal) { "request", "handlers", "router", "require_role", "uuid", "error", "Depends", "HTTPException", "ValidationError" };

    /// <summary>
    /// Resolves each bound <c>{token}</c> to a path parameter. Only scalar, enum and identity tokens are route-bindable
    /// (as in C#); an identity arrives as its backing primitive and is wrapped. A token that is not a plain Python
    /// identifier, or collides with a name the endpoint uses, stays unbound and travels in the request.
    /// </summary>
    private static List<PyPathParam> BindRouteTokens(
        IReadOnlyList<RouteTokenBinding> bindings, string context, PythonTypeMapper typeMapper, ModelIndex index)
    {
        var result = new List<PyPathParam>();
        foreach (RouteTokenBinding binding in bindings)
        {
            if (binding.Target == RouteTokenTarget.Unbound || ReservedEndpointNames.Contains(binding.Token)
                || PythonNaming.EscapeIdentifier(binding.Token) != binding.Token
                || !System.Text.RegularExpressions.Regex.IsMatch(binding.Token, "^[A-Za-z_][A-Za-z0-9_]*$"))
            {
                continue;
            }

            TypeRef type = binding.Type!;
            switch (index.Classify(context, type.Name))
            {
                case TypeKind.IdValueObject:
                    EntityDecl? owner = index.EntityDeclaringIdentity(context, type.Name);
                    var backing = owner is null ? "uuid.UUID" : owner.IdStrategy switch
                    {
                        IdentityStrategy.Sequence => "int",
                        IdentityStrategy.Natural => owner.IdBackingType == "Int" ? "int" : "str",
                        _ => "uuid.UUID",
                    };
                    result.Add(new PyPathParam(binding.Token, backing,
                        PythonNaming.ToPascalCase(type.Name) + "(" + binding.Token + ")", binding.Member));
                    break;
                case TypeKind.Primitive or TypeKind.Enum:
                    result.Add(new PyPathParam(binding.Token, typeMapper.Map(type, context), binding.Token, binding.Member));
                    break;
            }
        }

        return result;
    }

    private void EmitApiLayer(
        PyEmitContext emit, List<EmittedFile> files, PythonTypeMapper typeMapper,
        Dictionary<string, List<(PyHandler Handler, object Decl, EntityDecl? Root)>> handlersByContext)
    {
        foreach (var (context, handlers) in handlersByContext)
        {
            var endpoints = new StringBuilder();
            var seen = new HashSet<(string, string)>();
            var requestTypes = new List<string>();
            var auth = false;
            var usesDataclass = false;
            var bodyTypes = new StringBuilder();
            var validated = false;
            foreach (var (handler, decl, root) in handlers)
            {
                (RouteInfo route, string requestType, string returnType) = decl switch
                {
                    CommandDecl c => (RouteDerivation.ForCommand(root!, c), handler.ClassName[..^"Handler".Length] + "Request",
                        c.ReturnType is { } rt ? typeMapper.Map(rt, context) : "None"),
                    FactoryDecl f => (RouteDerivation.ForFactory(root!, f), handler.ClassName[..^"Handler".Length] + "Request",
                        PythonNaming.ToPascalCase(root!.Name)),
                    QueryDecl q => (RouteDerivation.ForQuery(q), PythonNaming.ToPascalCase(q.Name), typeMapper.Map(q.ResultType, context)),
                    _ => throw new InvalidOperationException("unknown handler declaration"),
                };

                // First wins on a duplicate (path, verb), as in C# (the validator reports it as KOI1211).
                if (!seen.Add((route.Route, route.Verb)))
                {
                    continue;
                }

                // A query's criteria are the endpoint's own parameters (the C# [AsParameters]): their annotations
                // resolve in this module, so FastAPI reads scalars from the query string. Commands take the request body.
                // A `{token}` of an @route is lifted into its own path parameter (the C# BuildRouteTokenBindings, #1748):
                // FastAPI binds a function parameter to the path by name, so the parameter is named after the token and
                // the request is rebuilt from it and the body — the route and the body can never silently disagree.
                var i2 = Indent + Indent;
                var pathParams = BindRouteTokens(route.TokenBindings, context, typeMapper, emit.Index);
                string parameters, argument;
                if (decl is QueryDecl query)
                {
                    var byMember = pathParams.Where(b => b.Member is not null)
                        .ToDictionary<PyPathParam, Param, PyPathParam>(b => b.Member!, b => b, ReferenceEqualityComparer.Instance);
                    var names = query.Criteria.Select(c => byMember.TryGetValue(c, out var b) ? b.Name : Snake(c.Name)).ToList();
                    parameters = string.Join(", ", query.Criteria.Select((c, n) =>
                        names[n] + ": " + (byMember.TryGetValue(c, out var b) ? b.Annotation : typeMapper.Map(c.Type, context))));
                    argument = requestType + "(" + string.Join(", ", query.Criteria.Select((c, n) =>
                        byMember.TryGetValue(c, out var b) ? b.Value : names[n])) + ")";
                }
                else
                {
                    requestTypes.Add(requestType);
                    parameters = "request: " + requestType;
                    argument = "request";
                    if (pathParams.Count > 0)
                    {
                        // The body model omits every field the path binds (#2264), so a URL-only call is accepted and a body
                        // that still names one has it ignored: the path value always wins. The real request is built from both.
                        var idField = decl is CommandDecl cmd ? RequestIdField(cmd.Parameters) : null;
                        var fields = new List<(string Name, string Type)>();
                        if (idField is not null)
                        {
                            fields.Add((idField, PythonNaming.ToPascalCase(root!.IdentityName)));
                        }

                        var parms = decl is CommandDecl c2 ? c2.Parameters : ((FactoryDecl)decl).Parameters;
                        fields.AddRange(parms.Select(p => (Snake(p.Name), typeMapper.Map(p.Type, context))));
                        var bound = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var b in pathParams)
                        {
                            // A factory has no id field, and its bindings always carry a member.
                            bound.TryAdd(b.Member is null ? idField ?? b.Name : Snake(b.Member.Name), b.Value);
                        }

                        var bodyType = requestType[..^"Request".Length] + "Body";
                        var bodyDecl = new StringBuilder("@dataclass(frozen=True)\nclass " + bodyType + ":\n");
                        var open = fields.Where(f => !bound.ContainsKey(f.Name)).ToList();
                        bodyDecl.Append(Indent).Append("\"\"\"The request body of `").Append(route.Route).Append("`: the fields the path binds are left out.\"\"\"\n");
                        foreach (var (name, type) in open)
                        {
                            bodyDecl.Append(Indent).Append(name).Append(": ").Append(type).Append('\n');
                        }

                        bodyTypes.Append(bodyDecl).Append("\n\n");
                        // Path parameters first: a defaulted body (nothing left to send) must come last.
                        parameters = string.Join(", ", pathParams.Select(b => b.Name + ": " + b.Annotation)
                            .Append("request: " + bodyType + (open.Count == 0 ? " = " + bodyType + "()" : "")));
                        argument = requestType + "(" + string.Join(", ", fields.Select(f =>
                            f.Name + "=" + (bound.TryGetValue(f.Name, out var v) ? v : "request." + f.Name))) + ")";
                        usesDataclass = true;
                    }
                }

                endpoints.Append(Indent).Append("async def ").Append(handler.Attr).Append('(').Append(parameters).Append(") -> ")
                         .Append(returnType).Append(":\n");
                var call = (returnType == "None" ? "await " : "return await ") + "handlers." + handler.Attr + ".handle(" + argument + ")\n";
                if (handler.HasValidator)
                {
                    // A request that fails its validator is a 422 carrying the messages, not a 500.
                    validated = true;
                    endpoints.Append(i2).Append("try:\n").Append(i2).Append(Indent).Append(call);
                    endpoints.Append(i2).Append("except ValidationError as error:\n");
                    endpoints.Append(i2).Append(Indent).Append("raise HTTPException(status_code=422, detail=error.errors) from error\n\n");
                }
                else
                {
                    endpoints.Append(i2).Append(call).Append('\n');
                }

                endpoints.Append(Indent).Append("router.add_api_route(").Append(PyString(route.Route)).Append(", ").Append(handler.Attr)
                         .Append(", methods=[").Append(PyString(route.Verb)).Append(']');
                if (route.AuthRole is { } role)
                {
                    auth = true;
                    endpoints.Append(", dependencies=[Depends(require_role(").Append(PyString(role)).Append("))]");
                }

                endpoints.Append(")\n\n");
            }

            var bundle = PythonNaming.ToPascalCase(context) + "Handlers";
            var sb = new StringBuilder();
            sb.Append(bodyTypes).Append("def create_").Append(PythonNaming.ToSnakeCase(context)).Append("_router(handlers: ").Append(bundle);
            if (auth)
            {
                sb.Append(", require_role: Callable[[str], Callable[..., object]]");
            }

            sb.Append(") -> APIRouter:\n");
            WriteDoc(sb, auth
                ? $"The {context} context's HTTP endpoints over its application handlers; `require_role(role)` returns the FastAPI dependency guarding an `@auth` route."
                : $"The {context} context's HTTP endpoints over its application handlers.", Indent);
            sb.Append(Indent).Append("router = APIRouter()\n\n");
            sb.Append(endpoints);
            sb.Append(Indent).Append("return router\n");

            var appModule = ModuleDottedFor(context, KindFolder.Application, "handlers");
            var extra = new List<(string Module, string Symbol)> { ("fastapi", "APIRouter"), (appModule, bundle) };
            extra.AddRange(requestTypes.Select(t => (appModule, t)));
            var body = sb.ToString();
            if (validated)
            {
                extra.Add(("fastapi", "HTTPException"));
                extra.Add((ApplicationModule, "ValidationError"));
            }

            if (usesDataclass)
            {
                extra.Add(("dataclasses", "dataclass"));
            }

            if (body.Contains("Depends(", StringComparison.Ordinal))
            {
                extra.Add(("fastapi", "Depends"));
            }

            files.Add(new EmittedFile(
                PathFor(context, KindFolder.Api, "router"),
                WithImports(Assemble(emit, context, body, "router"), extra)));
        }
    }
}
