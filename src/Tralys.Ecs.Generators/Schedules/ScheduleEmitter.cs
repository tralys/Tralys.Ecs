using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;
using Tralys.Ecs.Generators.Systems;

namespace Tralys.Ecs.Generators.Schedules;

sealed record PointModel(string Name, string? After, string? Before, bool FinalizesDestroys);

sealed record ScheduleModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string Keyword,
    string TypeName,
    EquatableArray<string> Scopes,
    string DisplayName,
    EquatableArray<string> Sets,
    EquatableArray<PointModel> Points,
    EquatableArray<Problem> Problems
);

/// <summary>Checks that a <c>[Schedule]</c>'s playback points order against its sets or system types, and emits its declaration with
/// the systems in its sets, this compilation's and those referenced assemblies publish.</summary>
static class ScheduleEmitter
{
    public static ScheduleModel? Build(GeneratorAttributeSyntaxContext context)
    {
        if (
            context.TargetSymbol is not INamedTypeSymbol { TypeKind: TypeKind.Class } type
            || context.TargetNode is not (ClassDeclarationSyntax or RecordDeclarationSyntax)
        )
            return null;
        var problems = new List<Problem>();
        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        var (containers, refused) = Symbols.Host(type, location);
        if (refused is { } unextendable)
            problems.Add(unextendable);
        if (Symbols.Taken(type, "Declaration", "schedule") is { } taken)
            problems.Add(
                new Problem(Diagnostics.InvalidDeclaration, location, Symbols.Name(type), taken)
            );
        var sets = new List<string>();
        var listed = new List<INamedTypeSymbol>();
        var points = new List<PointModel>();
        var targets = new List<(string Point, ITypeSymbol Target)>();
        foreach (var attribute in type.GetAttributes())
        {
            if (
                Symbols.IsAttribute(attribute, Symbols.ScheduleSet)
                && attribute.AttributeClass is { TypeArguments.Length: 1 } setAttribute
            )
            {
                var set = setAttribute.TypeArguments[0];
                if (!Symbols.Has(set, Symbols.SystemSet))
                    problems.Add(
                        new Problem(
                            Diagnostics.InvalidSet,
                            location,
                            Symbols.Name(type),
                            Symbols.Name(set)
                        )
                    );
                else if (set is INamedTypeSymbol named)
                    listed.Add(named);
                sets.Add(Symbols.Full(set));
            }
            else if (Symbols.IsAttribute(attribute, Symbols.PlaybackPoint))
            {
                var name = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";
                var after = Symbols.Named<ITypeSymbol?>(attribute, Symbols.Member.After, null);
                var before = Symbols.Named<ITypeSymbol?>(attribute, Symbols.Member.Before, null);
                var finalizes = Symbols.Named(attribute, Symbols.Member.FinalizesDestroys, false);
                var problem =
                    points.Exists(p => p.Name == name) ? "is declared twice"
                    : finalizes && points.Exists(p => p.FinalizesDestroys)
                        ? "finalises destroys, and another point already does"
                    : null;
                if (problem is not null)
                    problems.Add(
                        new Problem(
                            Diagnostics.InvalidPlaybackPoint,
                            location,
                            name,
                            Symbols.Name(type),
                            problem
                        )
                    );
                foreach (var target in new[] { after, before })
                {
                    if (target is not null)
                        targets.Add((name, target));
                }
                points.Add(
                    new PointModel(
                        name,
                        after is null ? null : Symbols.Full(after),
                        before is null ? null : Symbols.Full(before),
                        finalizes
                    )
                );
            }
        }
        foreach (var set in listed)
        {
            var holder = Ordering
                .Chain(Ordering.Parent(set), out _)
                .Find(outer => listed.Contains(outer, SymbolEqualityComparer.Default));
            if (holder is not null)
                problems.Add(
                    new Problem(
                        Diagnostics.InvalidOrdering,
                        location,
                        Symbols.Name(type),
                        $"lists set '{Symbols.Name(set)}' and set '{Symbols.Name(holder)}', which holds it; list one of them, since the sets a schedule lists run apart"
                    )
                );
        }
        foreach (var (point, target) in targets)
        {
            if (
                sets.Contains(Symbols.Full(target))
                || Symbols.DerivesFrom(target, Symbols.SystemBase)
            )
                continue;
            problems.Add(
                new Problem(
                    Diagnostics.InvalidPlaybackPoint,
                    location,
                    point,
                    Symbols.Name(type),
                    $"orders against '{target.Name}', which is neither one of its sets nor a system; name a set of the schedule or a system"
                )
            );
        }
        return new ScheduleModel(
            Symbols.Namespace(type),
            containers,
            type.IsRecord ? "record" : "class",
            Symbols.DeclarationName(type),
            new([.. Symbols.Nesting(type).Select(Symbols.Full)]),
            Symbols.Name(type),
            new([.. sets]),
            new([.. points]),
            new([.. problems])
        );
    }

