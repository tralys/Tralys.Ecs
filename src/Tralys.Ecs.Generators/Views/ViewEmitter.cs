using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Views;

sealed record ViewPart(
    string Type,
    string Name,
    bool ReadOnly,
    bool Optional,
    bool IsTag,
    bool Mutable
);

sealed record ViewModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string Keyword,
    string DeclarationName,
    string Name,
    string TypeHint,
    EquatableArray<ViewPart> Parts,
    EquatableArray<Problem> Problems
);

static class ViewEmitter
{
    const string Ecs = "global::Tralys.Ecs.";

    public static ViewModel? Build(GeneratorAttributeSyntaxContext context)
    {
        if (
            context.TargetSymbol is not INamedTypeSymbol type
            || context.TargetNode is not TypeDeclarationSyntax syntax
        )
            return null;
        var problems = new List<Problem>();
        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        var (containers, notPartial) = Symbols.Containers(type);
        if (!Symbols.IsPartial(type) || notPartial is not null)
            problems.Add(
                new Problem(Diagnostics.NotPartial, location, Symbols.Name(notPartial ?? type))
            );
        foreach (
            var name in type
                .TypeParameters.Select(p => p.Name)
                .Prepend(type.Name)
                .Where(FixedMembers.Contains)
        )
            problems.Add(
                new Problem(
                    Diagnostics.InvalidDeclaration,
                    location,
                    Symbols.Name(type),
                    $"takes the name '{name}', which a member of every view has; rename it"
                )
            );
        var taken = new Dictionary<string, string>
        {
            [type.Name] = "which is the view's own name and no member may share; rename the view",
        };
        foreach (var parameter in type.TypeParameters)
            taken[parameter.Name] =
                "which names a type parameter of the view; rename the type parameter";
        foreach (var member in FixedMembers)
            taken[member] =
                "which every view declares; rename the type or leave it out of the view";
        var parts = new List<ViewPart>();
        foreach (var attribute in type.GetAttributes())
        {
            if (
                !Symbols.IsAttribute(attribute, Symbols.Part)
                || attribute.AttributeClass is not { TypeArguments.Length: 1 } partAttribute
            )
                continue;
            var part = partAttribute.TypeArguments[0];
            if (Symbols.Facts(part) is not { } facts)
                continue;
            var viewPart = new ViewPart(
                Symbols.Full(part),
                part.Name,
                Symbols.Named(attribute, Symbols.Member.ReadOnly, false),
                Symbols.Named(attribute, Symbols.Member.Optional, false),
                facts.IsTag,
                !facts.IsTag && !facts.IsReplaceOnly
            );
            var names = Members(viewPart).Select(m => m.Name).ToList();
            if (names.Find(taken.ContainsKey) is { } clash)
            {
                problems.Add(
                    new Problem(
                        Diagnostics.RepeatedViewPart,
                        LocationInfo.From(
                            attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                        ) ?? location,
                        Symbols.Name(part),
                        Symbols.Name(type),
                        clash,
                        taken[clash]
                    )
                );
                continue;
            }
            foreach (var name in names)
                taken[name] =
                    $"which part '{Symbols.Name(part)}' emits too; split the parts across two views";
            parts.Add(viewPart);
        }
        return new ViewModel(
            Symbols.Namespace(type),
            containers,
            Symbols.Keyword(syntax),
            Symbols.DeclarationName(type),
            type.Name,
            Source.HintName(Symbols.Name(type)),
            new([.. parts]),
            new([.. problems])
        );
    }

    static readonly string[] FixedMembers = ["__entity", "Entity", "IsLive", "TryFrom"];

