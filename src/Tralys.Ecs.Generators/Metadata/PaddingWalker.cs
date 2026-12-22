using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Metadata;

// A struct with a field no expression reaches is marked whole, so a byte is taken for padding only when every field around it was seen.
sealed class PaddingWalker
{
    const string Unsafe = "global::System.Runtime.CompilerServices.Unsafe";
    const string Bytes = "bytes";
    const int MaxDepth = 16;

    readonly Compilation compilation;
    readonly ISymbol within;
    readonly FieldAccessors accessors;
    readonly List<string> marks = [];
    readonly List<string> declarations = [];
    int loops;
    int borrowed;

    PaddingWalker(Compilation compilation, ISymbol within, FieldAccessors accessors)
    {
        this.compilation = compilation;
        this.within = within;
        this.accessors = accessors;
    }

    public static PaddingModel? Of(
        Compilation compilation,
        ITypeSymbol type,
        ISymbol within,
        FieldAccessors accessors
    )
    {
        var walker = new PaddingWalker(compilation, within, accessors);
        if (!type.IsUnmanagedType || !walker.Composite(type))
            return null;
        walker.Field(type, "v", 0);
        return walker.marks.Count == 1
            ? null
            : new PaddingModel(
                Symbols.Full(type),
                new([.. walker.marks]),
                new([.. walker.declarations.Distinct()])
            );
    }

    public static IEnumerable<ElementPaddingModel> OfElements(
        Compilation compilation,
        ITypeSymbol type,
        ISymbol within,
        FieldAccessors accessors
    )
    {
        var handles = new List<INamedTypeSymbol>();
        Handles(type, handles, 0);
        foreach (var handle in handles)
        {
            if (Of(compilation, handle.TypeArguments[0], within, accessors) is { } padding)
                yield return new ElementPaddingModel(Symbols.Full(handle), padding);
        }
    }

    static void Handles(ITypeSymbol type, List<INamedTypeSymbol> found, int depth)
    {
        if (depth > MaxDepth || type is not INamedTypeSymbol { IsValueType: true } named)
            return;
        if (Symbols.Is(type, Symbols.BufferHandle))
        {
            if (!found.Contains(named, SymbolEqualityComparer.Default))
                found.Add(named);
            return;
        }
        if (IsNullable(type))
            Handles(named.TypeArguments[0], found, depth + 1);
        else if (type.SpecialType == SpecialType.None)
        {
            foreach (var field in StoredFields.Of(type))
                Handles(field.Symbol.Type, found, depth + 1);
        }
    }

    static bool IsNullable(ITypeSymbol type) =>
        type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

    bool Own(ITypeSymbol type) =>
        SymbolEqualityComparer.Default.Equals(
            type.OriginalDefinition.ContainingAssembly,
            compilation.Assembly
        );

