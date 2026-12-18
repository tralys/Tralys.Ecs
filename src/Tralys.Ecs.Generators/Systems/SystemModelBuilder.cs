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
    EquatableArray<string> Lookups,
    EquatableArray<Problem> Problems,
    string FullName,
    EquatableArray<string> Sets,
    EquatableArray<string> After,
    EquatableArray<string> Before,
    bool Reachable,
    EquatableArray<string> Published
)
{
    public SetMember? Member =>
        !Sets.Items.IsEmpty && Reachable ? new SetMember(FullName, DisplayName, Sets) : null;
}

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
        for (
            var current = type;
            current is not null && !Symbols.Is(current, Symbols.SystemBase);
            current = current.BaseType
        )
        {
            var own = SymbolEqualityComparer.Default.Equals(current, type);
            foreach (var member in current.GetMembers())
            {
                switch (member)
                {
                    case IFieldSymbol field when IsLookup(field.Type):
                        var (bound, assignable) = LookupMember(field);
                        if (field.IsStatic)
                        {
                            problems.Add(
                                new Problem(
                                    Diagnostics.InvalidDeclaration,
                                    LocationInfo.From(bound.Locations.FirstOrDefault()),
                                    Symbols.Name(type),
                                    $"holds the static lookup '{bound.Name}', which every world running the system would share; make it an instance field"
                                )
                            );
                            break;
                        }
                        if (!own && !Symbols.Has(current, Symbols.System))
                            problems.Add(
                                new Problem(
                                    Diagnostics.UnboundLookupField,
                                    location,
                                    bound.Name,
                                    Symbols.Name(current)
                                )
                            );
                        if (!own)
                            break;
                        if (!assignable)
                            problems.Add(
                                new Problem(
                                    Diagnostics.ReadonlyLookupField,
                                    LocationInfo.From(bound.Locations.FirstOrDefault()),
                                    bound.Name,
                                    Symbols.Name(type)
                                )
                            );
                        else
                            lookups.Add(bound.Name);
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
        var compilation = context.SemanticModel.Compilation;
        var chain = Ordering.Chain(Ordering.Parent(type), out _);
        var sets = chain.Select(Symbols.Full).ToList();
        var published = chain.FindIndex(set =>
            compilation.IsSymbolAccessibleWithin(set, compilation.Assembly)
        );
        var (after, before) = EdgesThatHold(type);
        return new SystemModel(
            Symbols.Namespace(type),
            containers,
            type.IsRecord ? "record" : "class",
            Symbols.DeclarationName(type),
            Source.HintName(Symbols.Name(type)),
            Symbols.Name(type),
            new([.. lookups]),
            new([.. problems]),
            Symbols.Full(type),
            new([.. sets]),
            after,
            before,
            Reachable(type),
            Reachable(type) && Symbols.Visibility(type, "public") == "public" && published >= 0
                ? new([.. sets.Skip(published)])
                : default
        );
    }

    public static (ISymbol Member, bool Assignable) LookupMember(IFieldSymbol field) =>
        field.AssociatedSymbol is IPropertySymbol property
            ? (property, property.SetMethod is { IsInitOnly: false })
            : (field, !field.IsReadOnly);

    public static (EquatableArray<string> After, EquatableArray<string> Before) EdgesThatHold(
        INamedTypeSymbol declarer,
        List<ITypeSymbol>? targets = null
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
            {
                kept.Add(target);
                targets?.Add(edge.Target);
            }
        }
        return (new([.. after]), new([.. before]));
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
