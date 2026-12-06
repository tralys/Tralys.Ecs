using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Tralys.Ecs.Generators;

/// <summary>Rejects a <c>[SuppressMessage]</c> or <c>[UnconditionalSuppressMessage]</c> naming an ownership rule (TECS0055). Those
/// attributes silence an analyzer's diagnostics whatever their tags, but not a generator's, so the check runs as a generator.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class SuppressionGuard : IIncrementalGenerator
{
    static readonly ImmutableHashSet<string> Guarded =
    [
        Diagnostics.WrittenOutsideOwner.Id,
        Diagnostics.SecondOwner.Id,
        Diagnostics.UnauthorizedOwner.Id,
        Diagnostics.UnnamedWrite.Id,
        Diagnostics.UncheckedWriteMark.Id,
    ];

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var suppressions = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is AttributeSyntax { ArgumentList.Arguments.Count: >= 2 },
            static (c, token) => Of((AttributeSyntax)c.Node, c.SemanticModel, token)
        );
        context.RegisterSourceOutput(
            suppressions,
            static (output, found) =>
            {
                if (found is { } s)
                    output.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.SuppressedOwnership,
                            Location.Create(s.Path, s.Span, s.Lines),
                            s.Id
                        )
                    );
            }
        );
    }

    static Suppression? Of(AttributeSyntax attribute, SemanticModel model, CancellationToken token)
    {
        if (
            attribute.ArgumentList is not { Arguments: { Count: >= 2 } arguments }
            || model.GetSymbolInfo(attribute, token).Symbol
                is not IMethodSymbol { ContainingType: { } type } constructor
            || type.ContainingNamespace.ToDisplayString() != "System.Diagnostics.CodeAnalysis"
            || type.Name
                is not ("SuppressMessageAttribute" or "UnconditionalSuppressMessageAttribute")
            || CheckId(arguments, constructor, model, token) is not { } checkId
        )
            return null;

        var colon = checkId.IndexOf(':');
        var id = (colon < 0 ? checkId : checkId.Substring(0, colon)).Trim();
        if (!Guarded.Contains(id))
            return null;

        var location = attribute.GetLocation();
        return new Suppression(
            location.SourceTree?.FilePath ?? "",
            location.SourceSpan,
            location.GetLineSpan().Span,
            id
        );
    }

    // By parameter, not position: a named argument may come in any order.
    static string? CheckId(
        SeparatedSyntaxList<AttributeArgumentSyntax> arguments,
        IMethodSymbol constructor,
        SemanticModel model,
        CancellationToken token
    )
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument.NameEquals is not null)
                continue;
            var name =
                argument.NameColon?.Name.Identifier.ValueText
                ?? (i < constructor.Parameters.Length ? constructor.Parameters[i].Name : null);
            if (name == "checkId")
                return model.GetConstantValue(argument.Expression, token).Value as string;
        }
        return null;
    }

    readonly record struct Suppression(
        string Path,
        TextSpan Span,
        LinePositionSpan Lines,
        string Id
    );
}
