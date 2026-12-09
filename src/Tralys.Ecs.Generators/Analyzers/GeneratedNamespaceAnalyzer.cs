using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>The runtime's <c>Tralys.Ecs.Generated</c> namespace is what generated code calls. Its factories make values that are sound
/// only where the generator puts them, such as a borrow only a walk may hold, so code the generator did not write may not name it,
/// unless the runtime trusts it with its internals.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GeneratedNamespaceAnalyzer : DiagnosticAnalyzer
{
    const string Plumbing = "Tralys.Ecs.Generated";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.HandWrittenPlumbing];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var assembly = start.Compilation.Assembly;
            if (
                Symbols.IsRuntime(assembly)
                || start.Compilation.GetTypeByMetadataName(Symbols.EffectAttribute)
                    is not { ContainingAssembly: var runtime }
                || runtime.GivesAccessTo(assembly)
            )
                return;
            start.RegisterSyntaxNodeAction(
                Analyze,
                SyntaxKind.IdentifierName,
                SyntaxKind.GenericName
            );
        });
    }

    static void Analyze(SyntaxNodeAnalysisContext context)
    {
        var name = (SimpleNameSyntax)context.Node;
        if (name.IsVar || name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null)
            return;
        var model = context.SemanticModel;
        var token = context.CancellationToken;
        var qualifier = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access.Expression,
            QualifiedNameSyntax qualified when qualified.Right == name => qualified.Left,
            _ => null,
        };
        if (qualifier is not null && InPlumbing(model.GetSymbolInfo(qualifier, token).Symbol))
            return;
        var info = model.GetSymbolInfo(name, token);
        if (InPlumbing(info.Symbol ?? info.CandidateSymbols.FirstOrDefault()))
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.HandWrittenPlumbing,
                    name.GetLocation(),
                    name.Identifier.ValueText
                )
            );
    }

    static bool InPlumbing(ISymbol? symbol)
    {
        var type = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
        while (type?.ContainingType is { } outer)
            type = outer;
        return type is not null
            && Symbols.InRuntime(type)
            && type.ContainingNamespace.ToDisplayString() == Plumbing;
    }
}
