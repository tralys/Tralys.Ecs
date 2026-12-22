using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

readonly record struct FieldAccessor(string Name, string Declaration);

/// <summary>The accessors one generated scope declares for stored fields it cannot name.</summary>
sealed class FieldAccessors(Compilation compilation, ISymbol within)
{
    readonly Dictionary<string, FieldAccessor> declared = [];

    /// <summary>The method reaching <paramref name="field"/> of a <paramref name="receiver"/>; null when its type cannot be named either.</summary>
    public FieldAccessor? For(INamedTypeSymbol receiver, StoredField field)
    {
        if (
            field.Symbol.Type is not ITypeParameterSymbol
            && !compilation.IsSymbolAccessibleWithin(field.Symbol.Type, within)
        )
            return null;
        var definition = receiver.OriginalDefinition;
        var parameters = Symbols.Nesting(definition).SelectMany(t => t.TypeParameters).ToList();
        var isWithin = SymbolEqualityComparer.Default.Equals(receiver, within);
        var holderParameters = isWithin ? [] : parameters;
        var key = Symbols.Full(definition) + "." + field.Symbol.Name;
        if (!declared.TryGetValue(key, out var accessor))
            declared[key] = accessor = Declare(
                $"__EcsField{declared.Count}",
                definition,
                field.Symbol.OriginalDefinition,
                holderParameters
            );
        return holderParameters.Count == 0
            ? accessor
            : accessor with
            {
                Name =
                    accessor.Name
                    + "<"
                    + string.Join(
                        ", ",
                        Symbols
                            .Nesting(receiver)
                            .SelectMany(t => t.TypeArguments)
                            .Select(Symbols.Full)
                    )
                    + ">",
            };
    }

    // The runtime matches the field's declared signature, so a generic owner's accessor sits in a type with the same parameters.
    static FieldAccessor Declare(
        string name,
        INamedTypeSymbol definition,
        IFieldSymbol field,
        List<ITypeParameterSymbol> parameters
    )
    {
        string Show(ITypeSymbol type) =>
            string.Concat(
                type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat)
                    .Select(part =>
                        part.Symbol is ITypeParameterSymbol parameter
                        && At(parameters, parameter) is >= 0 and var at
                            ? "T" + at
                            : part.ToString()
                    )
            );
        var header =
            parameters.Count == 0
                ? name
                : name
                    + "<"
                    + string.Join(", ", parameters.Select((_, i) => "T" + i))
                    + ">"
                    + string.Concat(parameters.Select((p, i) => Constraints(p, "T" + i, Show)));
        return new(
            name,
            $"{Source.Obsolete} static class {header} {{ [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = {Symbols.StringLiteral(field.Name)})] "
                + $"public static extern ref {Show(field.Type)} Of(ref {Show(definition)} v); }}"
        );
    }

    static int At(List<ITypeParameterSymbol> parameters, ITypeParameterSymbol parameter) =>
        parameters.FindIndex(p => SymbolEqualityComparer.Default.Equals(p, parameter));

    static string Constraints(
        ITypeParameterSymbol parameter,
        string name,
        Func<ITypeSymbol, string> show
    )
    {
        var terms = new List<string>();
        if (parameter.HasUnmanagedTypeConstraint)
            terms.Add("unmanaged");
        else if (parameter.HasValueTypeConstraint)
            terms.Add("struct");
        else if (parameter.HasReferenceTypeConstraint)
            terms.Add("class");
        terms.AddRange(parameter.ConstraintTypes.Select(show));
        if (parameter.HasConstructorConstraint && !parameter.HasValueTypeConstraint)
            terms.Add("new()");
        return terms.Count == 0 ? "" : $" where {name} : {string.Join(", ", terms)}";
    }
}