    public static string Emit(ViewModel model)
    {
        var writer = new CodeWriter();
        writer.Line(Source.Header);
        if (model.Namespace.Length > 0)
            writer.Line($"namespace {model.Namespace};");
        writer.Line();
        var scopes = new List<CodeWriter.Scope>();
        foreach (var container in model.Containers.Items)
            scopes.Add(writer.Block($"partial {container.Keyword} {container.Name}"));

        var self = model.DeclarationName;
        using (writer.Block($"{Symbols.Partial(model.Keyword)} {self} : {Ecs}IEntityView<{self}>"))
        {
            writer.Line($"readonly {Ecs}WorldEntity __entity;");
            writer.Line();
            writer.Line(
                $"{Symbols.Identifier(model.Name)}({Ecs}WorldEntity entity) => __entity = entity;"
            );
            writer.Line();
            writer.Line(
                $"public readonly {Ecs}WorldEntity Entity {{ {ReadEffect} get => __entity; }}"
            );
            writer.Line();
            writer.Line($"public readonly bool IsLive {{ {ReadEffect} get => __entity.IsLive; }}");
            writer.Line();
            writer.Line(ReadEffect);
            using (
                writer.Block(
                    $"public static bool TryFrom({Ecs}WorldEntity entity, out {self} view)"
                )
            )
            {
                var checks = model
                    .Parts.Items.Where(p => !p.Optional)
                    .Select(p => $" && entity.Has<{p.Type}>()");
                using (
                    writer.Block(
                        $"if (entity.State is not {Ecs}LifecycleState.Dead{string.Concat(checks)})"
                    )
                )
                {
                    writer.Line($"view = new {self}(entity);");
                    writer.Line("return true;");
                }
                writer.Line("view = default;");
                writer.Line("return false;");
            }
            foreach (var part in model.Parts.Items)
            {
                foreach (var (_, lines) in Members(part))
                {
                    writer.Line();
                    foreach (var line in lines)
                        writer.Line(line);
                }
            }
        }

        for (var i = scopes.Count - 1; i >= 0; i--)
            scopes[i].Dispose();
        return writer.ToString();
    }

    // Each must equal the effect of the member the view forwards to.
    static readonly string ReadEffect = Effects.Declare(Effects.None);

    static readonly string StructuralEffect = Effects.Declare(
        Effects.Structural | Effects.MovesEntities | Effects.Mutates
    );

    static readonly string WriteEffect = Effects.Declare(Effects.Mutates);

    static string Writes(ViewPart part) => $"[global::Tralys.Ecs.Writes(typeof({part.Type}))]";

    const string CallerInfo =
        "[global::System.Runtime.CompilerServices.CallerFilePath] string file = \"\", "
        + "[global::System.Runtime.CompilerServices.CallerLineNumber] int line = 0";

    static IEnumerable<(string Name, string[] Lines)> Members(ViewPart part)
    {
        var name = part.Name;
        var type = part.Type;
        var property = Symbols.Identifier(name);
        if (part.IsTag)
        {
            if (!part.Optional)
                yield break;
            yield return (
                name,
                [
                    $"public readonly bool {property} {{ {ReadEffect} get => __entity.Has<{type}>(); }}",
                ]
            );
            if (part.ReadOnly)
                yield break;
            yield return (
                $"Add{name}",
                [
                    StructuralEffect,
                    Writes(part),
                    $"public readonly void Add{name}({CallerInfo}) => __entity.Add<{type}>(file: file, line: line);",
                ]
            );
            yield return (
                $"Remove{name}",
                [
                    StructuralEffect,
                    Writes(part),
                    $"public readonly bool Remove{name}({CallerInfo}) => __entity.Remove<{type}>(file: file, line: line);",
                ]
            );
            yield break;
        }

        yield return (
            $"TryGet{name}",
            [
                ReadEffect,
                $"public readonly bool TryGet{name}(out {type} value) => __entity.TryGet<{type}>(out value);",
            ]
        );
        if (part.Optional)
        {
            yield return (
                name,
                [
                    $"public readonly {type}? {property} {{ {ReadEffect} get => TryGet{name}(out var value) ? value : null; }}",
                ]
            );
            if (part.ReadOnly)
                yield break;
            yield return (
                $"SetOrRemove{name}",
                [
                    StructuralEffect,
                    Writes(part),
                    $"public readonly void SetOrRemove{name}(in {type}? value, {CallerInfo}) => __entity.SetOrRemove(value, file: file, line: line);",
                ]
            );
            yield break;
        }
        yield return (
            name,
            [
                $"public readonly ref readonly {type} {property} {{ {ReadEffect} get => ref __entity.Get<{type}>(); }}",
            ]
        );
        if (part.ReadOnly)
            yield break;
        yield return (
            $"Replace{name}",
            [
                WriteEffect,
                Writes(part),
                $"public readonly void Replace{name}(in {type} value, {CallerInfo}) => __entity.Replace(value, file: file, line: line);",
            ]
        );
        if (!part.Mutable)
            yield break;
        yield return (
            $"Edit{name}",
            [
                WriteEffect,
                Writes(part),
                $"public readonly {Ecs}ComponentEdit<{type}> Edit{name}() => __entity.Edit<{type}>();",
            ]
        );
    }
}
