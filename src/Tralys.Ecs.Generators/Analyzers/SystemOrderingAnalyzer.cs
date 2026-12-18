using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Tralys.Ecs.Generators.Systems;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>Reports a system's or set's ordering edge that cannot hold, a set nested in itself or in a type that is not a set, and a
/// nesting or ordering attribute on a type that is neither.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SystemOrderingAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.InvalidOrdering, Diagnostics.InvalidSet];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!Symbols.IsRuntime(start.Compilation.Assembly))
                start.RegisterSymbolAction(Analyze, SymbolKind.NamedType);
        });
    }

    static void Analyze(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        var edges = Ordering.Edges(type);
        var inSet = Ordering.InSet(type);
        if (edges.Count == 0 && inSet is null)
            return;
        var name = Symbols.Name(type);
        var isSet = Ordering.IsSet(type);
        if (!isSet && !Symbols.Has(type, Symbols.System))
        {
            foreach (var edge in edges)
                Report(edge.Attribute, Diagnostics.InvalidOrdering, name, Unread);
            if (inSet is not null)
                Report(inSet, Diagnostics.InvalidOrdering, name, Unread);
            return;
        }
        if (isSet && inSet is not null && Ordering.Parent(type) is { } parent)
        {
            if (!Ordering.IsSet(parent))
                Report(inSet, Diagnostics.InvalidSet, name, Symbols.Name(parent));
            else if (
                Ordering.Chain(type, out var repeated) is var chain
                && SymbolEqualityComparer.Default.Equals(repeated, type)
            )
                Report(
                    inSet,
                    Diagnostics.InvalidOrdering,
                    name,
                    $"is nested in itself: {string.Join(" in ", chain.Select(s => s.Name))} in {type.Name}; take one of them out"
                );
        }
        foreach (var edge in edges)
        {
            if (Ordering.Problem(type, edge, edges) is { } problem)
                Report(edge.Attribute, Diagnostics.InvalidOrdering, name, problem);
        }

        void Report(
            AttributeData attribute,
            DiagnosticDescriptor descriptor,
            string subject,
            string detail
        ) =>
            context.ReportDiagnostic(
                Diagnostic.Create(
                    descriptor,
                    attribute
                        .ApplicationSyntaxReference?.GetSyntax(context.CancellationToken)
                        .GetLocation()
                        ?? type.Locations.FirstOrDefault()
                        ?? Location.None,
                    subject,
                    detail
                )
            );
    }

    const string Unread =
        "is placed in a set or ordered, but is neither a [System] nor a [SystemSet], so nothing reads it; mark it or drop the attribute";
}
