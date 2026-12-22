using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Systems;

sealed record SystemModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string Keyword,
    string TypeName,
    string DisplayName,
    EquatableArray<string> Lookups,
    EquatableArray<Problem> Problems,
    string FullName,
    EquatableArray<string> Sets,
    EquatableArray<string> After,
    EquatableArray<string> Before,
    bool Runs,
    EquatableArray<string> Published,
    Unnameable? Unnameable
)
{
    /// <summary>The system as a member of its sets, named from inside <paramref name="scopes"/>; null when nothing there can name it, or it
    /// cannot run.</summary>
    public SetMember? MemberIn(EquatableArray<string> scopes) =>
        Runs
        && !Sets.Items.IsEmpty
        && (Unnameable is null || (Unnameable.Within is { } type && scopes.Items.Contains(type)))
            ? new SetMember(FullName, DisplayName, Sets)
            : null;
}

/// <summary>Why only code inside the type <paramref name="Within"/>, or none when it is null, can name a system, and where the system is
/// declared.</summary>
sealed record Unnameable(string Reason, string? Within, LocationInfo? Location);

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
        var (containers, refused) = Symbols.Host(type, location);
        if (refused is { } unextendable)
            problems.Add(unextendable);
        if (Symbols.Taken(type, "Descriptor", "system") is { } taken)
            problems.Add(
                new Problem(Diagnostics.InvalidDeclaration, location, Symbols.Name(type), taken)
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
                    case IFieldSymbol field when Lookups.IsField(field):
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
                        if (
                            !own
                            && !Lookups.IsClosed(bound)
                            && !Symbols.Has(current, Symbols.System)
                        )
                            problems.Add(
                                new Problem(
                                    Diagnostics.UnboundLookupField,
                                    location,
                                    bound.Name,
                                    Symbols.Name(current),
                                    UnmarkedSystem(current)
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
                            lookups.Add(Lookups.Access(bound));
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
        var runs = !type.IsAbstract && !Symbols.IsInFile(type);
        var unnameable = runs ? Unnameable(type, location) : null;
        return new SystemModel(
            Symbols.Namespace(type),
            containers,
            type.IsRecord ? "record" : "class",
            Symbols.DeclarationName(type),
            Symbols.Name(type),
            new([.. lookups]),
            new([.. problems]),
            Symbols.Full(type),
            new([.. sets]),
            after,
            before,
            runs,
            runs
            && unnameable is null
            && Symbols.Visibility(type, "public") == "public"
            && published >= 0
                ? new([.. sets.Skip(published)])
                : default,
            unnameable
        );
    }

    public static string UnmarkedSystem(INamedTypeSymbol type) =>
        $"'{Symbols.Name(type)}' is not marked [System]; mark it [System]";

    static (ISymbol Member, bool Assignable) LookupMember(IFieldSymbol field) =>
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

    static Unnameable? Unnameable(INamedTypeSymbol type, LocationInfo? location)
    {
        if (type.TypeParameters.Length > 0 || Symbols.InGenericType(type))
            return new("is generic or sits in a generic type", null, location);
        var hidden = Symbols
            .Nesting(type)
            .LastOrDefault(t =>
                t.DeclaredAccessibility
                    is not (
                        Accessibility.Public
                        or Accessibility.Internal
                        or Accessibility.ProtectedOrInternal
                    )
            );
        return hidden is null
            ? null
            : new(
                "is not public or internal, or sits in a type that is not",
                hidden.ContainingType is { } outer ? Symbols.Full(outer) : null,
                location
            );
    }
}
