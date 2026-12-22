using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tralys.Ecs.Generators.Metadata;

readonly struct StoredField(
    IFieldSymbol symbol,
    string? spoken,
    AttributeData? capture,
    bool isRowKey
)
{
    public IFieldSymbol Symbol => symbol;

    public string Name => spoken ?? symbol.Name;

    /// <summary>The compiler named it, so only an accessor reaches it: an auto-property's backing field, or a captured primary-constructor parameter.</summary>
    public bool IsUnspeakable => spoken is not null;

    /// <summary>Whether <c>value.Name</c> reads it, as a field or through its property.</summary>
    public bool IsReadable =>
        !IsUnspeakable
        || (symbol.AssociatedSymbol is not null && SyntaxFacts.IsValidIdentifier(Name));

    public bool IsFixed => symbol.IsFixedSizeBuffer;

    public bool IsPointer => Symbols.MentionsPointer(symbol.Type);

    public bool IsRowKey => isRowKey;

    public int Policy => capture?.ConstructorArguments.FirstOrDefault().Value is int c ? c : 0;

    public string? PolicyName =>
        capture is null ? null : Symbols.EnumMember(capture.ConstructorArguments.FirstOrDefault());

    public ISymbol Declaration => (ISymbol?)symbol.AssociatedSymbol ?? symbol;
}

static class StoredFields
{
    public static IEnumerable<StoredField> Of(ITypeSymbol type)
    {
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.IsStatic && !(type.IsTupleType && IsTupleAlias(field.Name)))
                yield return Classify(field);
        }
    }

    // A static one included, so the builder can refuse it.
    public static IEnumerable<StoredField> RowKeys(ITypeSymbol type) =>
        type.GetMembers().OfType<IFieldSymbol>().Select(Classify).Where(f => f.IsRowKey);

    public static (int Length, StoredField Element)? InlineArray(ITypeSymbol type)
    {
        var attribute = type.GetAttributes()
            .FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString()
                == "System.Runtime.CompilerServices.InlineArrayAttribute"
            );
        if (
            attribute is null
            || attribute.ConstructorArguments.Length != 1
            || attribute.ConstructorArguments[0].Value is not int length
        )
            return null;
        foreach (var element in Of(type))
            return (length, element);
        return null;
    }

    // A tuple also lists each field under its element's own name, and each item past the seventh, which Rest stores.
    static bool IsTupleAlias(string field) =>
        field
            is not (
                "Item1"
                or "Item2"
                or "Item3"
                or "Item4"
                or "Item5"
                or "Item6"
                or "Item7"
                or "Rest"
            );

    static StoredField Classify(IFieldSymbol field)
    {
        AttributeData? capture = null;
        var rowKey = false;
        foreach (var attribute in field.GetAttributes())
        {
            if (capture is null && Symbols.IsAttribute(attribute, Symbols.Capture))
                capture = attribute;
            else if (Symbols.IsAttribute(attribute, Symbols.RowKey))
                rowKey = true;
        }
        return new StoredField(
            field,
            field.AssociatedSymbol?.Name ?? SpokenName(field.Name),
            capture,
            rowKey
        );
    }

    // The compiler writes '<Name>' and a suffix; a referenced assembly's field has no other link to its property.
    static string? SpokenName(string field) =>
        field.StartsWith("<", StringComparison.Ordinal) && field.LastIndexOf('>') is > 1 and var end
            ? field.Substring(1, end - 1)
            : null;
}
