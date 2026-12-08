using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

// With reach set, the walk is emitted outside the owner, so every field it reads must be visible from that assembly.
sealed class LayoutWalker(
    Compilation compilation,
    INamedTypeSymbol owner,
    IAssemblySymbol? reach = null,
    LocationInfo? at = null
)
{
    const string Unsafe = "global::System.Runtime.CompilerServices.Unsafe";
    const int MaxDepth = 16;

    public readonly List<RefModel> EntityRefs = [];
    public readonly List<RefModel> BufferHandles = [];
    public readonly List<Problem> Problems = [];
    readonly Dictionary<string, (string Method, string Declaration)> backing = [];

    public void Walk() =>
        Walk(owner, "v", 0, top: true, [], reach is null ? null : owner.OriginalDefinition);

    LocationInfo? Location => at ?? LocationInfo.From(owner.Locations.FirstOrDefault());

    string Target => reach?.Name ?? Symbols.Name(owner);

    void Walk(
        ITypeSymbol type,
        string access,
        int depth,
        bool top,
        ImmutableArray<string> accessors,
        ITypeSymbol? shape
    )
    {
        if (depth > MaxDepth)
            return;
        foreach (var field in StoredFields.Of(type))
        {
            if (field.IsFixed)
                continue;
            var name = Symbols.Name(type) + "." + field.Name;
            var where =
                at ?? LocationInfo.From(field.Declaration.Locations.FirstOrDefault()) ?? Location;
            var fieldType = field.Symbol.Type;
            var fieldShape = Shape(
                shape?.GetMembers(field.Symbol.Name).OfType<IFieldSymbol>().FirstOrDefault()?.Type
            );
            if (!fieldType.IsValueType && fieldType is not ITypeParameterSymbol)
            {
                Managed(fieldType, name, where, fieldShape);
                continue;
            }
            var through = accessors;
            string? fieldAccess;
            if (field.IsBacking)
            {
                fieldAccess = null;
                if (Backing(type, field, top) is { } accessor)
                {
                    fieldAccess =
                        $"{accessor.Method}({(access == "v" ? "ref v" : $"ref {Unsafe}.AsRef(in {access})")})";
                    through = accessors.Add(accessor.Declaration);
                }
            }
            else
            {
                var visible = reach is null
                    ? top || compilation.IsSymbolAccessibleWithin(field.Symbol, owner)
                    : compilation.IsSymbolAccessibleWithin(field.Symbol, reach);
                fieldAccess = visible ? access + "." + Symbols.Identifier(field.Name) : null;
            }
            if (fieldAccess is null)
            {
                if (ContainsEntity(fieldType, 0) || ContainsBufferHandle(fieldType))
                    Problems.Add(
                        new Problem(
                            Diagnostics.InaccessibleEntityField,
                            where,
                            Symbols.Name(owner),
                            name,
                            Target
                        )
                    );
                continue;
            }
            Visit(fieldType, fieldAccess, depth, name, where, through, fieldShape);
        }
    }

    static ITypeSymbol? Shape(ITypeSymbol? shape) => shape is ITypeParameterSymbol ? null : shape;

    // The declaring assembly's walk already reports a problem whose shape names no type parameter.
    static bool Shared(ITypeSymbol? shape) => shape is not null && !Mentions(shape);

    static bool Mentions(ITypeSymbol type) =>
        type switch
        {
            ITypeParameterSymbol => true,
            IArrayTypeSymbol array => Mentions(array.ElementType),
            IPointerTypeSymbol pointer => Mentions(pointer.PointedAtType),
            INamedTypeSymbol named => named.TypeArguments.Any(Mentions)
                || (named.ContainingType is { } outer && Mentions(outer)),
            _ => false,
        };

    // The runtime binds an accessor's type parameters only to its declaring type's, so only the owner may be an open generic receiver.
    (string Method, string Declaration)? Backing(ITypeSymbol receiver, StoredField field, bool top)
    {
        var type = field.Symbol.Type;
        if (
            (!top && Open(receiver))
            || (
                type is not ITypeParameterSymbol
                && !compilation.IsSymbolAccessibleWithin(type, (ISymbol?)reach ?? owner)
            )
        )
            return null;
        var key = Symbols.Full(receiver) + "." + field.Symbol.Name;
        if (!backing.TryGetValue(key, out var accessor))
        {
            var method = "__EcsBacking" + backing.Count;
            accessor = (method, field.Accessor(method, Symbols.Full(type), Symbols.Full(receiver)));
            backing[key] = accessor;
        }
        return accessor;
    }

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
        ImmutableArray<string> accessors,
        ITypeSymbol? shape
    )
    {
        if (Symbols.Is(type, Symbols.Entity))
        {
            EntityRefs.Add(new RefModel(access, Symbols.Full(type), null, new(accessors)));
            return;
        }
        if (Symbols.Is(type, Symbols.BufferHandle))
        {
            if (
                !Shared(shape)
                && type is INamedTypeSymbol { TypeArguments.Length: 1 } handle
                && !Symbols.Is(handle.TypeArguments[0], Symbols.Entity)
                && ContainsEntity(handle.TypeArguments[0], 0)
            )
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
            BufferHandles.Add(new RefModel(access, Symbols.Full(type), null, new(accessors)));
            return;
        }
        if (type is ITypeParameterSymbol parameter)
        {
            EntityRefs.Add(
                new RefModel(
                    access,
                    parameter.Name,
                    "typeof(" + parameter.Name + ") == typeof(global::Tralys.Ecs.Entity)",
                    new(accessors)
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
        if (
            type is INamedTypeSymbol { IsGenericType: true } nullable
            && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
        )
        {
            var inner = nullable.TypeArguments[0];
            var value =
                $"{Unsafe}.As<{Symbols.Full(type)}, global::Tralys.Ecs.Generated.NullableLayout<{Symbols.Full(inner)}>>(ref {Unsafe}.AsRef(in {access})).Value";
            Visit(
                inner,
                value,
                depth + 1,
                field,
                where,
                accessors,
                Shape((shape as INamedTypeSymbol)?.TypeArguments.FirstOrDefault())
            );
            return;
        }

        if (InlineArray(type) is { } inline)
        {
            var elementShape = Shape(shape is null ? null : InlineArray(shape)?.Element);
            for (var i = 0; i < inline.Length; i++)
            {
                var element =
                    $"{Unsafe}.Add(ref {Unsafe}.As<{Symbols.Full(type)}, {Symbols.Full(inline.Element)}>(ref {Unsafe}.AsRef(in {access})), {i})";
                Visit(inline.Element, element, depth + 1, field, where, accessors, elementShape);
            }
            return;
        }
        Walk(type, access, depth + 1, top: false, accessors, shape);
    }

    void Managed(ITypeSymbol type, string field, LocationInfo? where, ITypeSymbol? shape)
    {
        if (Shared(shape))
            return;
        if (ContainsEntity(type, 0))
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

    static (int Length, ITypeSymbol Element)? InlineArray(ITypeSymbol type)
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
        var element = StoredFields.Of(type).Select(f => f.Symbol.Type).FirstOrDefault();
        return element is null ? null : (length, element);
    }

    static bool ContainsEntity(ITypeSymbol type, int depth) =>
        Contains(type, Symbols.Entity, depth);

    static bool ContainsBufferHandle(ITypeSymbol type) => Contains(type, Symbols.BufferHandle, 0);

    static bool Contains(ITypeSymbol type, string symbol, int depth)
    {
        if (depth > MaxDepth)
            return false;
        if (Symbols.Is(type, symbol))
            return true;
        if (type is IArrayTypeSymbol array)
            return Contains(array.ElementType, symbol, depth + 1);
        if (type is INamedTypeSymbol named)
        {
            if (named.TypeArguments.Any(t => Contains(t, symbol, depth + 1)))
                return true;
            if (
                named.IsValueType
                && named.SpecialType == SpecialType.None
                && named.TypeKind != TypeKind.Enum
            )
                return StoredFields.Of(named).Any(f => Contains(f.Symbol.Type, symbol, depth + 1));
        }
        return false;
    }
}
