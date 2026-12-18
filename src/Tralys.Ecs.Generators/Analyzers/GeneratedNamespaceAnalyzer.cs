using System.Collections.Concurrent;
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
    const string AttributeSuffix = "Attribute";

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
            var names = Names.Of(start.Compilation);
            start.RegisterSyntaxNodeAction(
                node => Analyze(node, names),
                SyntaxKind.IdentifierName,
                SyntaxKind.GenericName
            );
        });
    }

    static void Analyze(SyntaxNodeAnalysisContext context, Names names)
    {
        var name = (SimpleNameSyntax)context.Node;
        if (
            name.IsPartOfStructuredTrivia()
            || !names.MayName(name, context.SemanticModel, context.CancellationToken)
        )
            return;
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

    // A name binds only to its own spelling, save through an alias, an attribute's short form or a named argument.
    sealed class Names
    {
        readonly HashSet<string> members = new(StringComparer.Ordinal);
        readonly HashSet<string> parameters = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<SyntaxTree, HashSet<string>> aliases = new();

        public static Names Of(Compilation compilation)
        {
            var names = new Names();
            foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                if (Symbols.IsRuntime(assembly) && Namespace(assembly) is { } plumbing)
                {
                    foreach (var type in plumbing.GetTypeMembers())
                        names.Add(type);
                }
            }
            return names;
        }

        static INamespaceSymbol? Namespace(IAssemblySymbol assembly)
        {
            INamespaceSymbol? space = assembly.GlobalNamespace;
            foreach (var part in Plumbing.Split('.'))
                space = space?.GetNamespaceMembers().FirstOrDefault(n => n.Name == part);
            return space;
        }

        void Add(INamedTypeSymbol type)
        {
            AddSpelling(members, type.Name);
            foreach (var member in type.GetMembers())
            {
                members.Add(member.Name);
                var signature = member switch
                {
                    IMethodSymbol method => method.Parameters,
                    IPropertySymbol property => property.Parameters,
                    _ => [],
                };
                foreach (var parameter in signature)
                    parameters.Add(parameter.Name);
            }
            foreach (var nested in type.GetTypeMembers())
                Add(nested);
        }

        static void AddSpelling(HashSet<string> set, string name)
        {
            set.Add(name);
            if (
                name.Length > AttributeSuffix.Length
                && name.EndsWith(AttributeSuffix, StringComparison.Ordinal)
            )
                set.Add(name.Substring(0, name.Length - AttributeSuffix.Length));
        }

        public bool MayName(SimpleNameSyntax name, SemanticModel model, CancellationToken token)
        {
            var text = name.Identifier.ValueText;
            if (
                members.Contains(text)
                || name.Parent is NameColonSyntax && parameters.Contains(text)
            )
                return true;
            if (!aliases.TryGetValue(name.SyntaxTree, out var visible))
                visible = aliases.GetOrAdd(name.SyntaxTree, Aliases(model, token));
            return visible.Contains(text);
        }

        // File-level import scopes carry other files' global aliases; namespace-level ones are read here.
        static HashSet<string> Aliases(SemanticModel model, CancellationToken token)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            var root = (CompilationUnitSyntax)model.SyntaxTree.GetRoot(token);
            foreach (
                var directive in root.DescendantNodes(node =>
                        node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax
                    )
                    .OfType<UsingDirectiveSyntax>()
            )
            {
                if (directive.Alias is { } alias)
                    AddSpelling(found, alias.Name.Identifier.ValueText);
            }
            foreach (var scope in model.GetImportScopes(root.EndOfFileToken.SpanStart, token))
            {
                foreach (var alias in scope.Aliases)
                    AddSpelling(found, alias.Name);
            }
            return found;
        }
    }
}
