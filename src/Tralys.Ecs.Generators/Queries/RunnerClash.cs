using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Queries;

/// <summary>Finds a run method a query generates that its type already declares, or that another of its queries generates too.</summary>
sealed class RunnerClash(Compilation compilation)
{
    sealed record Runner(string Name, int Arity, List<(bool ByRef, ITypeSymbol Type)> Parameters);

    readonly INamedTypeSymbol? world = compilation.GetTypeByMetadataName(Symbols.World);
    readonly INamedTypeSymbol? entity = compilation.GetTypeByMetadataName(Symbols.Entity);
    readonly INamedTypeSymbol? span = compilation.GetTypeByMetadataName("System.ReadOnlySpan`1");

    /// <summary>Why one of <paramref name="query"/>'s run methods cannot be added to its type, or null when all can.</summary>
    public string? Find(IMethodSymbol query)
    {
        var host = query.ContainingType;
        var others = host.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(m => m.Name != query.Name && MayShareARunName(m, query) && IsQuery(m))
            .SelectMany(m => Runners(m).Select(runner => (Query: m, Runner: runner)))
            .ToList();
        foreach (var runner in Runners(query))
        {
            if (host.Name == runner.Name || host.TypeParameters.Any(p => p.Name == runner.Name))
                return $"it generates '{runner.Name}', a name its type takes; rename the query or the type";
            if (host.GetMembers(runner.Name).Any(member => Clashes(runner, member)))
                return $"it generates '{runner.Name}', which its type declares too; rename the query or the member";
            if (others.Find(other => Same(runner, other.Runner)).Query is { } other)
                return $"it generates '{runner.Name}' with the parameters query '{other.Name}' generates one with too; rename one of them";
        }
        return null;
    }

    static bool MayShareARunName(IMethodSymbol left, IMethodSymbol right) =>
        left.Name.StartsWith(right.Name, StringComparison.Ordinal)
        || right.Name.StartsWith(left.Name, StringComparison.Ordinal);

    static bool IsQuery(IMethodSymbol method) =>
        Symbols.Has(method, Symbols.Query) || Symbols.Has(method, Symbols.Collect);

    List<Runner> Runners(IMethodSymbol query)
    {
        if (world is null || entity is null || span is null)
            return [];
        var args = query
            .Parameters.Where(p => Symbols.Has(p, Symbols.Arg))
            .Select(p => (p.RefKind != RefKind.None, p.Type))
            .ToList();
        Runner Make(string suffix, int arity, params ITypeSymbol[] scope) =>
            new("Run" + query.Name + suffix, arity, [.. scope.Select(t => (false, t)), .. args]);

        var runners = new List<Runner> { Make("", 0, world) };
        if (Symbols.Attribute(query, Symbols.Query) is not { } attribute)
            return runners;
        runners.Add(Make("For", 0, world, entity));
        runners.Add(Make("For", 0, world, span.Construct(entity)));
        runners.Add(Make("ForSubtree", 0, world, entity));
        runners.Add(Make("ChildrenOf", 0, world, entity));
        if (!Symbols.Named(attribute, Symbols.Member.DepthOrdered, false))
            runners.Add(Make("TargetsOf", 1, world, entity));
        return runners;
    }

    bool Clashes(Runner runner, ISymbol member) =>
        member is not IMethodSymbol method
        || Same(
            runner,
            new Runner(
                method.Name,
                method.Arity,
                [.. method.Parameters.Select(p => (p.RefKind != RefKind.None, p.Type))]
            )
        );

    // Signatures differ neither by which kind of ref a parameter is nor by tuple names, dynamic or nullable annotations.
    bool Same(Runner left, Runner right) =>
        left.Name == right.Name
        && left.Arity == right.Arity
        && left.Parameters.Count == right.Parameters.Count
        && left.Parameters.Zip(right.Parameters, (l, r) => (Left: l, Right: r))
            .All(pair =>
                pair.Left.ByRef == pair.Right.ByRef
                && compilation.ClassifyCommonConversion(pair.Left.Type, pair.Right.Type).IsIdentity
            );
}
