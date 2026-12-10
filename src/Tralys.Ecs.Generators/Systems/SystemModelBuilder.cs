using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Systems;

sealed record SystemModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string Keyword,
    string TypeName,
    string TypeHint,
    string DisplayName,
    bool Parallel,
    EquatableArray<string> Lookups,
    EquatableArray<Problem> Problems,
    string FullName,
    EquatableArray<SetModel> Sets,
    EquatableArray<string> After,
    EquatableArray<string> Before,
    bool Reachable,
    bool Public
)
{
    public SetMember? Member =>
        !Sets.Items.IsEmpty && Reachable
            ? new SetMember(FullName, DisplayName, new([.. Sets.Items.Select(s => s.Set)]))
            : null;
}

/// <summary>A set a system sits in, directly or through the sets that hold its own, with the edges it declares that can hold.</summary>
sealed record SetModel(string Set, EquatableArray<string> After, EquatableArray<string> Before);

/// <summary>A system and its set, then each set that holds the one before.</summary>
sealed record SetMember(string FullName, string DisplayName, EquatableArray<string> Sets)
{
    public string Set => Sets.Items[0];
}

static class SystemModelBuilder
{
    public static SystemModel? Build(GeneratorAttributeSyntaxContext context)
    {
        if (
            context.TargetSymbol is not INamedTypeSymbol type
            || context.TargetNode is not ClassDeclarationSyntax
        )
            return null;
        var problems = new List<Problem>();
        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        var (containers, notPartial) = Symbols.Containers(type);
        if (!Symbols.IsPartial(type) || notPartial is not null)
            problems.Add(
                new Problem(Diagnostics.NotPartial, location, Symbols.Name(notPartial ?? type))
            );
        if (!Symbols.DerivesFrom(type, Symbols.SystemBase))
            problems.Add(
                new Problem(Diagnostics.SystemNotSystemBase, location, Symbols.Name(type))
            );

        var lookups = new List<string>();
        var parallel = false;
        for (
            var current = type;
            current is not null && !Symbols.Is(current, Symbols.SystemBase);
            current = current.BaseType
        )
        {
            parallel |= RunsParallelHostQuery(current, context.SemanticModel);
            var own = SymbolEqualityComparer.Default.Equals(current, type);
            foreach (var member in current.GetMembers())
            {
                switch (member)
                {
                    case IFieldSymbol field when IsLookup(field.Type):
                        if (field.IsStatic)
                        {
                            problems.Add(
                                new Problem(
                                    Diagnostics.InvalidDeclaration,
                                    LocationInfo.From(field.Locations.FirstOrDefault()),
                                    Symbols.Name(type),
                                    $"holds the static lookup '{field.Name}', which every world running the system would share; make it an instance field"
                                )
                            );
                            break;
                        }
                        if (!own && !Symbols.Has(current, Symbols.System))
                            problems.Add(
                                new Problem(
                                    Diagnostics.UnboundLookupField,
                                    location,
                                    field.Name,
                                    Symbols.Name(current)
                                )
                            );
                        if (!own)
                            break;
                        if (field.IsReadOnly)
                            problems.Add(
                                new Problem(
                                    Diagnostics.ReadonlyLookupField,
                                    LocationInfo.From(field.Locations.FirstOrDefault()),
                                    field.Name,
                                    Symbols.Name(type)
                                )
                            );
                        else
                            lookups.Add(field.Name);
                        break;
                    case IMethodSymbol method when QueryAttribute(method) is { } query:
                        parallel |= IsParallel(query);
                        break;
                }
            }
        }

        if (Ordering.Parent(type) is { } declared && !Ordering.IsSet(declared))
            problems.Add(
                new Problem(
                    Diagnostics.InvalidSet,
                    location,
                    Symbols.Name(type),
                    Symbols.Name(declared)
                )
            );
        var sets = new List<SetModel>();
        foreach (var set in Ordering.Chain(Ordering.Parent(type), out _))
        {
            var (setAfter, setBefore) = EdgesThatHold(set);
            sets.Add(new SetModel(Symbols.Full(set), setAfter, setBefore));
        }
        var (after, before) = EdgesThatHold(type);
        return new SystemModel(
            Symbols.Namespace(type),
            containers,
            type.IsRecord ? "record" : "class",
            Symbols.DeclarationName(type),
            Source.HintName(Symbols.Name(type)),
            Symbols.Name(type),
            parallel,
            new([.. lookups]),
            new([.. problems]),
            Symbols.Full(type),
            new([.. sets]),
            after,
            before,
            Reachable(type),
            Reachable(type) && Symbols.Visibility(type, "public") == "public"
        );
    }

