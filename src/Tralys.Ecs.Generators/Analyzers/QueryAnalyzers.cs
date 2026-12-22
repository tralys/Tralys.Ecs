using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>Checks query bodies and collect predicates: a <c>ref</c> component parameter should be written.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class QueryBodyAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.RefParameterNeverWritten];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(Unwritten, SyntaxKind.MethodDeclaration);
    }

    static void Unwritten(SyntaxNodeAnalysisContext context)
    {
        var syntax = (MethodDeclarationSyntax)context.Node;
        if (
            context.SemanticModel.GetDeclaredSymbol(syntax, context.CancellationToken)
                is not { } method
            || !(Symbols.Has(method, Symbols.Query) || Symbols.Has(method, Symbols.Collect))
        )
            return;
        var flow = syntax switch
        {
            { Body: { } body } => context.SemanticModel.AnalyzeDataFlow(body),
            { ExpressionBody.Expression: { } expression } => context.SemanticModel.AnalyzeDataFlow(
                expression
            ),
            _ => null,
        };
        if (flow is not { Succeeded: true })
            return;
        foreach (var parameter in method.Parameters)
        {
            if (
                parameter.RefKind != RefKind.Ref
                || Symbols.Facts(parameter.Type) is null
                || flow.WrittenInside.Contains(parameter, SymbolEqualityComparer.Default)
                || WrittenThrough(
                    context.SemanticModel.GetOperation(syntax, context.CancellationToken),
                    parameter
                )
            )
                continue;
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.RefParameterNeverWritten,
                    parameter.Locations.FirstOrDefault(),
                    parameter.Name,
                    method.Name
                )
            );
        }
    }

    // Data flow leaves out a struct's indexers, an extension block's ref receiver and what takes an inline array by ref.
    static bool WrittenThrough(IOperation? body, IParameterSymbol parameter) =>
        body is not null
        && body.Descendants()
            .OfType<IParameterReferenceOperation>()
            .Any(r =>
                SymbolEqualityComparer.Default.Equals(r.Parameter, parameter) && IsWritten(r)
            );

    static bool IsWritten(IOperation place) =>
        place.Parent switch
        {
            ISimpleAssignmentOperation assignment => assignment.Target == place
                || assignment is { IsRef: true },
            ICompoundAssignmentOperation compound => compound.Target == place,
            IIncrementOrDecrementOperation => true,
            ICoalesceAssignmentOperation coalesce => coalesce.Target == place,
            ITupleOperation => EffectGraph.DeconstructedInto(place),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            IAddressOfOperation => true,
            IVariableInitializerOperation
            {
                Parent: IVariableDeclaratorOperation { Symbol.RefKind: RefKind.Ref },
            } => true,
            IConditionalOperation { IsRef: true } conditional => conditional.Condition != place
                && IsWritten(conditional),
            IInvocationOperation invocation => invocation.Instance == place
                && TakesReceiverByRef(invocation.TargetMethod, place.Type),
            IPropertyReferenceOperation property when property.Instance == place => EffectGraph
                .Accessors(property, property.Property)
                .Any(accessor =>
                    TakesReceiverByRef(accessor, place.Type) || IsWrittenBy(accessor, property)
                ),
            IImplicitIndexerReferenceOperation indexer when indexer.Instance == place =>
                indexer.IndexerSymbol switch
                {
                    IMethodSymbol slice => !slice.IsReadOnly,
                    IPropertySymbol { RefKind: RefKind.Ref } => IsWritten(indexer),
                    IPropertySymbol { SetMethod: { IsReadOnly: false } } => IsWritten(indexer),
                    _ => false,
                },
            IFieldReferenceOperation field => place.Type is { IsValueType: true }
                && IsWritten(field),
            IInlineArrayAccessOperation access when access.Instance == place => IsSpan(access.Type)
                ? IsWrittenThroughSpan(access)
                : IsWritten(access),
            IConversionOperation conversion => IsSpan(conversion.Type)
                && IsWrittenThroughSpan(conversion),
            IForEachLoopOperation loop => IteratesByRef(loop)
                || Enumerator(loop) is { IsReadOnly: false, ContainingType.IsValueType: true },
            _ => false,
        };

    static bool IsWrittenBy(IMethodSymbol accessor, IPropertyReferenceOperation property) =>
        property.Instance?.Type is { IsValueType: true }
        && (
            property.Property.RefKind == RefKind.Ref
                ? IsWritten(property)
                : accessor.MethodKind == MethodKind.PropertySet && !accessor.IsReadOnly
        );

    static bool IsWrittenThroughSpan(IOperation span) =>
        span.Parent switch
        {
            IConversionOperation conversion => IsSpan(conversion.Type)
                && IsWrittenThroughSpan(conversion),
            IForEachLoopOperation loop => IteratesByRef(loop),
            IPropertyReferenceOperation property when property.Instance == span => property
                .Property
                .IsIndexer && IsWritten(property),
            IImplicitIndexerReferenceOperation indexer when indexer.Instance == span => IsSpan(
                indexer.Type
            )
                ? IsWrittenThroughSpan(indexer)
                : IsWritten(indexer),
            IInvocationOperation { TargetMethod: var method } invocation
                when invocation.Instance == span => IsSpan(method.ReturnType)
                ? IsWrittenThroughSpan(invocation)
                : method.Name is "Clear" or "Fill",
            IIsPatternOperation or ISwitchOperation or ISwitchExpressionOperation => false,
            _ => true,
        };

    static bool IsSpan(ITypeSymbol? type) => Symbols.Is(type, "System.Span`1");

    static bool IteratesByRef(IForEachLoopOperation loop) =>
        loop.LoopControlVariable is IVariableDeclaratorOperation { Symbol.RefKind: RefKind.Ref };

    static IMethodSymbol? Enumerator(IForEachLoopOperation loop) =>
        loop is { Syntax: CommonForEachStatementSyntax syntax, SemanticModel: { } model }
            ? model.GetForEachStatementInfo(syntax).GetEnumeratorMethod
            : null;

    // A member of an extension block names no receiver, so its ref-ness is read off the static method that implements it.
    static bool TakesReceiverByRef(IMethodSymbol member, ITypeSymbol? receiver) =>
        member.ContainingType is { Name: "", ContainingType: { } host }
        && host.GetMembers(member.Name)
            .OfType<IMethodSymbol>()
            .Any(m =>
                m.IsStatic
                && m.Parameters.FirstOrDefault() is { RefKind: RefKind.Ref } first
                && m.Parameters.Length == member.Parameters.Length + 1
                && SymbolEqualityComparer.Default.Equals(
                    first.Type.OriginalDefinition,
                    receiver?.OriginalDefinition
                )
            );
}