    // The size and alignment of a type certain to hold no padding, or null when its run-time layout has to be asked.
    (int Size, int Alignment)? Packed(ITypeSymbol type, int depth)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
                return (1, 1);
            case SpecialType.System_Char:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
                return (2, 2);
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Single:
                return (4, 4);
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Double:
            case SpecialType.System_DateTime:
                return (8, 8);
            case SpecialType.System_Decimal:
                return (16, 8);
        }
        if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
            return Packed(underlying, depth);
        if (Symbols.Is(type, Symbols.Entity) || Symbols.Is(type, Symbols.BufferHandle))
            return (8, 4);
        // Metadata of another assembly hides how it lays a struct out.
        if (
            depth > MaxDepth
            || type.TypeKind != TypeKind.Struct
            || type.SpecialType != SpecialType.None
            || !Own(type)
            || Attribute(type, "System.Runtime.InteropServices.StructLayoutAttribute") is not null
            || StoredFields.InlineArray(type) is not null
        )
            return null;
        int size = 0,
            alignment = 1;
        foreach (var field in StoredFields.Of(type))
        {
            if (
                field.IsFixed
                || Packed(field.Symbol.Type, depth + 1) is not { } inner
                || size % inner.Alignment != 0
            )
                return null;
            size += inner.Size;
            alignment = Math.Max(alignment, inner.Alignment);
        }
        return size > 0 && size % alignment == 0 ? (size, alignment) : null;
    }

    bool Fields(ITypeSymbol type, string access, int depth)
    {
        if (depth > MaxDepth)
            return false;
        if (StoredFields.InlineArray(type) is { } inline)
        {
            var element = inline.Element.Symbol.Type;
            if (!compilation.IsSymbolAccessibleWithin(element, within))
                return false;
            var i = "i" + loops++;
            marks.Add($"for (int {i} = 0; {i} < {inline.Length}; {i}++)");
            marks.Add("{");
            Field(
                element,
                $"{Unsafe}.Add(ref {Unsafe}.As<{Symbols.Full(type)}, {Symbols.Full(element)}>(ref {Unsafe}.AsRef(in {access})), {i})",
                depth + 1
            );
            marks.Add("}");
            return true;
        }
        var any = false;
        foreach (var field in StoredFields.Of(type))
        {
            if (IsStandIn(type, field) && IsPair(type))
                continue;
            any = true;
            if (Access(type, field, access) is not { } reached)
                return false;
            if (field.IsFixed)
            {
                // Its elements are read off a local alone, and only an assembly that declares one is sure to allow unsafe code.
                if (!Own(type) || reached.Contains("("))
                    return false;
                var i = "i" + loops++;
                marks.Add(
                    $"unsafe {{ for (int {i} = 0; {i} < {field.Symbol.FixedSize}; {i}++) {Bytes}.Mark(in {reached}[{i}]); }}"
                );
                continue;
            }
            if (field.IsPointer)
                return false;
            Field(field.Symbol.Type, reached, depth + 1);
        }
        return any;
    }

    void Field(ITypeSymbol type, string access, int depth)
    {
        var start = marks.Count;
        var before = borrowed;
        if (Composite(type) && Nested(type, access, depth))
        {
            marks.Add($"{Bytes}.Close(in {access});");
            // Another version of its assembly may lay the struct out without the private fields this one shows.
            if (borrowed != before)
            {
                marks.Insert(start, "{");
                marks.Insert(start, "try");
                marks.Add("}");
                marks.Add("catch (global::System.MissingFieldException)");
                marks.Add("{");
                marks.Add($"{Bytes}.Mark(in {access});");
                marks.Add("}");
            }
            return;
        }
        marks.RemoveRange(start, marks.Count - start);
        marks.Add($"{Bytes}.Mark(in {access});");
    }

    bool Nested(ITypeSymbol type, string access, int depth)
    {
        if (!IsNullable(type) || type is not INamedTypeSymbol nullable)
            return Fields(type, access, depth);
        var layout =
            $"{Unsafe}.As<{Symbols.Full(type)}, global::Tralys.Ecs.Generated.NullableLayout<{Symbols.Full(nullable.TypeArguments[0])}>>(ref {Unsafe}.AsRef(in {access}))";
        marks.Add($"{Bytes}.Mark(in {layout}.HasValue);");
        Field(nullable.TypeArguments[0], layout + ".Value", depth + 1);
        return true;
    }

    bool Composite(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Struct
        && (type.SpecialType == SpecialType.None || IsNullable(type))
        && Packed(type, 0) is null;

    string? Access(ITypeSymbol receiver, StoredField field, string access)
    {
        if (!field.IsUnspeakable && compilation.IsSymbolAccessibleWithin(field.Symbol, within))
            return $"{access}.{Symbols.Identifier(field.Name)}";
        if (
            receiver is not INamedTypeSymbol named
            || IsStandIn(named, field)
            || accessors.For(named, field) is not { } of
        )
            return null;
        declarations.Add(of.Declaration);
        if (!Own(named))
            borrowed++;
        return $"{of.Name}.Of(ref {Unsafe}.AsRef(in {access}))";
    }

    // A framework reference assembly names a stand-in for the fields it hides.
    bool IsStandIn(ITypeSymbol type, StoredField field) =>
        field.Name is "_dummy" or "_dummyPrimitive" && !Own(type);

    // Lists its key and value, so its stand-in hides nothing.
    static bool IsPair(ITypeSymbol type) =>
        Symbols.Is(type, "System.Collections.Generic.KeyValuePair`2");

    static AttributeData? Attribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == name);
}
