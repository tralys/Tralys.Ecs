using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Metadata;

readonly struct StoredField(
    IFieldSymbol symbol,
    string? property,
    AttributeData? capture,
    bool isRowKey
)
{
    public IFieldSymbol Symbol => symbol;

    public string Name => property ?? symbol.Name;

    public bool IsBacking => property is not null;

    public bool IsFixed => symbol.IsFixedSizeBuffer;

    public bool IsRowKey => isRowKey;

    public int Policy => capture?.ConstructorArguments.FirstOrDefault().Value is int c ? c : 0;

    public string? PolicyName =>
        capture is null ? null : Symbols.EnumMember(capture.ConstructorArguments.FirstOrDefault());

    public ISymbol Declaration => (ISymbol?)symbol.AssociatedSymbol ?? symbol;

    public string Accessor(string method, string type, string receiver) =>
        $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = {Symbols.StringLiteral(symbol.Name)})] "
        + $"static extern ref {type} {method}(ref {receiver} v);";
}

static class StoredFields
{
    public static IEnumerable<StoredField> Of(ITypeSymbol type)
    {
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.IsStatic)
                yield return Classify(field);
        }
    }

    // A static one included, so the builder can refuse it.
    public static IEnumerable<StoredField> RowKeys(ITypeSymbol type) =>
        type.GetMembers().OfType<IFieldSymbol>().Select(Classify).Where(f => f.IsRowKey);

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
            field.AssociatedSymbol?.Name ?? BackingName(field.Name),
            capture,
            rowKey
        );
    }

    // A referenced assembly's backing field has no associated property; its compiler-given name is the only link.
    static string? BackingName(string field) =>
        field.StartsWith("<", StringComparison.Ordinal)
        && field.EndsWith(">k__BackingField", StringComparison.Ordinal)
            ? field.Substring(1, field.IndexOf('>') - 1)
            : null;
}
