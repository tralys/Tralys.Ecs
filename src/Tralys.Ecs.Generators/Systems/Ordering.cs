using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Systems;

/// <summary>What a system's or set's <c>[InSet]</c>, <c>[After]</c> and <c>[Before]</c> attributes declare, and which edges cannot hold;
/// the generator emits only the edges that can, and the analyzer reports the rest.</summary>
static class Ordering
{
    public readonly record struct Declared(ITypeSymbol Target, bool After, AttributeData Attribute);

    public static List<Declared> Edges(INamedTypeSymbol type)
    {
        var edges = new List<Declared>();
        foreach (var attribute in type.GetAttributes())
        {
            var after = Symbols.IsAttribute(attribute, Symbols.RunsAfter);
            if (
                (after || Symbols.IsAttribute(attribute, Symbols.RunsBefore))
                && attribute.AttributeClass is { TypeArguments.Length: 1 } edge
            )
                edges.Add(new Declared(edge.TypeArguments[0], after, attribute));
        }
        return edges;
    }

    public static AttributeData? InSet(INamedTypeSymbol type) =>
        type.GetAttributes()
            .FirstOrDefault(a =>
                Symbols.IsAttribute(a, Symbols.InSet)
                && a.AttributeClass is { TypeArguments.Length: 1 }
            );

    public static ITypeSymbol? Parent(INamedTypeSymbol type) =>
        InSet(type)?.AttributeClass?.TypeArguments[0];

    public static bool IsSet(ITypeSymbol type) => Symbols.Has(type, Symbols.SystemSet);

    /// <summary><paramref name="set"/> and each set it sits in, innermost first, stopping before a set already listed, which
    /// <paramref name="repeated"/> names.</summary>
    public static List<INamedTypeSymbol> Chain(ITypeSymbol? set, out INamedTypeSymbol? repeated)
    {
        var chain = new List<INamedTypeSymbol>();
        repeated = null;
        for (var current = set; current is INamedTypeSymbol named && IsSet(named); )
        {
            if (chain.Contains(named, SymbolEqualityComparer.Default))
            {
                repeated = named;
                break;
            }
            chain.Add(named);
            current = Parent(named);
        }
        return chain;
    }

    /// <summary>Why <paramref name="declarer"/>'s edge cannot hold, or null when it can.</summary>
    public static string? Problem(INamedTypeSymbol declarer, Declared edge, List<Declared> all)
    {
        var target = edge.Target;
        if (SymbolEqualityComparer.Default.Equals(target, declarer))
            return $"is ordered {(edge.After ? "after" : "before")} itself; drop the attribute";
        if (
            all.Exists(other =>
                other.After != edge.After
                && SymbolEqualityComparer.Default.Equals(other.Target, target)
            )
        )
            return $"is ordered both after and before '{Symbols.Name(target)}'; keep the one that holds";
        var name = Symbols.Name(target);
        var declarerIsSet = IsSet(declarer);
        if (IsSet(target))
            return declarerIsSet && Contains(declarer, Chain(target, out _))
                ? $"is ordered against '{name}', which sits inside it, so the edge orders nothing; order '{name}' against what it should follow or precede"
                : null;
        if (
            target is not INamedTypeSymbol { TypeKind: TypeKind.Class } system
            || !Symbols.DerivesFrom(system, Symbols.SystemBase)
        )
            return $"is ordered against '{name}', which is neither a system nor a [SystemSet]; name a system class or a set";
        if (system.IsAbstract)
            return $"is ordered against '{name}', which is abstract, so no schedule holds it; name the systems that derive from it";
        return declarerIsSet && Contains(declarer, Chain(Parent(system), out _))
            ? $"is ordered against its own member '{name}', so the edge orders nothing; order '{name}' itself"
            : null;
    }

    static bool Contains(INamedTypeSymbol set, List<INamedTypeSymbol> chain) =>
        chain.Contains(set, SymbolEqualityComparer.Default);
}