    static (EquatableArray<string> After, EquatableArray<string> Before) EdgesThatHold(
        INamedTypeSymbol declarer
    )
    {
        var edges = Ordering.Edges(declarer);
        var after = new List<string>();
        var before = new List<string>();
        foreach (var edge in edges)
        {
            var target = Symbols.Full(edge.Target);
            var kept = edge.After ? after : before;
            if (Ordering.Problem(declarer, edge, edges) is null && !kept.Contains(target))
                kept.Add(target);
        }
        return (new([.. after]), new([.. before]));
    }

    static readonly string[] RunScopes = ["ForSubtree", "ChildrenOf", "TargetsOf", "For", ""];

    static (AttributeData Attribute, bool Collect)? QueryAttribute(IMethodSymbol method)
    {
        foreach (var attribute in method.GetAttributes())
        {
            if (Symbols.IsAttribute(attribute, Symbols.Query))
                return (attribute, false);
            if (Symbols.IsAttribute(attribute, Symbols.Collect))
                return (attribute, true);
        }
        return null;
    }

    static bool IsParallel((AttributeData Attribute, bool Collect) query) =>
        !query.Collect && Symbols.Named(query.Attribute, "Parallel", false);

    static bool RunsParallelHostQuery(INamedTypeSymbol type, SemanticModel model)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax();
            var semantic =
                node.SyntaxTree == model.SyntaxTree
                    ? model
                    : model.Compilation.GetSemanticModel(node.SyntaxTree);
            foreach (
                var invocation in node.DescendantNodes(n =>
                        n == node || n is not TypeDeclarationSyntax
                    )
                    .OfType<InvocationExpressionSyntax>()
            )
            {
                if (
                    semantic.GetSymbolInfo(invocation).Symbol is null
                    && HostRun(invocation, semantic, type) is { } query
                    && IsParallel(query)
                )
                    return true;
            }
        }
        return false;
    }

    // A generated run such as Host.RunMoveChildrenOf(world, e) is unbound here, so its query is found by name.
    static (AttributeData Attribute, bool Collect)? HostRun(
        InvocationExpressionSyntax invocation,
        SemanticModel semantic,
        INamedTypeSymbol self
    )
    {
        var (receiver, called) = invocation.Expression switch
        {
            SimpleNameSyntax simple => (self, simple),
            MemberAccessExpressionSyntax access => (
                semantic.GetSymbolInfo(access.Expression).Symbol as ITypeSymbol
                    ?? semantic.GetTypeInfo(access.Expression).Type,
                access.Name
            ),
            _ => (null, null),
        };
        if (receiver is not INamedTypeSymbol host || called is null)
            return null;
        var name = called.Identifier.ValueText;
        if (!name.StartsWith("Run", StringComparison.Ordinal))
            return null;
        for (INamedTypeSymbol? own = self; own is not null; own = own.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(own, host))
                return null;
        }
        foreach (var scope in RunScopes)
        {
            if (
                name.Length <= "Run".Length + scope.Length
                || !name.EndsWith(scope, StringComparison.Ordinal)
            )
                continue;
            var method = name.Substring("Run".Length, name.Length - "Run".Length - scope.Length);
            for (INamedTypeSymbol? type = host; type is not null; type = type.BaseType)
            {
                foreach (var candidate in type.GetMembers(method).OfType<IMethodSymbol>())
                {
                    if (QueryAttribute(candidate) is { } query)
                        return query;
                }
            }
        }
        return null;
    }

    static bool Reachable(INamedTypeSymbol type)
    {
        for (
            INamedTypeSymbol? current = type;
            current is not null;
            current = current.ContainingType
        )
        {
            if (
                current.DeclaredAccessibility
                is not (
                    Accessibility.Public
                    or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal
                )
            )
                return false;
        }
        return type.TypeParameters.Length == 0 && !Symbols.InGenericType(type) && !type.IsAbstract;
    }

    static bool IsLookup(ITypeSymbol type) =>
        Symbols.Is(type, Symbols.Lookup)
        || Symbols.Is(type, Symbols.IndexLookup)
        || Symbols.Is(type, Symbols.RefLookup)
        || Symbols.Is(type, Symbols.ViewLookup);
}
