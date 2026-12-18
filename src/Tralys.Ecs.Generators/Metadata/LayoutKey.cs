using System.Text;
using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Metadata;

// What a stored value's bytes mean through nested structs and buffer elements, so only a layout change refuses them; a referenced struct, whose private fields reference assemblies hide, is keyed by its name too.
static class LayoutKey
{
    const int MaxDepth = 16;

    public static ulong Of(ITypeSymbol type, IAssemblySymbol own)
    {
        var text = new StringBuilder();
        Append(text, type, own, 0);
        var hash = 14695981039346656037UL;
        foreach (var c in text.ToString())
            hash = (hash ^ c) * 1099511628211UL;
        return hash;
    }

    static void Append(StringBuilder text, ITypeSymbol type, IAssemblySymbol own, int depth)
    {
        if (type.SpecialType != SpecialType.None)
        {
            text.Append(type.SpecialType);
            return;
        }
        if (type is IPointerTypeSymbol pointer)
        {
            text.Append('*');
            Append(text, pointer.PointedAtType, own, depth + 1);
            return;
        }
        if (!type.IsValueType)
        {
            text.Append(type.TypeKind);
            return;
        }
        if (Symbols.Is(type, Symbols.Entity))
        {
            text.Append("Entity");
            return;
        }
        if (depth > MaxDepth)
            return;
        if (
            type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }
        )
        {
            text.Append("enum:").Append(underlying.SpecialType);
            return;
        }
        if (
            type is INamedTypeSymbol { TypeArguments.Length: > 0 } named
            && Symbols.Is(type, Symbols.BufferHandle)
        )
        {
            text.Append("buffer<");
            Append(text, named.TypeArguments[0], own, depth + 1);
            text.Append('>');
            return;
        }
        var referenced = !SymbolEqualityComparer.Default.Equals(
            type.OriginalDefinition.ContainingAssembly,
            own
        );
        if (referenced && type is INamedTypeSymbol metadata)
        {
            text.Append(Symbols.MetadataName(metadata.OriginalDefinition));
            if (metadata.TypeArguments.Length > 0)
            {
                text.Append('<');
                foreach (var argument in metadata.TypeArguments)
                {
                    Append(text, argument, own, depth + 1);
                    text.Append(',');
                }
                text.Append('>');
            }
        }
        foreach (var attribute in type.GetAttributes())
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case "System.Runtime.CompilerServices.InlineArrayAttribute":
                    text.Append("[inline:")
                        .Append(attribute.ConstructorArguments.FirstOrDefault().Value)
                        .Append(']');
                    break;
                case "System.Runtime.InteropServices.StructLayoutAttribute" when !referenced:
                    AppendLayout(text, attribute);
                    break;
            }
        }
        text.Append('{');
        foreach (var field in StoredFields.Of(type))
        {
            if (field.IsFixed)
                text.Append("fixed").Append(field.Symbol.FixedSize).Append(':');
            foreach (var attribute in field.Symbol.GetAttributes())
            {
                var name = attribute.AttributeClass?.ToDisplayString();
                if (
                    name is Symbols.Capture
                    && Symbols.EnumMember(attribute.ConstructorArguments.FirstOrDefault())
                        == Symbols.Member.Copy
                )
                    continue;
                if (
                    name is Symbols.Capture or Symbols.RowKey
                    || (
                        name is "System.Runtime.InteropServices.FieldOffsetAttribute" && !referenced
                    )
                )
                    text.Append('[').Append(attribute).Append(']');
            }
            Append(text, field.Symbol.Type, own, depth + 1);
            text.Append(';');
        }
        text.Append('}');
    }

    // Sequential with no Pack or Size is what a struct gets without the attribute, so spelling it out keeps the key.
    static void AppendLayout(StringBuilder text, AttributeData layout)
    {
        var kind = Convert.ToInt32(layout.ConstructorArguments.FirstOrDefault().Value ?? 0);
        var pack = Symbols.Named(layout, "Pack", 0);
        var size = Symbols.Named(layout, "Size", 0);
        if (kind == 0 && pack == 0 && size == 0)
            return;
        text.Append("[layout:")
            .Append(kind)
            .Append(',')
            .Append(pack)
            .Append(',')
            .Append(size)
            .Append(']');
    }
}