    public static EquatableArray<SetMember> Referenced(Compilation compilation)
    {
        var members = new List<SetMember>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            foreach (var attribute in assembly.GetAttributes())
            {
                if (
                    !Symbols.IsAttribute(attribute, Symbols.SystemManifest)
                    || attribute.ConstructorArguments.Length != 2
                    || attribute.ConstructorArguments[0].Kind != TypedConstantKind.Array
                    || attribute.ConstructorArguments[1].Kind != TypedConstantKind.Array
                )
                    continue;
                var systems = attribute.ConstructorArguments[0].Values;
                var sets = attribute.ConstructorArguments[1].Values;
                for (var i = 0; i < systems.Length && i < sets.Length; i++)
                {
                    if (
                        systems[i].Value is ITypeSymbol system
                        && sets[i].Value is ITypeSymbol set
                        && Ordering.Chain(set, out _) is { Count: > 0 } chain
                    )
                        members.Add(
                            new SetMember(
                                Symbols.Full(system),
                                Symbols.Name(system),
                                new([.. chain.Select(Symbols.Full)])
                            )
                        );
                }
            }
        }
        return new([.. members]);
    }

    public static void Emit(
        SourceProductionContext context,
        ScheduleModel schedule,
        string? hint,
        IEnumerable<SystemModel> all,
        IEnumerable<SetMember> referenced
    )
    {
        foreach (var problem in schedule.Problems.Items)
            problem.Report(context);
        if (hint is null)
            return;

        var sets = schedule.Sets.Items;
        var order = all.Select(s => s.MemberIn(schedule.Scopes))
            .OfType<SetMember>()
            .Concat(referenced)
            .Where(m => m.Sets.Items.Any(sets.Contains))
            .OrderBy(m => m.DisplayName, StringComparer.Ordinal)
            .Select(m => $"typeof({m.FullName})");
        var writer = new CodeWriter();
        writer.Line(Source.Header);
        if (schedule.Namespace.Length > 0)
            writer.Line($"namespace {schedule.Namespace};");
        writer.Line();
        var scopes = new List<CodeWriter.Scope>();
        foreach (var container in schedule.Containers.Items)
            scopes.Add(writer.Block($"partial {container.Keyword} {container.Name}"));
        using (writer.Block($"partial {schedule.Keyword} {schedule.TypeName}"))
        {
            writer.Line(
                "public static global::Tralys.Ecs.ScheduleDeclaration Declaration { get; } ="
            );
            using (writer.Indented())
            {
                writer.Line("new(");
                using (writer.Indented())
                {
                    writer.Line($"\"{schedule.DisplayName}\",");
                    writer.Line("[" + string.Join(", ", sets.Select(s => $"typeof({s})")) + "],");
                    writer.Line(
                        "["
                            + string.Join(
                                ", ",
                                schedule.Points.Items.Select(p =>
                                    $"new global::Tralys.Ecs.PlaybackPointDeclaration({SymbolDisplay.FormatLiteral(p.Name, quote: true)}, [{Typeof(p.After)}], [{Typeof(p.Before)}]{(p.FinalizesDestroys ? ", finalizesDestroys: true" : "")})"
                                )
                            )
                            + "],"
                    );
                    writer.Line("[" + string.Join(", ", order) + "]");
                }
                writer.Line(");");
            }
        }
        for (var i = scopes.Count - 1; i >= 0; i--)
            scopes[i].Dispose();
        context.AddSource(hint + ".Schedule.g.cs", writer.ToString());
    }

    /// <summary>Reports each system of this compilation that sits in a set one of its schedules lists, but that no declaration can name
    /// to require it.</summary>
    public static void ReportUnnameable(
        SourceProductionContext context,
        IEnumerable<ScheduleModel> schedules,
        IEnumerable<SystemModel> systems
    )
    {
        foreach (var system in systems)
        {
            if (system.Unnameable is not { } unnameable)
                continue;
            var schedule = schedules.FirstOrDefault(s =>
                s.Sets.Items.Any(system.Sets.Items.Contains) && system.MemberIn(s.Scopes) is null
            );
            if (schedule is null)
                continue;
            new Problem(
                Diagnostics.InvalidOrdering,
                unnameable.Location,
                system.DisplayName,
                $"{unnameable.Reason}, so schedule '{schedule.DisplayName}', which lists a set holding it, cannot require it to be added; make it public or internal and not generic, or drop [InSet] and place it with SystemConfig.InSet where it is added"
            ).Report(context);
        }
    }

    static string Typeof(string? type) => type is null ? "" : $"typeof({type})";
}
