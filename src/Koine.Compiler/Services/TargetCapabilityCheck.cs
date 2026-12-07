using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;

namespace Koine.Compiler.Services;

/// <summary>
/// Compares what a model uses (and what a build requests) against the chosen emitter's own
/// <see cref="IEmitter.UnsupportedConstructs"/> declaration and reports one
/// <see cref="DiagnosticCodes.ConstructUnsupportedByTarget"/> warning per occurrence, with the
/// declaration's source span (issue #2221, ADR 0033). Option-driven constructs (a <c>--layers</c>
/// value, the layout, reference-only, source maps) have no source, so they carry
/// <see cref="SourceSpan.None"/>.
/// </summary>
internal static class TargetCapabilityCheck
{
    public static IReadOnlyList<Diagnostic> Check(KoineModel model, IEmitter emitter, EmitterOptions options)
    {
        var unsupported = emitter.UnsupportedConstructs;
        if (unsupported.Count == 0)
        {
            return [];
        }

        var target = emitter.TargetName;
        var diagnostics = new List<Diagnostic>();

        void Report(EmitConstruct construct, string what, SourceSpan span)
        {
            if (unsupported.Contains(construct))
            {
                diagnostics.Add(Diagnostic.Warning(
                    DiagnosticCodes.ConstructUnsupportedByTarget,
                    $"The '{target}' target cannot emit {what} yet; it is left out of the generated code (see the target feature matrix).",
                    span) with
                {
                    // Machine-readable for tooling (and the tests): which construct, for which target.
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = construct.ToString(),
                        ["target"] = target,
                    },
                });
            }
        }

        foreach (var ctx in model.Contexts)
        {
            VisitTypes(ctx.Types, Report);

            foreach (var spec in ctx.Specs)
            {
                Report(EmitConstruct.Specification, $"specification '{spec.Name}'", spec.Span);
            }

            foreach (var service in ctx.Services)
            {
                if (service.Operations.Count > 0)
                {
                    Report(EmitConstruct.DomainService, $"domain service '{service.Name}'", service.Span);
                }

                foreach (var useCase in service.UseCases)
                {
                    Report(EmitConstruct.UseCase, $"use case '{service.Name}.{useCase.Name}'", useCase.Span);
                }
            }

            foreach (var policy in ctx.Policies)
            {
                Report(EmitConstruct.Policy, $"policy '{policy.Name}'", policy.Span);
            }

            foreach (var subscribe in ctx.Subscribes)
            {
                Report(EmitConstruct.Subscriber, $"the subscription to '{subscribe.Context}.{subscribe.EventName}'", subscribe.Span);
            }
        }

        foreach (var relation in model.ContextMap?.Relations ?? [])
        {
            foreach (var acl in relation.AclMappings)
            {
                Report(
                    EmitConstruct.AclTranslator,
                    $"the ACL translator '{acl.UpstreamContext}.{acl.UpstreamType}' -> '{acl.LocalContext}.{acl.LocalType}'",
                    acl.Span);
            }
        }

        foreach (var requested in EmitConstructs.RequestedBy(options).Distinct())
        {
            Report(requested, OptionLabel(requested), SourceSpan.None);
        }

        return diagnostics;
    }

    private static void VisitTypes(IReadOnlyList<TypeDecl> types, Action<EmitConstruct, string, SourceSpan> report)
    {
        foreach (var type in types)
        {
            switch (type)
            {
                case AggregateDecl aggregate:
                    if (aggregate.IsVersioned)
                    {
                        report(EmitConstruct.VersionedAggregate, $"the optimistic concurrency of versioned aggregate '{aggregate.Name}'", aggregate.Span);
                    }

                    foreach (var spec in aggregate.Specs)
                    {
                        report(EmitConstruct.Specification, $"specification '{spec.Name}'", spec.Span);
                    }

                    VisitTypes(aggregate.Types, report);
                    break;

                case EntityDecl entity:
                    foreach (var states in entity.States)
                    {
                        report(EmitConstruct.StateMachine, $"the transition guards of '{entity.Name}.{states.Field}'", states.Span);
                    }

                    break;
            }
        }
    }

    private static string OptionLabel(EmitConstruct construct) => construct switch
    {
        EmitConstruct.ApplicationLayer => "the 'application' layer",
        EmitConstruct.InfrastructureLayer => "the 'infrastructure' layer",
        EmitConstruct.ApiLayer => "the 'api' layer",
        EmitConstruct.RealtimeLayer => "the 'realtime' layer",
        EmitConstruct.LayerFirstLayout => "the 'layerFirst' layout",
        EmitConstruct.ReferenceOnly => "a reference-only surface",
        EmitConstruct.SourceMaps => "source maps",
        _ => construct.ToString(),
    };
}
