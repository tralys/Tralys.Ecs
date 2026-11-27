using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>On the runtime, a member marked [OwnedBy] is one step of a protocol its owners run, so it is reached only from an owner type,
/// or from the owner members named, and a new write path cannot hand-roll the protocol.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnedByAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.OwnedElsewhere, Diagnostics.AmbiguousOwner];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var assembly = start.Compilation.Assembly;
            if (
                !Symbols.IsRuntime(assembly)
                || assembly.GetTypeByMetadataName(Symbols.OwnedByAttribute) is not { } owned
            )
                return;
            start.RegisterSymbolAction(symbol => CheckOwners(symbol, owned), SymbolKind.Method);
            start.RegisterOperationAction(
                operation => Analyze(operation, owned),
                OperationKind.Invocation,
                OperationKind.MethodReference,
                OperationKind.PropertyReference,
                OperationKind.ObjectCreation,
                OperationKind.Unary,
                OperationKind.Binary,
                OperationKind.Conversion,
                OperationKind.Increment,
                OperationKind.Decrement,
                OperationKind.CompoundAssignment
            );
        });
    }

    static void CheckOwners(SymbolAnalysisContext context, INamedTypeSymbol owned)
    {
        foreach (var mark in Marks(context.Symbol, owned))
        {
            var (owners, members) = Read(mark);
            foreach (var owner in owners)
            {
                foreach (var member in members)
                {
                    var count = owner
                        .GetMembers(member)
                        .Count(m =>
                            m
                                is IMethodSymbol { MethodKind: MethodKind.Ordinary }
                                    or IPropertySymbol
                        );
                    if (count == 1)
                        continue;
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.AmbiguousOwner,
                            mark.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken)
                                .GetLocation()
                                ?? context.Symbol.Locations.FirstOrDefault()
                                ?? Location.None,
                            member,
                            count,
                            owner.Name
                        )
                    );
                }
            }
        }
    }

    static void Analyze(OperationAnalysisContext context, INamedTypeSymbol owned)
    {
        if (context.Operation is IMethodReferenceOperation reference)
            Check(context, owned, reference.Method);
        else
            foreach (var callee in EffectGraph.Callees(context.Operation))
                Check(context, owned, callee.Method);
    }

    static void Check(
        OperationAnalysisContext context,
        INamedTypeSymbol owned,
        IMethodSymbol method
    )
    {
        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        var marks = Marks(definition, owned);
        if (marks.Count == 0)
            return;
        var caller = MemberOf(context.ContainingSymbol);
        if (marks.Any(mark => Allows(mark, caller)))
            return;
        context.ReportDiagnostic(
            Diagnostic.Create(
                Diagnostics.OwnedElsewhere,
                context.Operation.Syntax.GetLocation(),
                definition.ContainingType.Name + "." + definition.Name,
                string.Join(", ", marks.Select(Describe))
            )
        );
    }

    static List<AttributeData> Marks(ISymbol symbol, INamedTypeSymbol owned) =>
        [
            .. symbol
                .GetAttributes()
                .Where(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, owned)),
        ];

    static ISymbol MemberOf(ISymbol symbol)
    {
        while (
            symbol
                is IMethodSymbol
                {
                    MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction
                }
        )
            symbol = symbol.ContainingSymbol;
        return symbol is IMethodSymbol { AssociatedSymbol: { } associated } ? associated : symbol;
    }

    static bool Allows(AttributeData mark, ISymbol caller)
    {
        var (owners, members) = Read(mark);
        for (var type = caller.ContainingType; type is not null; type = type.ContainingType)
        {
            foreach (var owner in owners)
            {
                if (
                    SymbolEqualityComparer.Default.Equals(
                        type.OriginalDefinition,
                        owner.OriginalDefinition
                    ) && (members.IsEmpty || members.Contains(caller.Name))
                )
                    return true;
            }
        }
        return false;
    }

    static (ImmutableArray<INamedTypeSymbol> Owners, ImmutableArray<string> Members) Read(
        AttributeData mark
    )
    {
        var arguments = mark.ConstructorArguments;
        if (arguments.Length == 0)
            return ([], []);
        if (arguments[0].Kind == TypedConstantKind.Array)
            return ([.. arguments[0].Values.Select(v => v.Value).OfType<INamedTypeSymbol>()], []);
        var members =
            arguments.Length > 1 ? arguments[1].Values.Select(v => v.Value).OfType<string>() : [];
        return (arguments[0].Value is INamedTypeSymbol owner ? [owner] : [], [.. members]);
    }

    static string Describe(AttributeData mark)
    {
        var (owners, members) = Read(mark);
        var types = string.Join(", ", owners.Select(o => o.Name));
        return members.IsEmpty ? types : $"{types}.{{{string.Join(", ", members)}}}";
    }
}
