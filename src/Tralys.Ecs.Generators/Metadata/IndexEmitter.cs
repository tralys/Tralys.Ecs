using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

static class IndexEmitter
{
    static readonly string[] Views = ["UniqueIndex", "MultiIndex", "OrderedIndex"];
    static readonly string[] Factories = ["Unique", "Multi", "Ordered"];

    public static void Keyer(CodeWriter writer, TypeModel model, IndexModel index)
    {
        var present =
            !index.KeyMayBeNull ? null
            : index.PerParent ? "key.Item2 is not null"
            : "key is not null";
        var order = index.Order.Items;
        writer.Line(Source.Hidden);
        writer.Line(Source.Obsolete);
        using (
            writer.Block(
                $"{model.AccessorVisibility} readonly struct __EcsIndex{index.Ordinal} : global::Tralys.Ecs.Generated.IIndexKey<{model.FullName}, {index.KeyType}>"
                    + (
                        order.Length == 0
                            ? ""
                            : $", global::Tralys.Ecs.Generated.IIndexOrder<{index.KeyType}>"
                    )
            )
        )
        {
            writer.Line(
                $"public static bool TryOf(in {model.FullName} v, global::Tralys.Ecs.Entity parent, out {index.KeyType} key) "
                    + (
                        index.TryCall is null
                            ? $"{{ key = {index.KeyExpression}; return {present ?? "true"}; }}"
                            : $"{{ bool found = {index.TryCall}; key = {index.KeyExpression}; return found{(present is null ? "" : " && " + present)}; }}"
                    )
            );
            if (order.Length > 0)
                Compare(writer, index.KeyType, order);
        }
    }

    static void Compare(CodeWriter writer, string keyType, IReadOnlyList<string> order)
    {
        var signature = $"public static int Compare(in {keyType} left, in {keyType} right)";
        if (order.Count == 1)
        {
            writer.Line($"{signature} => {order[0]};");
            return;
        }
        using (writer.Block(signature))
        {
            writer.Line($"int order = {order[0]};");
            for (var i = 1; i < order.Count; i++)
            {
                writer.Line("if (order != 0) return order;");
                writer.Line(i == order.Count - 1 ? $"return {order[i]};" : $"order = {order[i]};");
            }
        }
    }

    public static void Accessors(CodeWriter writer, TypeModel model, string accessor)
    {
        var read = Effects.Declare(Effects.None);
        if (model.IsObsolete)
            writer.Line(Source.Obsolete);
        using (writer.Block($"{model.AccessorVisibility} static class {accessor}"))
        {
            foreach (var index in model.Indexes.Items)
            {
                var view = $"global::Tralys.Ecs.{Views[index.Kind]}<{index.KeyType}>";
                var call =
                    $"global::Tralys.Ecs.Generated.Plumbing.{Views[index.Kind]}Of<{model.FullName}, {index.KeyType}>";
                writer.Line(read);
                writer.Line(
                    $"public static {view} {model.IndexMethod(index)}(this global::Tralys.Ecs.World world) => {call}(world, {index.Ordinal});"
                );
                writer.Line(read);
                writer.Line(
                    $"public static {view} {Symbols.Identifier(index.Name)}(this global::Tralys.Ecs.IndexLookup<{model.FullName}> lookup) => "
                        + $"{call}(global::Tralys.Ecs.Generated.Plumbing.WorldOf(lookup), {index.Ordinal});"
                );
            }
        }
    }

    public static string Declaration(IndexModel index, string owner) =>
        $"new global::Tralys.Ecs.IndexDeclaration((global::Tralys.Ecs.IndexKind){index.Kind}, \"{index.Name}\", "
        + $"[{string.Join(", ", index.Fields.Items.Select(f => "\"" + f + "\""))}], {Source.Quote(index.KeyFrom)}, "
        + $"(global::Tralys.Ecs.ConflictPolicy){index.OnConflict}, {(index.PerParent ? "true" : "false")}, "
        + $"global::Tralys.Ecs.Generated.IndexFactory.{Factories[index.Kind]}<{owner}, {index.KeyType}, {owner}.__EcsIndex{index.Ordinal}>())";
}
