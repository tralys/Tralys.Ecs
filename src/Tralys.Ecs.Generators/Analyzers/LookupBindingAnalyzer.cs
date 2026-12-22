using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Tralys.Ecs.Generators.Systems;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>Reports a lookup a class reads though nothing binds it: only that class can set it, and neither its own code nor what the
/// generator adds to it does.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LookupBindingAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.UnboundLookupField, Diagnostics.ReadonlyLookupField];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!Symbols.IsRuntime(start.Compilation.Assembly))
                new Uses().Register(start);
        });
    }

    // Kept for the whole compilation, since a type nested in the lookup's own may set it too.
    sealed class Uses
    {
        readonly ConcurrentDictionary<ISymbol, bool> read = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<ISymbol, bool> set = new(SymbolEqualityComparer.Default);

        public void Register(CompilationStartAnalysisContext start)
        {
            start.RegisterOperationAction(
                Refer,
                OperationKind.FieldReference,
                OperationKind.PropertyReference
            );
            start.RegisterOperationAction(
                Initialize,
                OperationKind.FieldInitializer,
                OperationKind.PropertyInitializer
            );
            start.RegisterSymbolStartAction(
                type => type.RegisterSymbolEndAction(Report),
                SymbolKind.NamedType
            );
        }

        void Refer(OperationAnalysisContext context)
        {
            var member = ((IMemberReferenceOperation)context.Operation).Member.OriginalDefinition;
            if (Lookups.Holds(member))
                (IsRead(context.Operation) ? read : set)[member] = true;
        }

        void Initialize(OperationAnalysisContext context)
        {
            foreach (var member in Initialized(context.Operation))
                set[member] = true;
        }

        void Report(SymbolAnalysisContext context)
        {
            var type = (INamedTypeSymbol)context.Symbol;
            if (type.TypeKind != TypeKind.Class || Symbols.Has(type, Symbols.System))
                return;
            foreach (var member in type.GetMembers())
            {
                if (
                    read.ContainsKey(member)
                    && !set.ContainsKey(member)
                    && Lookups.IsClosed(member)
                )
                    context.ReportDiagnostic(Unbound(type, member));
            }
        }
    }

    static IEnumerable<ISymbol> Initialized(IOperation initializer) =>
        initializer switch
        {
            IFieldInitializerOperation fields => fields.InitializedFields,
            IPropertyInitializerOperation properties => properties.InitializedProperties,
            _ => [],
        };

    // Any other use may be what sets it.
    static bool IsRead(IOperation reference) =>
        reference.Parent
            is IInvocationOperation
                or IMemberReferenceOperation
                or IArgumentOperation { Parameter.RefKind: RefKind.None or RefKind.In };

    static Diagnostic Unbound(INamedTypeSymbol type, ISymbol lookup)
    {
        var location = lookup.Locations.FirstOrDefault() ?? Location.None;
        var name = Symbols.Name(type);
        if (
            Lookups.Target(lookup) is null
            && type.GetMembers()
                .Any(m => Symbols.Has(m, Symbols.Query) || Symbols.Has(m, Symbols.Collect))
        )
            return Diagnostic.Create(Diagnostics.ReadonlyLookupField, location, lookup.Name, name);
        return Diagnostic.Create(
            Diagnostics.UnboundLookupField,
            location,
            lookup.Name,
            name,
            Symbols.DerivesFrom(type, Symbols.SystemBase)
                ? SystemModelBuilder.UnmarkedSystem(type)
                : $"nothing in '{name}' assigns it and no query of '{name}' binds it; assign it, or make it protected and settable so the query host deriving from '{name}' binds it"
        );
    }
}
