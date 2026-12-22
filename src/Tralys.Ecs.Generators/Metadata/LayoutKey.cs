using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

// What a stored value's bytes mean through nested structs and buffer elements, so only a layout change refuses them; a referenced struct, whose private fields reference assemblies hide, is keyed by its name too.
static class LayoutKey
{
    const int MaxDepth = 16;

    public static ulong Of(ITypeSymbol type, IAssemblySymbol own)
    {
        var text = new StringBuilder();
        Append(text, type, own, 0, new(SymbolEqualityComparer.Default));
        return Source.Hash(text.ToString());
    }

    /// <summary>Whether a struct's fields alone fix its layout: C#'s default for a struct, or a tuple's, which the runtime chooses.</summary>
    public static bool IsDefault(ITypeSymbol type)
    {
        if (type.IsTupleType)
            return true;
        var definition = type.OriginalDefinition;
        if (definition.ContainingModule.GetMetadata() is not { } module)
            return !definition
                .GetAttributes()
                .Any(a =>
                    a.AttributeClass?.ToDisplayString() == StructLayout && Spelled(a) != (0, 0, 0)
                );
        var row = module
            .GetMetadataReader()
            .GetTypeDefinition(
                (TypeDefinitionHandle)MetadataTokens.EntityHandle(definition.MetadataToken)
            );
        return (row.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.SequentialLayout
            && row.GetLayout().IsDefault;
    }

    const string StructLayout = "System.Runtime.InteropServices.StructLayoutAttribute";

    // A type met inside itself is marked rather than written out again, which would double the text with every field that names it.
    static void Append(
        StringBuilder text,
        ITypeSymbol type,
        IAssemblySymbol own,
        int depth,
        HashSet<ITypeSymbol> within
    )
    {
        if (type.SpecialType != SpecialType.None)
        {
            text.Append(type.SpecialType);
            return;
        }
        if (type is IPointerTypeSymbol pointer)
        {
            text.Append('*');
            Append(text, pointer.PointedAtType, own, depth + 1, within);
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
            Append(text, named.TypeArguments[0], own, depth + 1, within);
            text.Append('>');
            return;
        }
        if (!within.Add(type))
        {
            text.Append('^');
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
                    Append(text, argument, own, depth + 1, within);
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
                case StructLayout when !referenced:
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
            Append(text, field.Symbol.Type, own, depth + 1, within);
            text.Append(';');
        }
        text.Append('}');
        within.Remove(type);
    }

    // Sequential with no Pack or Size is what a struct gets without the attribute, so spelling it out keeps the key.
    static void AppendLayout(StringBuilder text, AttributeData layout)
    {
        var (kind, pack, size) = Spelled(layout);
        if ((kind, pack, size) == (0, 0, 0))
            return;
        text.Append("[layout:")
            .Append(kind)
            .Append(',')
            .Append(pack)
            .Append(',')
            .Append(size)
            .Append(']');
    }

    static (int Kind, int Pack, int Size) Spelled(AttributeData layout) =>
        (
            Convert.ToInt32(layout.ConstructorArguments.FirstOrDefault().Value ?? 0),
            Symbols.Named(layout, "Pack", 0),
            Symbols.Named(layout, "Size", 0)
        );
}
