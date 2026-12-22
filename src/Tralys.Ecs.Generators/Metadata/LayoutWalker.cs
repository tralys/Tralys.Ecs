using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

// With reach set, the walk is emitted outside the owner, so every field it reads must be visible from that assembly.
sealed class LayoutWalker(
    Compilation compilation,
    INamedTypeSymbol owner,
    FieldAccessors accessors,
    IAssemblySymbol? reach = null,
    LocationInfo? at = null
)
{
    const string Unsafe = "global::System.Runtime.CompilerServices.Unsafe";
    const int MaxDepth = 16;

    public readonly List<RefModel> EntityRefs = [];
    public readonly List<RefModel> BufferHandles = [];
    public readonly List<RefModel> ReferencedFields = [];
    public readonly List<Problem> Problems = [];
    readonly List<ITypeSymbol> elements = [];
    readonly HashSet<ITypeSymbol> visiting = new(SymbolEqualityComparer.Default);

    public void Walk()
    {
        var shape = reach is null ? null : owner.OriginalDefinition;
        if (StoredFields.InlineArray(owner) is { } inline)
            Elements(
                owner,
                inline.Length,
                inline.Element.Symbol.Type,
                "v",
                0,
                NameOf(owner, inline.Element),
                Where(inline.Element),
                [],
                shape
            );
        else
            Walk(owner, "v", 0, top: true, [], shape);
        if (Open(owner))
            return;
        Measure(owner, "v", 0, top: true, [], root: null);
        for (var i = 0; i < elements.Count; i++)
            Measure(
                elements[i],
                "e" + i,
                0,
                top: false,
                [],
                new RootModel("e" + i, Symbols.Full(elements[i]))
            );
    }

    LocationInfo? Location => at ?? LocationInfo.From(owner.Locations.FirstOrDefault());

    string Target => reach?.Name ?? Symbols.Name(owner);

    static string NameOf(ITypeSymbol type, StoredField field) =>
        Symbols.Name(type) + "." + field.Name;

    LocationInfo? Where(StoredField field) =>
        at ?? LocationInfo.From(field.Declaration.Locations.FirstOrDefault()) ?? Location;

    void Walk(
        ITypeSymbol type,
        string access,
        int depth,
        bool top,
        ImmutableArray<string> through,
        ITypeSymbol? shape
    )
    {
        Overlaid(type);
        foreach (var field in StoredFields.Of(type))
        {
            if (field.IsFixed)
                continue;
            var name = NameOf(type, field);
            var where = Where(field);
            var fieldType = field.Symbol.Type;
            var fieldShape = Shape(
                shape?.GetMembers(field.Symbol.Name).OfType<IFieldSymbol>().FirstOrDefault()?.Type
            );
            if (!fieldType.IsValueType && fieldType is not ITypeParameterSymbol)
                Managed(fieldType, name, where, fieldShape);
            else if (Reach(type, field, access, top, through) is { } reached)
                Visit(
                    fieldType,
                    reached.Access,
                    depth,
                    name,
                    where,
                    reached.Through,
                    fieldShape,
                    null
                );
            else if (ContainsEntity(fieldType) || ContainsBufferHandle(fieldType))
                Problems.Add(
                    new Problem(
                        Diagnostics.InaccessibleEntityField,
                        where,
                        Symbols.Name(owner),
                        name,
                        Target
                    )
                );
        }
    }

    // Nothing in the bytes tells which of two fields sharing them was written, so neither can be freed or rewritten.
    void Overlaid(ITypeSymbol type)
    {
        var placed = new Dictionary<int, StoredField>();
        foreach (var field in StoredFields.Of(type))
        {
            if (
                OffsetOf(field.Symbol) is not { } offset
                || !(ContainsEntity(field.Symbol.Type) || ContainsBufferHandle(field.Symbol.Type))
            )
                continue;
            if (!placed.TryGetValue(offset, out var first))
                placed[offset] = field;
            else if (!SymbolEqualityComparer.Default.Equals(first.Symbol.Type, field.Symbol.Type))
                Problems.Add(
                    new Problem(
                        Diagnostics.InvalidDeclaration,
                        Where(field),
                        Symbols.Name(owner),
                        $"holds '{NameOf(type, first)}' and '{NameOf(type, field)}' at one offset, where nothing tells which of them the bytes are; give each its own"
                    )
                );
        }
    }

    static int? OffsetOf(IFieldSymbol field) =>
        field
            .GetAttributes()
            .FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString()
                == "System.Runtime.InteropServices.FieldOffsetAttribute"
            )
            ?.ConstructorArguments.FirstOrDefault()
            .Value as int?;

    (string Access, ImmutableArray<string> Through)? Reach(
        ITypeSymbol type,
        StoredField field,
        string access,
        bool top,
        ImmutableArray<string> through
    )
    {
        if (!field.IsUnspeakable && Visible(field, top))
            return (access + "." + Symbols.Identifier(field.Name), through);
        if (type is not INamedTypeSymbol receiver || accessors.For(receiver, field) is not { } of)
            return null;
        var receiving = access == "v" ? "ref v" : $"ref {Unsafe}.AsRef(in {access})";
        return ($"{of.Name}.Of({receiving})", through.Add(of.Declaration));
    }

    bool Visible(StoredField field, bool top) =>
        reach is null
            ? top || compilation.IsSymbolAccessibleWithin(field.Symbol, owner)
            : compilation.IsSymbolAccessibleWithin(field.Symbol, reach);

    static ITypeSymbol? Shape(ITypeSymbol? shape) => shape is ITypeParameterSymbol ? null : shape;

    // The declaring assembly's walk already reports a problem whose shape names no type parameter.
    static bool Shared(ITypeSymbol? shape) => shape is not null && !Mentions(shape);

    static bool Mentions(ITypeSymbol type, ITypeParameterSymbol? only = null) =>
        type switch
        {
            ITypeParameterSymbol parameter => only is null
                || SymbolEqualityComparer.Default.Equals(parameter, only),
            IArrayTypeSymbol array => Mentions(array.ElementType, only),
            IPointerTypeSymbol pointer => Mentions(pointer.PointedAtType, only),
            INamedTypeSymbol named => named.TypeArguments.Any(t => Mentions(t, only))
                || (named.ContainingType is { } outer && Mentions(outer, only)),
            _ => false,
        };

    static bool Open(ITypeSymbol type) =>
        type is ITypeParameterSymbol
        || (
            type is INamedTypeSymbol named
            && (named.TypeArguments.Any(Open) || (named.ContainingType is { } outer && Open(outer)))
        );

    void Visit(
        ITypeSymbol type,
        string access,
        int depth,
        string field,
        LocationInfo? where,
        ImmutableArray<string> through,
        ITypeSymbol? shape,
        string? hasValue
    )
    {
        if (Symbols.Is(type, Symbols.Entity))
        {
            EntityRefs.Add(new RefModel(access, Symbols.Full(type), null, new(through), hasValue));
            return;
        }
        if (Symbols.Is(type, Symbols.BufferHandle))
        {
            Buffer((INamedTypeSymbol)type, field, where, shape);
            BufferHandles.Add(new RefModel(access, Symbols.Full(type), null, new(through)));
            return;
        }
        if (type is ITypeParameterSymbol parameter)
        {
            EntityRefs.Add(
                new RefModel(
                    access,
                    parameter.Name,
                    "typeof(" + parameter.Name + ") == typeof(global::Tralys.Ecs.Entity)",
                    new(through),
                    hasValue
                )
            );
            return;
        }
        if (!type.IsValueType)
        {
            Managed(type, field, where, shape);
            return;
        }
        if (type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum)
            return;
        if (depth > MaxDepth)
        {
            if (ContainsEntity(type) || ContainsBufferHandle(type))
                Problems.Add(
                    new Problem(
                        Diagnostics.InvalidDeclaration,
                        where,
                        Symbols.Name(owner),
                        $"holds an entity or buffer handle in '{field}', in structs nested too deeply for generated metadata to reach; nest them less deeply"
                    )
                );
            return;
        }
        if (!visiting.Add(type))
            return;
        if (
            type is INamedTypeSymbol { IsGenericType: true } nullable
            && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
        )
            Visit(
                nullable.TypeArguments[0],
                Nullable(nullable, access, "Value"),
                depth + 1,
                field,
                where,
                through,
                Shape((shape as INamedTypeSymbol)?.TypeArguments.FirstOrDefault()),
                Nullable(nullable, access, "HasValue")
            );
        else if (StoredFields.InlineArray(type) is { } inline)
            Elements(
                type,
                inline.Length,
                inline.Element.Symbol.Type,
                access,
                depth + 1,
                field,
                where,
                through,
                shape
            );
        else
        {
            if (Concealed(type).Any(t => ContainsEntity(t) || ContainsBufferHandle(t)))
                Managed(type, field, where, shape);
            Walk(type, access, depth + 1, top: false, through, shape);
        }
        visiting.Remove(type);
    }

    void Elements(
        ITypeSymbol array,
        int length,
        ITypeSymbol element,
        string access,
        int depth,
        string field,
        LocationInfo? where,
        ImmutableArray<string> through,
        ITypeSymbol? shape
    )
    {
        var elementShape = Shape(
            shape is null ? null : StoredFields.InlineArray(shape)?.Element.Symbol.Type
        );
        var found = EntityRefs.Count + BufferHandles.Count;
        for (var i = 0; i < length; i++)
        {
            Visit(
                element,
                $"{Unsafe}.Add(ref {Unsafe}.As<{Symbols.Full(array)}, {Symbols.Full(element)}>(ref {Unsafe}.AsRef(in {access})), {i})",
                depth,
                field,
                where,
                through,
                elementShape,
                null
            );
            if (EntityRefs.Count + BufferHandles.Count == found)
                return;
        }
    }

    static string Nullable(INamedTypeSymbol nullable, string access, string member) =>
        $"{Unsafe}.As<{Symbols.Full(nullable)}, global::Tralys.Ecs.Generated.NullableLayout<{Symbols.Full(nullable.TypeArguments[0])}>>(ref {Unsafe}.AsRef(in {access})).{member}";

    void Buffer(INamedTypeSymbol handle, string field, LocationInfo? where, ITypeSymbol? shape)
    {
        var element = handle.TypeArguments[0];
        if (Composite(element) && !elements.Contains(element, SymbolEqualityComparer.Default))
            elements.Add(element);
        if (Shared(shape) || Symbols.Is(element, Symbols.Entity))
            return;
        if (ContainsEntity(element))
            Problems.Add(
                new Problem(
                    Diagnostics.EntityInManagedCollection,
                    where,
                    field,
                    Symbols.Name(owner),
                    Symbols.Name(handle),
                    Blocks: false
                )
            );
        if (ContainsBufferHandle(element))
            Problems.Add(
                new Problem(
                    Diagnostics.InvalidDeclaration,
                    where,
                    Symbols.Name(owner),
                    $"holds buffer handles in the elements of '{field}', where the arena can neither free nor copy them; keep the nested values in one buffer, or in a relation or rows",
                    Blocks: false
                )
            );
    }

    void Measure(
        ITypeSymbol type,
        string access,
        int depth,
        bool top,
        ImmutableArray<string> through,
        RootModel? root,
        bool unmeasured = false
    )
    {
        if (depth > MaxDepth || !visiting.Add(type))
            return;
        var referenced =
            !top
            && !SymbolEqualityComparer.Default.Equals(
                type.OriginalDefinition.ContainingAssembly,
                compilation.Assembly
            )
            && (root is null || !LayoutKey.IsDefault(type));
        foreach (var field in StoredFields.Of(type))
        {
            var fieldType = field.Symbol.Type;
            if (field.IsPointer || Reach(type, field, access, top, through) is not { } reached)
                continue;
            // A -1 stands for these offsets in the images already written, which measuring them would refuse.
            var hidden =
                unmeasured
                || (
                    root is null
                    && reached.Through.Length > through.Length
                    && Mentions(field.Symbol.OriginalDefinition.Type)
                );
            if (referenced)
                ReferencedFields.Add(
                    new RefModel(
                        hidden ? null : reached.Access,
                        Symbols.Full(fieldType),
                        null,
                        new(hidden ? [] : reached.Through),
                        Root: root
                    )
                );
            if (
                fieldType is INamedTypeSymbol { IsGenericType: true } nullable
                && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            )
            {
                if (Composite(nullable.TypeArguments[0]))
                    Measure(
                        nullable.TypeArguments[0],
                        Nullable(nullable, reached.Access, "Value"),
                        depth + 1,
                        top: false,
                        reached.Through,
                        root,
                        hidden
                    );
            }
            else if (Composite(fieldType))
                Measure(
                    fieldType,
                    reached.Access,
                    depth + 1,
                    top: false,
                    reached.Through,
                    root,
                    hidden
                );
        }
        visiting.Remove(type);
    }

    static bool Composite(ITypeSymbol type) =>
        type.IsValueType
        && type.SpecialType == SpecialType.None
        && type.TypeKind == TypeKind.Struct
        && !Symbols.Is(type, Symbols.Entity)
        && !Symbols.Is(type, Symbols.BufferHandle);

    void Managed(ITypeSymbol type, string field, LocationInfo? where, ITypeSymbol? shape)
    {
        if (Shared(shape))
            return;
        if (ContainsEntity(type))
            Problems.Add(
                new Problem(
                    Diagnostics.EntityInManagedCollection,
                    where,
                    field,
                    Symbols.Name(owner),
                    Symbols.Name(type),
                    Blocks: false
                )
            );
        if (ContainsBufferHandle(type))
            Problems.Add(
                new Problem(
                    Diagnostics.InvalidDeclaration,
                    where,
                    Symbols.Name(owner),
                    $"holds buffer handles in '{field}', of managed type '{Symbols.Name(type)}', where the arena can neither free nor copy them; keep each BufferHandle in a struct field",
                    Blocks: false
                )
            );
    }

    // A reference assembly declares a private reference field as object, so what a Memory<T> holds shows only in its type arguments.
    IEnumerable<ITypeSymbol> Concealed(ITypeSymbol type)
    {
        if (
            type is not INamedTypeSymbol { TypeArguments.Length: > 0 } named
            || SymbolEqualityComparer.Default.Equals(
                named.OriginalDefinition.ContainingAssembly,
                compilation.Assembly
            )
        )
            return [];
        var fields = StoredFields.Of(named.OriginalDefinition).Select(f => f.Symbol.Type).ToList();
        return fields.Any(f => f.SpecialType == SpecialType.System_Object)
            ? named.TypeArguments.Where(
                (_, i) => !fields.Any(f => Mentions(f, named.OriginalDefinition.TypeParameters[i]))
            )
            : [];
    }

    static bool ContainsEntity(ITypeSymbol type) =>
        Contains(type, Symbols.Entity, 0, new(SymbolEqualityComparer.Default));

    static bool ContainsBufferHandle(ITypeSymbol type) =>
        Contains(type, Symbols.BufferHandle, 0, new(SymbolEqualityComparer.Default));

    static bool Contains(ITypeSymbol type, string symbol, int depth, HashSet<ITypeSymbol> seen)
    {
        if (depth > MaxDepth)
            return false;
        if (Symbols.Is(type, symbol))
            return true;
        if (type is IArrayTypeSymbol array)
            return Contains(array.ElementType, symbol, depth + 1, seen);
        if (type is not INamedTypeSymbol named || !seen.Add(named))
            return false;
        if (Held(named).Any(t => Contains(t, symbol, depth + 1, seen)))
            return true;
        if (named.SpecialType != SpecialType.None)
            return false;
        // The runtime's own classes are handles whose entities the world keeps, not a component's data.
        if (named.TypeKind == TypeKind.Class && Symbols.InRuntime(named))
            return false;
        return named.TypeKind is TypeKind.Class or TypeKind.Struct
            && (
                StoredFields.Of(named).Any(f => Contains(f.Symbol.Type, symbol, depth + 1, seen))
                || (named.BaseType is { } parent && Contains(parent, symbol, depth + 1, seen))
            );
    }

    // A delegate, or an interface that only takes a T, holds none to reach.
    static IEnumerable<ITypeSymbol> Held(INamedTypeSymbol type) =>
        type.TypeKind switch
        {
            TypeKind.Delegate => [],
            TypeKind.Interface => type.TypeArguments.Where(
                (_, i) =>
                    HandsOut(type.OriginalDefinition, type.OriginalDefinition.TypeParameters[i])
            ),
            _ => type.TypeArguments,
        };

    static bool HandsOut(INamedTypeSymbol contract, ITypeParameterSymbol parameter) =>
        contract
            .AllInterfaces.Add(contract)
            .SelectMany(i => i.GetMembers())
            .OfType<IMethodSymbol>()
            .Any(m =>
                Mentions(m.ReturnType, parameter)
                || m.Parameters.Any(p =>
                    Mentions(p.Type, parameter)
                    && (
                        p.RefKind is RefKind.Ref or RefKind.Out
                        || p.Type is not ITypeParameterSymbol
                    )
                )
            );
}
