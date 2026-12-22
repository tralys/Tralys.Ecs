using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Systems;

/// <summary>Which members of a class hold a lookup, and who can set them.</summary>
static class Lookups
{
    public static bool IsField(IFieldSymbol field) =>
        IsLookup(field.Type) && !Symbols.IsCapturedParameter(field);

    /// <summary>Whether <paramref name="member"/> is a lookup field or auto-property.</summary>
    public static bool Holds(ISymbol member) =>
        member switch
        {
            IFieldSymbol { AssociatedSymbol: null } field => IsField(field),
            IPropertySymbol property => IsLookup(property.Type) && IsAuto(property),
            _ => false,
        };

    /// <summary>The field, or the setter, that assigns the lookup <paramref name="member"/> after construction; null when it holds none or
    /// only construction sets it.</summary>
    public static ISymbol? Target(ISymbol member) =>
        member switch
        {
            _ when !Holds(member) => null,
            IFieldSymbol { IsReadOnly: false } => member,
            IPropertySymbol { SetMethod: { IsInitOnly: false } setter } property
                when property.ExplicitInterfaceImplementations.IsEmpty
                    || property.ContainingType.IsReferenceType => setter,
            _ => null,
        };

    /// <summary>The expression that names <paramref name="member"/> inside its class: an explicit implementation only through its interface.</summary>
    public static string Access(ISymbol member)
    {
        if (
            member is IPropertySymbol property
            && property.ExplicitInterfaceImplementations.FirstOrDefault() is { } implemented
        )
            return $"(({Symbols.Full(implemented.ContainingType)})this).{Symbols.Identifier(implemented.Name)}";
        var owner = member.IsStatic ? Symbols.Full(member.ContainingType) : "this";
        return $"{owner}.{Symbols.Identifier(member.Name)}";
    }

    /// <summary>Whether only the type declaring <paramref name="member"/> can set it.</summary>
    public static bool IsClosed(ISymbol member) =>
        member switch
        {
            IFieldSymbol field => field.IsReadOnly
                || field.DeclaredAccessibility == Accessibility.Private,
            IPropertySymbol property => property.SetMethod
                is null
                    or { DeclaredAccessibility: Accessibility.Private },
            _ => false,
        };

    static bool IsLookup(ITypeSymbol type) =>
        Symbols.Is(type, Symbols.Lookup)
        || Symbols.Is(type, Symbols.IndexLookup)
        || Symbols.Is(type, Symbols.RefLookup)
        || Symbols.Is(type, Symbols.ViewLookup);

    // A referenced assembly hides the backing field, but marks the accessors the compiler wrote.
    static bool IsAuto(IPropertySymbol property) =>
        property
            .ContainingType.GetMembers()
            .OfType<IFieldSymbol>()
            .Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property))
        || (property.GetMethod is { } getter && Symbols.Has(getter, Symbols.CompilerGenerated));
}
