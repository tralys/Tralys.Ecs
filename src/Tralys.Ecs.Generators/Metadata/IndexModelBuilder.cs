using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

static class IndexModelBuilder
{
    public static string Build(
        INamedTypeSymbol type,
        DeclKind kind,
        bool generic,
        List<AttributeData> attributes,
        List<IndexModel> indexes,
        List<Problem> problems
    )
    {
        string? access = Symbols.Visibility(type, "public");
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var ordinal = 0; ordinal < attributes.Count; ordinal++)
        {
            var attribute = attributes[ordinal];
            var index = Index(
                type,
                attribute,
                ordinal,
                problems,
                out var name,
                out var keys,
                out var problem
            );
            if (kind != DeclKind.Component)
                problem = "only components with a value can be indexed";
            else if (generic || Symbols.InGenericType(type))
                problem = "indexes on generic components are not supported";
            else if (index is not null)
            {
                var keyAccess = access;
                foreach (var key in keys)
                    keyAccess = Symbols.Visibility(key, keyAccess);
                if (keyAccess is null)
                    problem =
                        "the component, its containers and the key's types must be public or internal to get index accessors";
                else if (!names.Add(name))
                    problem = $"another index of the type is named '{name}'";
                else
                    access = keyAccess;
            }
            if (problem is not null)
            {
                problems.Add(
                    new Problem(
                        Diagnostics.InvalidIndex,
                        At(type, attribute),
                        name,
                        Symbols.Name(type),
                        problem
                    )
                );
                continue;
            }
            if (index is not null)
                indexes.Add(index);
        }
        return access ?? "";
    }

    static List<string> Fields(AttributeData attribute, out int kind)
    {
        kind = Symbols.IndexKindOf(attribute) ?? 0;
        var fields = new List<string>();
        if (
            attribute.ConstructorArguments.Length == 1
            && attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array
            && !attribute.ConstructorArguments[0].IsNull
        )
        {
            foreach (var value in attribute.ConstructorArguments[0].Values)
            {
                if (value.Value is string field)
                    fields.Add(field);
            }
        }
        return fields;
    }

    static LocationInfo? At(INamedTypeSymbol type, AttributeData attribute) =>
        LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation())
        ?? LocationInfo.From(type.Locations.FirstOrDefault());

    static IndexModel? Index(
        INamedTypeSymbol type,
        AttributeData attribute,
        int ordinal,
        List<Problem> problems,
        out string name,
        out List<ITypeSymbol> keys,
        out string? problem
    )
    {
        keys = [];
        var fields = Fields(attribute, out var kind);
        var keyFrom = Symbols.Named<string?>(attribute, Symbols.Member.KeyFrom, null);
        var perParent = Symbols.Named(attribute, Symbols.Member.PerParent, false);
        name =
            Symbols.Named<string?>(attribute, Symbols.Member.IndexName, null)
            ?? "By" + (keyFrom ?? string.Concat(fields));
        problem = null;
        if (keyFrom is not null && fields.Count > 0)
            problem = "give the key's fields or KeyFrom, not both";
        else if (keyFrom is null && fields.Count == 0)
            problem = "name the key's fields or a KeyFrom method";
        else if (kind == 2 && fields.Count > 1)
            problem =
                "an ordered index takes one key field: Due bounds keys only from above, so a leading field cannot scope it";
        else if (!SyntaxFacts.IsValidIdentifier(name))
            problem = $"'{name}' is not a valid accessor name";
        if (problem is not null)
            return null;

        string keyType;
        string expression;
        string? tryCall = null;
        if (keyFrom is not null)
        {
            var methods = type.GetMembers(keyFrom).OfType<IMethodSymbol>().ToList();
            if (methods.Count != 1 || !IsKeyFrom(methods[0], type))
            {
                problem =
                    $"KeyFrom '{keyFrom}' must name one static, non-generic method of the type that takes the component by value or by in and either returns the key, or returns bool and gives the key as an out parameter";
                return null;
            }
            var method = methods[0];
            var key = KeyOf(method);
            keys.Add(key);
            keyType = Symbols.Full(key);
            var call = $"{Symbols.Full(type)}.{Symbols.Identifier(keyFrom)}";
            var pass = method.Parameters[0].RefKind == RefKind.None ? "" : "in ";
            if (method.Parameters.Length == 2)
            {
                tryCall = $"{call}({pass}v, out {keyType} k)";
                expression = "k";
            }
            else
                expression = $"{call}({pass}v)";
        }
        else
        {
            var types = new List<string>();
            foreach (var field in fields)
            {
                if (
                    StoredFields
                        .Of(type)
                        .Where(f => f.Name == field && f.IsReadable)
                        .Select(f => f.Symbol.Type)
                        .FirstOrDefault()
                    is not { } key
                )
                {
                    problem = $"'{field}' is not an instance field of the type";
                    return null;
                }
                keys.Add(key);
                types.Add(Symbols.Full(key));
            }
            keyType = types.Count == 1 ? types[0] : "(" + string.Join(", ", types) + ")";
            expression =
                fields.Count == 1
                    ? "v." + Symbols.Identifier(fields[0])
                    : "("
                        + string.Join(", ", fields.Select(f => "v." + Symbols.Identifier(f)))
                        + ")";
        }
        var ordered = kind == 2;
        foreach (var key in keys)
        {
            var refused = Refused(key, ordered ? IsComparable : IsEquatable);
            if (refused is null)
                continue;
            problems.Add(
                new Problem(
                    Diagnostics.IndexKeyNotComparable,
                    At(type, attribute),
                    ordered ? "ordered" : "hashed",
                    Symbols.Name(type),
                    Symbols.Name(refused),
                    ordered ? "IComparable<T>" : "IEquatable<T>",
                    Blocks: false
                )
            );
        }
        if (perParent)
        {
            keyType = $"(global::Tralys.Ecs.Entity, {keyType})";
            expression = $"(parent, {expression})";
        }
        return new IndexModel(
            ordinal,
            kind,
            name,
            new([.. fields]),
            keyFrom,
            Symbols.Named(attribute, Symbols.Member.OnConflict, 0),
            perParent,
            keyType,
            keys.Count == 1 && keys[0].IsReferenceType,
            expression,
            tryCall,
            keys.Exists(key => Symbols.Mentions(key, Symbols.IsObsoleteError)),
            ordered ? new([.. Order(keys[0], "")]) : new([])
        );
    }

    // ValueTuple and Nullable compare a string by the current culture, so whatever holds one is compared part by part here.
    static IEnumerable<string> Order(ITypeSymbol key, string path)
    {
        if (key.SpecialType == SpecialType.System_String)
            return [$"global::System.String.CompareOrdinal(left{path}, right{path})"];
        if (!HoldsString(key))
            return
            [
                $"global::System.Collections.Generic.Comparer<{Symbols.Full(key)}>.Default.Compare(left{path}, right{path})",
            ];
        if (Underlying(key) is { } held)
            return
            [
                $"left{path}.HasValue.CompareTo(right{path}.HasValue)",
                .. Order(held, $"{path}.GetValueOrDefault()"),
            ];
        return ((INamedTypeSymbol)key).TupleElements.SelectMany(
            (item, i) => Order(item.Type, $"{path}.Item{i + 1}")
        );
    }

    static bool HoldsString(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_String
        || (Underlying(type) is { } held && HoldsString(held))
        || (
            type is INamedTypeSymbol { IsTupleType: true } tuple
            && tuple.TupleElements.Any(item => HoldsString(item.Type))
        );

    static ITypeSymbol? Underlying(ITypeSymbol type) =>
        type
            is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
            } nullable
            ? nullable.TypeArguments[0]
            : null;

    static ITypeSymbol KeyOf(IMethodSymbol keyFrom) =>
        keyFrom.Parameters.Length == 2 ? keyFrom.Parameters[1].Type : keyFrom.ReturnType;

    static bool IsKeyFrom(IMethodSymbol method, INamedTypeSymbol type)
    {
        if (
            method
                is not {
                    IsStatic: true,
                    IsGenericMethod: false,
                    ReturnsVoid: false,
                    ReturnsByRef: false,
                    ReturnsByRefReadonly: false,
                    Parameters.Length: 1 or 2,
                }
            || !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, type)
            || method.Parameters[0].RefKind
                is not (RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter)
        )
            return false;
        return method.Parameters.Length == 1
            || (
                method.ReturnType.SpecialType == SpecialType.System_Boolean
                && method.Parameters[1].RefKind == RefKind.Out
            );
    }

    static bool IsEquatable(ITypeSymbol type) =>
        type.SpecialType != SpecialType.None
        || type.TypeKind == TypeKind.Enum
        || Implements(type, "IEquatable");

    // A tuple is equatable and comparable whatever it holds, so each of its items must be itself.
    static ITypeSymbol? Refused(ITypeSymbol type, Func<ITypeSymbol, bool> allowed)
    {
        if (type is not INamedTypeSymbol { IsTupleType: true } tuple)
            return allowed(type) ? null : type;
        foreach (var item in tuple.TupleElements)
        {
            if (Refused(Underlying(item.Type) ?? item.Type, allowed) is { } refused)
                return refused;
        }
        return null;
    }

    static bool IsComparable(ITypeSymbol type) =>
        (type.SpecialType != SpecialType.None && type.SpecialType != SpecialType.System_Object)
        || type.TypeKind == TypeKind.Enum
        || Implements(type, "IComparable");

    static bool Implements(ITypeSymbol type, string name) =>
        type.AllInterfaces.Any(i =>
            i.Name == name
            && i.ContainingNamespace?.ToDisplayString() == "System"
            && i.TypeArguments.Length == 1
            && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type)
        );
}
