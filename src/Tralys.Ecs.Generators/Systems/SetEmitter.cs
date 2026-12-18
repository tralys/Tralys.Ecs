using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Systems;

sealed record HolderModel(ContainerModel Container, string FullName, bool Reachable);

sealed record SetModel(
    string FullName,
    string? Parent,
    EquatableArray<string> After,
    EquatableArray<string> Before,
    string Namespace,
    EquatableArray<HolderModel> Holders,
    bool Nameable,
    EquatableArray<Problem> Problems
)
{
    public string Order =>
        $"new global::Tralys.Ecs.SetOrder(typeof({FullName}), {(Parent is null ? "null" : $"typeof({Parent})")}, [{SystemEmitter.Types(After)}], [{SystemEmitter.Types(Before)}])";
}

static class SetEmitter
{
    const string Member = "__EcsSets";

    public static SetModel? Build(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol { TypeKind: TypeKind.Class } type)
            return null;
        var compilation = context.SemanticModel.Compilation;
        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        var problems = new List<Problem>();
        var parent =
            Ordering.Parent(type) is { } declared && Ordering.IsSet(declared) ? declared : null;
        var named = new List<ITypeSymbol> { type };
        if (parent is not null)
            named.Add(parent);
        var (after, before) = SystemModelBuilder.EdgesThatHold(type, named);
        if (type.TypeParameters.Length > 0 || Symbols.InGenericType(type))
            problems.Add(
                new Problem(
                    Diagnostics.InvalidOrdering,
                    location,
                    Symbols.Name(type),
                    "is generic or sits in a generic type, so its assembly cannot describe it once for every schedule; declare it outside one"
                )
            );
        else if (named.Exists(InFile))
            problems.Add(
                new Problem(
                    Diagnostics.InvalidOrdering,
                    location,
                    Symbols.Name(type),
                    "is file-local or names a file-local set or edge target, which its assembly's generated module cannot name; drop 'file'"
                )
            );
        var nameable = named.TrueForAll(t =>
            compilation.IsSymbolAccessibleWithin(t, compilation.Assembly)
        );
        var holders = new List<HolderModel>();
        if (!nameable)
        {
            var (containers, notPartial) = Symbols.Containers(type);
            if (notPartial is not null)
                problems.Add(
                    new Problem(Diagnostics.NotPartial, location, Symbols.Name(notPartial))
                );
            var path = new List<INamedTypeSymbol>();
            for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
                path.Insert(0, outer);
            for (var i = 0; i < containers.Items.Length; i++)
                holders.Add(
                    new HolderModel(
                        containers.Items[i],
                        Symbols.Full(path[i]),
                        compilation.IsSymbolAccessibleWithin(path[i], compilation.Assembly)
                    )
                );
        }
        return new SetModel(
            Symbols.Full(type),
            parent is null ? null : Symbols.Full(parent),
            after,
            before,
            Symbols.Namespace(type),
            new([.. holders]),
            nameable,
            new([.. problems])
        );
    }

    public static List<string> ModuleOrders(EquatableArray<SetModel> sets)
    {
        var orders = sets.Items.Where(s => s.Nameable).Select(s => s.Order).ToList();
        foreach (var holder in Holders(sets))
        {
            if (holder.Self.Reachable)
                orders.Add($".. {holder.Self.FullName}.{Member}()");
        }
        return orders;
    }

    public static void Emit(SourceProductionContext context, EquatableArray<SetModel> sets)
    {
        foreach (var holder in Holders(sets))
        {
            var writer = new CodeWriter();
            writer.Line(Source.Header);
            if (holder.Namespace.Length > 0)
                writer.Line($"namespace {holder.Namespace};");
            writer.Line();
            var scopes = new List<CodeWriter.Scope>();
            foreach (var container in holder.Path)
                scopes.Add(
                    writer.Block(
                        $"partial {container.Container.Keyword} {container.Container.Name}"
                    )
                );
            writer.Line(Source.Hidden);
            writer.Line($"internal static global::Tralys.Ecs.SetOrder[] {Member}() =>");
            using (writer.Indented())
            {
                writer.Line("[");
                using (writer.Indented())
                {
                    foreach (var order in holder.Orders)
                        writer.Line(order + ",");
                    foreach (var inner in holder.Inner)
                        writer.Line($".. {inner}.{Member}(),");
                }
                writer.Line("];");
            }
            for (var i = scopes.Count - 1; i >= 0; i--)
                scopes[i].Dispose();
            context.AddSource(
                Source.HintName(holder.Self.FullName.Replace("global::", "")) + ".Sets.g.cs",
                writer.ToString()
            );
        }
    }

    sealed class Holder(string @namespace, HolderModel[] path)
    {
        public string Namespace { get; } = @namespace;
        public HolderModel[] Path { get; } = path;
        public HolderModel Self => Path[Path.Length - 1];
        public List<string> Orders { get; } = [];
        public List<string> Inner { get; } = [];
    }

    static List<Holder> Holders(EquatableArray<SetModel> sets)
    {
        var byName = new Dictionary<string, Holder>(StringComparer.Ordinal);
        foreach (var set in sets.Items)
        {
            if (set.Nameable)
                continue;
            var path = set.Holders.Items;
            At(path.Length - 1).Orders.Add(set.Order);
            for (var depth = path.Length - 1; depth > 0 && !path[depth].Reachable; depth--)
            {
                var outer = At(depth - 1);
                if (!outer.Inner.Contains(path[depth].FullName))
                    outer.Inner.Add(path[depth].FullName);
            }

            Holder At(int depth)
            {
                var name = path[depth].FullName;
                if (!byName.TryGetValue(name, out var holder))
                    byName[name] = holder = new Holder(set.Namespace, [.. path.Take(depth + 1)]);
                return holder;
            }
        }
        return [.. byName.Values.OrderBy(h => h.Self.FullName, StringComparer.Ordinal)];
    }

    static bool InFile(ITypeSymbol type)
    {
        for (
            var current = type as INamedTypeSymbol;
            current is not null;
            current = current.ContainingType
        )
        {
            if (current.IsFileLocal)
                return true;
        }
        return false;
    }
}
