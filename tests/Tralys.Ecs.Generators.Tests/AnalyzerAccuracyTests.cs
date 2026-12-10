using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class AnalyzerAccuracyTests
{
    const string Prelude = """
        using System.Runtime.CompilerServices;
        using Tralys.Ecs;
        namespace App;
        [Component] public partial struct Score { public int Value; }
        [Component] public partial struct Holder { public Entity Child; }

        """;

    [Test]
    public async Task A_placeholder_in_a_recorded_payload_is_not_an_escape()
    {
        var ids = await Analyze(
            new PlaceholderEscapeAnalyzer(),
            """
            public sealed partial class Adoptions
            {
                [Query(Parallel = true)]
                static void Adopt(Entity entity, in Score score, Commands commands)
                {
                    var child = commands.Create();
                    commands.Set(entity, new Holder { Child = child });
                }
            }
            """
        );

        await Assert.That(ids).DoesNotContain("TECS0011");
    }

    [Test]
    public async Task A_placeholder_held_in_a_field_of_a_struct_local_escapes_only_through_that_field()
    {
        var ids = await Analyze(
            new PlaceholderEscapeAnalyzer(),
            """
            public struct Made { public Entity Child; public int Count; }
            public struct Spawner : IChunkKernel
            {
                public static Entity Last;
                public static int Total;

                public void Execute(ref ChunkView chunk)
                {
                    var commands = chunk.Commands;
                    var kept = default(Made);
                    kept.Child = commands.Create();
                    kept.Count++;
                    Total = kept.Count;
                    var lost = default(Made);
                    lost.Child = commands.Create();
                    Last = lost.Child;
                }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0011"]);
    }

    [Test]
    public async Task A_scope_held_in_a_field_of_a_struct_local_or_parameter_must_be_disposed_through_that_field()
    {
        var ids = await Analyze(
            new UndisposedScopeAnalyzer(),
            """
            public ref struct Guard { public UntrackedScope Scope; public int Depth; }
            public static class Uses
            {
                public static void Lost(World world)
                {
                    var guard = default(Guard);
                    guard.Scope = world.Untracked();
                    guard.Depth++;
                }

                public static void Kept(World world)
                {
                    var guard = default(Guard);
                    guard.Scope = world.Untracked();
                    guard.Depth++;
                    guard.Scope.Dispose();
                }

                public static void Copied(World world, Guard guard)
                {
                    guard.Scope = world.Untracked();
                    guard.Depth++;
                }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0032", "TECS0032"]);
    }

    [Test]
    public async Task A_placeholder_escaping_through_a_copy_or_a_conversion_is_reported_once_where_it_leaves()
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Accuracy",
            Prelude
                + """
                public struct Spawner : IChunkKernel
                {
                    public static Entity Last;
                    public static Entity? Maybe;

                    public void Execute(ref ChunkView chunk)
                    {
                        var commands = chunk.Commands;
                        var made = commands.Create();
                        var copy = made;
                        Last = copy;
                        var lifted = commands.Create();
                        Maybe = lifted;
                    }
                }
                """,
            [],
            new PlaceholderEscapeAnalyzer()
        );

        await Assert
            .That(
                diagnostics.Select(d =>
                    d.Location.SourceTree?.GetText().ToString(d.Location.SourceSpan) ?? ""
                )
            )
            .IsEquivalentTo(["Last = copy", "Maybe = lifted"]);
    }

    [Test]
    public async Task A_ref_taken_again_after_a_structural_change_is_not_flagged()
    {
        var ids = await Analyze(
            new RefAcrossStructuralCallAnalyzer(),
            """
            public static class Uses
            {
                public static int Retake(World world, Entity entity)
                {
                    ref readonly var score = ref world.Get<Score>(entity);
                    world.Set(entity, new Holder());
                    score = ref world.Get<Score>(entity);
                    return score.Value;
                }
            }
            """
        );

        await Assert.That(ids).DoesNotContain("TECS0019");
    }

    [Test]
    public async Task A_ref_held_across_a_helper_handed_the_world_is_flagged_and_one_across_a_helper_handed_only_what_cannot_move_storage_is_not()
    {
        var stale = await Stale(
            """
            public static class Uses
            {
                static void Hold(World world, Entity entity) => world.Set(entity, new Holder());

                static int Twice(int value) => value * 2;

                static int Count(WorldReader reader, EntityReader entity) =>
                    reader.Has<Score>(entity) && entity.Has<Score>() ? 1 : 0;

                static void Nudge(ComponentEdit<Score> score) => score.Value.Value++;

                public static int Moved(World world, Entity entity)
                {
                    ref readonly var held = ref world.Get<Score>(entity);
                    Hold(world, entity);
                    return held.Value;
                }

                public static int Kept(World world, Entity entity)
                {
                    ref readonly var kept = ref world.Get<Score>(entity);
                    var doubled = Twice(kept.Value);
                    return kept.Value + doubled;
                }

                public static int Read(World world, Entity entity)
                {
                    ref readonly var read = ref world.Get<Score>(entity);
                    var count = Count(world.Reader, new EntityReader(world.Reader, entity));
                    return read.Value + count;
                }

                public static int Edited(World world, Entity entity)
                {
                    using var edit = world.Edit<Score>(entity);
                    Nudge(edit);
                    return edit.Value.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["held"]);
    }

    [Test]
    public async Task A_ref_held_across_a_property_of_a_world_holder_is_kept_and_one_across_its_method_is_not()
    {
        var stale = await Stale(
            """
            public sealed class Clock(World world)
            {
                public int Now => world.EntityCount;

                public void Spawn() => world.Create();
            }

            public static class Uses
            {
                public static int Kept(World world, Entity entity, Clock clock)
                {
                    ref readonly var kept = ref world.Get<Score>(entity);
                    var now = clock.Now;
                    return kept.Value + now;
                }

                public static int Moved(World world, Entity entity, Clock clock)
                {
                    ref readonly var held = ref world.Get<Score>(entity);
                    clock.Spawn();
                    return held.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["held"]);
    }

    [Test]
    public async Task A_rows_move_invalidates_a_row_borrow_but_not_a_component_borrow()
    {
        var stale = await Stale(
            """
            [Rows] public partial struct Badge { [RowKey] public int Kind; }
            public static class Uses
            {
                public static int Kept(World world, Entity entity)
                {
                    ref readonly var score = ref world.Get<Score>(entity);
                    world.BadgeRows(entity).Set(new Badge { Kind = 1 });
                    return score.Value;
                }

                public static bool Moved(World world, Entity entity)
                {
                    var badges = world.BadgeRows(entity);
                    var found = badges.Find(1);
                    badges.Set(new Badge { Kind = 2 });
                    return found.HasValue;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["found"]);
    }

    [Test]
    public async Task A_ref_from_a_view_property_used_after_a_structural_change_is_flagged()
    {
        var ids = await Analyze(
            new RefAcrossStructuralCallAnalyzer(),
            """
            [View, Part<Score>] public readonly partial struct Scored;
            public static class Uses
            {
                public static int Stale(World world, Entity entity)
                {
                    if (!new WorldEntity(world, entity).TryAs<Scored>(out var view))
                        return 0;
                    ref readonly var score = ref view.Score;
                    world.Set(entity, new Holder());
                    return score.Value;
                }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0019"]);
    }

    [Test]
    public async Task An_edit_disposed_by_using_after_a_structural_change_is_flagged()
    {
        var ids = await Analyze(
            new RefAcrossStructuralCallAnalyzer(),
            """
            [Component] public partial struct Mana { public int Value; }
            public static class Uses
            {
                public static void Stale(World world, Entity entity)
                {
                    using var edit = world.Edit<Mana>(entity);
                    edit.Value.Value = 1;
                    world.Set(entity, new Holder());
                }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0019"]);
    }

    [Test]
    public async Task Reads_kernels_lookups_and_absent_callbacks_leave_a_borrow_valid()
    {
        var stale = await Stale(
            """
            public readonly struct Unit(WorldEntity entity)
            {
                public ref readonly Score Score => ref entity.Get<Score>();
            }

            public struct Tagger : IChunkKernel
            {
                public World World;
                public Entity Target;

                public void Execute(ref ChunkView chunk)
                {
                    ref readonly var tagged = ref World.Get<Score>(Target);
                    World.Set(Target, new Holder());
                    _ = tagged.Value;
                }
            }

            public static class Uses
            {
                public static int Summed(World world, Entity entity, System.Collections.Generic.IReadOnlyList<int> values)
                {
                    ref readonly var summed = ref world.Get<Score>(entity);
                    var total = 0;
                    for (var i = 0; i < values.Count; i++)
                        total += values[i];
                    return total + summed.Value;
                }

                public static int Paired(Unit first, Unit second)
                {
                    ref readonly var mine = ref first.Score;
                    ref readonly var theirs = ref second.Score;
                    return mine.Value + theirs.Value;
                }

                static int Peek(Lookup<Score> scores, Entity entity) => scores.Get(entity).Value;

                public static int Looked(World world, Entity entity, Entity other)
                {
                    ref readonly var looked = ref world.Get<Score>(entity);
                    var peeked = Peek(new Lookup<Score>(world), other);
                    return looked.Value + peeked;
                }

                static int Twice(int value, System.Func<int, int> map = null) => map is null ? value * 2 : map(value);

                public static int Defaulted(World world, Entity entity)
                {
                    ref readonly var defaulted = ref world.Get<Score>(entity);
                    return defaulted.Value + Twice(defaulted.Value) + Twice(defaulted.Value, null);
                }
            }
            """
        );

        await Assert.That(stale).IsEmpty();
    }

    [Test]
    public async Task A_move_reached_through_a_finally_a_conditional_ref_a_pattern_an_alias_or_a_deconstruction_is_flagged()
    {
        var stale = await Stale(
            """
            [Tag] public partial struct Marked;
            [Rows] public partial struct Badge { [RowKey] public int Kind; }

            public sealed class Clock(World world)
            {
                public int Value
                {
                    get => 0;
                    set => world.Create();
                }
            }

            public static class Uses
            {
                public static int Finally(World world, Entity entity)
                {
                    ref readonly var guarded = ref world.Get<Score>(entity);
                    try { _ = guarded.Value; }
                    finally { world.Set(entity, new Holder()); }
                    return guarded.Value;
                }

                public static int Batched(World world, Entity entity, Entity other)
                {
                    ref readonly var batched = ref world.Get<Score>(entity);
                    using (var batch = world.Batch(other))
                        batch.Add<Marked>();
                    return batched.Value;
                }

                public static int Picked(World world, Entity a, Entity b, bool first)
                {
                    ref readonly var picked = ref (first ? ref world.Get<Score>(a) : ref world.Get<Score>(b));
                    world.Set(a, new Holder());
                    return picked.Value;
                }

                public static int Matched(World world, Entity entity)
                {
                    var badges = world.BadgeRows(entity);
                    if (badges.Find(1) is { HasValue: true } found)
                    {
                        badges.Set(new Badge { Kind = 2 });
                        return found.Value.Kind;
                    }
                    return 0;
                }

                public static int Aliased(World world, Entity entity)
                {
                    var alias = world;
                    ref readonly var aliased = ref world.Get<Score>(entity);
                    alias.Set(entity, new Holder());
                    return aliased.Value;
                }

                public static int Shared(World left, World right, Entity entity)
                {
                    ref readonly var shared = ref left.Get<Score>(entity);
                    right.Set(entity, new Holder());
                    return shared.Value;
                }

                public static int Deconstructed(World world, Entity entity, Clock clock)
                {
                    ref readonly var deconstructed = ref world.Get<Score>(entity);
                    (clock.Value, _) = (1, 2);
                    return deconstructed.Value;
                }
            }
            """
        );

        await Assert
            .That(stale)
            .IsEquivalentTo([
                "guarded",
                "batched",
                "picked",
                "found",
                "aliased",
                "shared",
                "deconstructed",
            ]);
    }

    [Test]
    public async Task A_world_holder_from_a_referenced_assembly_is_seen_through_its_private_fields()
    {
        var library = GeneratorHarness.Compile(
            "ClockLib",
            """
            using Tralys.Ecs;
            namespace Lib;
            public sealed class Clock
            {
                World world;
                public void Bind(World bound) => world = bound;
                public void Spawn() => world.Create();
            }
            """,
            []
        );
        using var image = new MemoryStream();
        await Assert.That(library.Emit(image).Success).IsTrue();

        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Accuracy",
            Prelude
                + """
                public static class Uses
                {
                    public static int Moved(World world, Entity entity, Lib.Clock clock)
                    {
                        ref readonly var held = ref world.Get<Score>(entity);
                        clock.Spawn();
                        return held.Value;
                    }
                }
                """,
            [MetadataReference.CreateFromImage(image.ToArray())],
            new RefAcrossStructuralCallAnalyzer()
        );

        await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["TECS0019"]);
    }

    [Test]
    public async Task An_edit_overwritten_before_its_dispose_is_an_error()
    {
        var ids = await Analyze(
            new UndisposedScopeAnalyzer(),
            """
            [Component] public partial struct Mana { public int Value; }
            public static class Uses
            {
                public static void Looped(World world, Entity[] entities)
                {
                    ComponentEdit<Mana> edit = default;
                    foreach (var entity in entities)
                    {
                        edit = world.Edit<Mana>(entity);
                        edit.Value.Value++;
                    }
                    edit.Dispose();
                }

                public static void Replaced(World world, Entity first, Entity second)
                {
                    var edit = world.Edit<Mana>(first);
                    edit.Value.Value++;
                    edit = world.Edit<Mana>(second);
                    edit.Value.Value++;
                    edit.Dispose();
                }

                public static void Guarded(World world, Entity entity)
                {
                    var edit = world.Edit<Mana>(entity);
                    try { edit.Value.Value++; }
                    finally { edit.Dispose(); }
                }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0032", "TECS0032"]);
    }

    [Test]
    public async Task A_ref_held_across_a_foreach_or_using_whose_implementation_is_known_is_kept_and_one_across_an_unknown_one_is_not()
    {
        var stale = await Stale(
            """
            public struct Token : System.IDisposable { public void Dispose() { } }
            public sealed class Lease : System.IDisposable { public void Dispose() { } }
            public sealed class Session(World world) : System.IDisposable { public void Dispose() => world.Create(); }

            public static class Uses
            {
                public static int Arrays(World world, Entity entity, int[] deltas)
                {
                    ref readonly var arrays = ref world.Get<Score>(entity);
                    var total = 0;
                    foreach (var delta in deltas)
                        total += delta;
                    return arrays.Value + total;
                }

                public static int Strings(World world, Entity entity, string text)
                {
                    ref readonly var strings = ref world.Get<Score>(entity);
                    var total = 0;
                    foreach (var letter in text)
                        total += letter;
                    return strings.Value + total;
                }

                public static int Collections(
                    World world,
                    Entity entity,
                    System.Collections.Generic.List<int> list,
                    System.Collections.Generic.Dictionary<int, int> map
                )
                {
                    ref readonly var collections = ref world.Get<Score>(entity);
                    var total = 0;
                    foreach (var item in list)
                        total += item;
                    foreach (var pair in map)
                        total += pair.Value;
                    return collections.Value + total;
                }

                public static int Disposed(World world, Entity entity)
                {
                    ref readonly var disposed = ref world.Get<Score>(entity);
                    using (new Token()) { }
                    using (var lease = new Lease()) { }
                    return disposed.Value;
                }

                public static int Ended(World world, Entity entity, Session session)
                {
                    ref readonly var ended = ref world.Get<Score>(entity);
                    using (session) { }
                    return ended.Value;
                }

                public static int Enumerated(World world, Entity entity, System.Collections.Generic.IEnumerable<int> values)
                {
                    ref readonly var enumerated = ref world.Get<Score>(entity);
                    var total = 0;
                    foreach (var value in values)
                        total += value;
                    return enumerated.Value + total;
                }

                public static int Unknown(World world, Entity entity, System.IDisposable resource)
                {
                    ref readonly var unknown = ref world.Get<Score>(entity);
                    using (resource) { }
                    return unknown.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["ended", "enumerated", "unknown"]);
    }

    [Test]
    public async Task A_ref_held_across_a_call_through_an_interface_or_an_unsealed_class_of_the_program_is_flagged()
    {
        var stale = await Stale(
            """
            public interface ISpawner { void Spawn(); }
            public class Wave { public virtual void Next() { } }
            public sealed class Director(ISpawner spawner) { public void NextWave() => spawner.Spawn(); }
            public sealed class Conductor(Wave wave) { public void Play() => wave.Next(); }

            public static class Uses
            {
                public static int Directed(World world, Entity entity, Director director)
                {
                    ref readonly var directed = ref world.Get<Score>(entity);
                    director.NextWave();
                    return directed.Value;
                }

                public static int Conducted(World world, Entity entity, Conductor conductor)
                {
                    ref readonly var conducted = ref world.Get<Score>(entity);
                    conductor.Play();
                    return conducted.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["directed", "conducted"]);
    }

    [Test]
    public async Task A_hand_written_walk_over_a_query_moves_nothing_until_it_closes()
    {
        var stale = await Stale(
            """
            [Tag] public partial struct Marked;
            public static class Uses
            {
                public static int Walked(World world, QueryDesc desc)
                {
                    var total = 0;
                    foreach (var chunk in world.Query(desc))
                    {
                        var scores = chunk.Write<Score>();
                        foreach (var row in chunk.Rows)
                        {
                            world.Add<Marked>(chunk.Entities[row]);
                            total += scores[row].Value;
                        }
                    }
                    return total;
                }

                public static int Closed(World world, Entity entity, QueryDesc desc)
                {
                    ref readonly var closed = ref world.Get<Score>(entity);
                    foreach (var chunk in world.Query(desc))
                        world.Add<Marked>(entity);
                    return closed.Value;
                }

                public static int ClosedEarly(World world, Entity entity, QueryDesc desc)
                {
                    var walk = world.Query(desc).GetEnumerator();
                    try
                    {
                        while (walk.MoveNext()) { }
                        walk.Dispose();
                        ref readonly var early = ref world.Get<Score>(entity);
                        world.Add<Marked>(entity);
                        return early.Value;
                    }
                    finally
                    {
                        walk.Dispose();
                    }
                }

                public static int Inside(World world, Entity entity, QueryDesc desc)
                {
                    var walk = world.Query(desc).GetEnumerator();
                    try
                    {
                        ref readonly var inside = ref world.Get<Score>(entity);
                        world.Add<Marked>(entity);
                        return inside.Value;
                    }
                    finally
                    {
                        walk.Dispose();
                    }
                }

                static CachedQuery.ChunkEnumerator Open(World world, QueryDesc desc) =>
                    world.Query(desc).GetEnumerator();

                public static int OpenedLateByHelper(World world, Entity entity, QueryDesc desc)
                {
                    var walk = default(CachedQuery.ChunkEnumerator);
                    try
                    {
                        ref readonly var helped = ref world.Get<Score>(entity);
                        world.Add<Marked>(entity);
                        var value = helped.Value;
                        walk = Open(world, desc);
                        while (walk.MoveNext()) { }
                        return value;
                    }
                    finally
                    {
                        walk.Dispose();
                    }
                }

                public static int OpenedLate(World world, Entity entity, QueryDesc desc)
                {
                    var walk = default(CachedQuery.ChunkEnumerator);
                    try
                    {
                        ref readonly var late = ref world.Get<Score>(entity);
                        world.Add<Marked>(entity);
                        var value = late.Value;
                        walk = world.Query(desc).GetEnumerator();
                        while (walk.MoveNext()) { }
                        return value;
                    }
                    finally
                    {
                        walk.Dispose();
                    }
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["closed", "early", "helped", "late"]);
    }

    [Test]
    public async Task A_borrow_held_across_a_move_inside_a_component_visitor_is_not_flagged()
    {
        var stale = await Stale(
            """
            public struct Pruner : IComponentVisitor
            {
                public World Host;
                public Entity Target;
                public int Seen;

                public void Visit<T>(ComponentDescriptor descriptor, in T value)
                    where T : struct
                {
                    ref readonly var visited = ref Host.Get<Score>(Target);
                    Host.Remove<Holder>(Target);
                    Seen += visited.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEmpty();
    }

    [Test]
    public async Task A_borrow_passed_in_is_flagged_after_a_move_and_an_in_parameter_is_not()
    {
        var stale = await Stale(
            """
            public static class Uses
            {
                public static int Passed(World world, Entity entity, Optional<Score> passed)
                {
                    world.Set(entity, new Holder());
                    return passed.Value.Value;
                }

                public static int Copied(World world, Entity entity, in Score copied)
                {
                    world.Set(entity, new Holder());
                    return copied.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["passed"]);
    }

    [Test]
    public async Task A_borrow_written_after_its_own_right_hand_side_moves_storage_is_flagged_at_the_write()
    {
        var lines = await Lines(
            new RefAcrossStructuralCallAnalyzer(),
            """
            public static class Uses
            {
                public static void Linked(World world, Entity entity)
                {
                    var link = world.Edit<Holder>(entity);
                    link.Value.Child = world.Create();
                    link.Dispose();
                }
            }
            """
        );

        await Assert.That(lines).IsEquivalentTo(["link.Value.Child = world.Create();"]);
    }

    [Test]
    public async Task A_scope_stored_by_an_object_initializer_must_be_disposed_where_the_created_value_goes()
    {
        var lines = await Lines(
            new UndisposedScopeAnalyzer(),
            """
            public ref struct Guard
            {
                public UntrackedScope Scope;
                public void Dispose() => Scope.Dispose();
            }

            public static class Uses
            {
                public static void Lost(World world)
                {
                    var lost = new Guard { Scope = world.Untracked() };
                    _ = lost;
                }

                public static void Kept(World world)
                {
                    var kept = new Guard { Scope = world.Untracked() };
                    kept.Scope.Dispose();
                }

                public static void Used(World world)
                {
                    using var used = new Guard { Scope = world.Untracked() };
                }
            }
            """
        );

        await Assert
            .That(lines)
            .IsEquivalentTo(["var lost = new Guard { Scope = world.Untracked() };"]);
    }

    [Test]
    public async Task A_placeholder_stored_by_an_object_initializer_escapes_where_the_created_value_goes()
    {
        var lines = await Lines(
            new PlaceholderEscapeAnalyzer(),
            """
            public struct Made { public Entity Child; public int Count; }
            public struct Spawner : IChunkKernel
            {
                public static Entity Last;
                public static Made Kept;

                public void Execute(ref ChunkView chunk)
                {
                    var commands = chunk.Commands;
                    var made = new Made { Child = commands.Create(), Count = 1 };
                    Last = made.Child;
                    Kept = new Made { Child = commands.Create() };
                }
            }
            """
        );

        await Assert
            .That(lines)
            .IsEquivalentTo([
                "Last = made.Child;",
                "Kept = new Made { Child = commands.Create() };",
            ]);
    }

    [Test]
    public async Task An_edit_assigned_in_a_condition_and_disposed_on_one_branch_only_is_an_error()
    {
        var lines = await Lines(
            new UndisposedScopeAnalyzer(),
            """
            [Component] public partial struct Mana { public int Value; }
            public static class Uses
            {
                public static void Branched(World world, Entity entity)
                {
                    ComponentEdit<Mana> edit;
                    if ((edit = world.Edit<Mana>(entity)).Value.Value > 0)
                        edit.Dispose();
                }

                public static void Joined(World world, Entity entity)
                {
                    ComponentEdit<Mana> edit;
                    if ((edit = world.Edit<Mana>(entity)).Value.Value > 1)
                        edit.Value.Value++;
                    edit.Dispose();
                }
            }
            """
        );

        await Assert
            .That(lines)
            .IsEquivalentTo(["if ((edit = world.Edit<Mana>(entity)).Value.Value > 0)"]);
    }

    [Test]
    public async Task On_the_runtime_a_wrong_or_missing_effect_declaration_is_an_error()
    {
        var flagged = await RuntimeClosure(
            """
            public sealed class World
            {
                [Effect(Effects.MovesEntities)]
                internal int moves;

                [Effect(Effects.Structural)]
                void CheckStructural() { }

                [Effect(Effects.Structural | Effects.MovesEntities)]
                public void Add()
                {
                    CheckStructural();
                    moves++;
                }

                [Effect(Effects.Structural)]
                public void Remove() => Add();

                public void Clear() => Add();
            }

            public static class Gateway
            {
                public static void Grow(World world) => world.Add();

                public static int Count() => 0;
            }
            """
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                ("TECS0047", "World.Remove()"),
                ("TECS0047", "World.Clear()"),
                ("TECS0047", "Gateway.Grow(World)"),
            ]);
    }

    [Test]
    public async Task Outside_the_runtime_an_effect_declaration_its_body_exceeds_is_an_error()
    {
        var ids = await Analyze(
            new EffectClosureAnalyzer(),
            """
            public static class Helpers
            {
                [Tralys.Ecs.Generated.Effect(Tralys.Ecs.Generated.Effects.None)]
                public static void Grow(World world, Entity entity) => world.Set(entity, new Score());
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0047"]);
    }

    [Test]
    public async Task Outside_the_runtime_an_effect_declaration_its_body_does_not_reach_is_an_error()
    {
        var ids = await Analyze(
            new EffectClosureAnalyzer(),
            """
            static class Helpers
            {
                [Tralys.Ecs.Generated.Effect(Tralys.Ecs.Generated.Effects.Structural)]
                static void Idle() { }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0047"]);
    }

    [Test]
    public async Task On_the_runtime_an_inherited_implementation_a_partial_body_and_an_implicit_base_constructor_are_reached()
    {
        var flagged = await RuntimeClosure(
            """
            internal interface IStep { void Run(World world); }
            internal class Base { public void Run(World world) => world.moves++; }
            internal sealed class Inherits : Base, IStep { }

            internal class Defaulted { internal static World Shared; internal Defaulted() => Shared.moves++; }
            internal sealed class NoCtor : Defaulted { }

            public sealed partial class World
            {
                [Effect(Effects.MovesEntities)]
                internal int moves;

                [Effect(Effects.None)]
                public void ThroughInterface()
                {
                    IStep step = new Inherits();
                    step.Run(this);
                }

                [Effect(Effects.None)]
                public void ThroughPartial() => Bump();

                partial void Bump();

                [Effect(Effects.None)]
                public void ThroughImplicitConstructor() => _ = new NoCtor();
            }

            public sealed partial class World
            {
                partial void Bump() => moves++;
            }
            """
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                ("TECS0047", "World.ThroughInterface()"),
                ("TECS0047", "World.ThroughPartial()"),
                ("TECS0047", "World.ThroughImplicitConstructor()"),
            ]);
    }

    [Test]
    public async Task On_the_runtime_code_consumers_write_reached_past_its_declared_effect_is_an_error()
    {
        var flagged = await RuntimeClosure(
            """
            public interface IStep
            {
                [Effect(Effects.None)]
                void Quiet(World world);

                void Loud(World world);
            }

            internal sealed class Noisy : IStep
            {
                public void Quiet(World world) => world.moves++;

                public void Loud(World world) { }
            }

            public class Hooks
            {
                public virtual void OnTick() { }
            }

            public sealed unsafe class World
            {
                [Effect(Effects.MovesEntities)]
                internal int moves;

                [Effect(Effects.None)]
                internal static delegate*<World, void> hook = &Bump;

                static void Bump(World world) => world.moves++;

                [Effect(Effects.None)]
                public void Tick(Hooks hooks) => hooks.OnTick();
            }
            """
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                ("TECS0048", "IStep.Loud(World)"),
                ("TECS0048", "Noisy.Quiet(World)"),
                ("TECS0048", "World.hook"),
                ("TECS0048", "Hooks.OnTick"),
            ]);
    }

    [Test]
    public async Task A_helper_that_declares_caller_info_and_forwards_none_is_flagged()
    {
        var ids = await Analyze(
            new CallerInfoAnalyzer(),
            """
            public static class Helpers
            {
                public static void Wrap(World world, Entity entity, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
                    world.Set(entity, new Score());
            }
            """
        );

        await Assert.That(ids).Contains("TECS0036");
    }

    [Test]
    public async Task A_playback_point_ordered_against_an_outsider_is_a_point_error()
    {
        var ids = await Generated(
            """
            [SystemSet] public sealed class Play;
            public sealed class Outsider;
            [Schedule, Set<Play>, PlaybackPoint("Settle", After = typeof(Outsider))]
            public sealed partial class Game;
            """
        );

        await Assert.That(ids).Contains("TECS0037");
    }

    [Test]
    public async Task A_playback_point_ordered_against_a_system_of_another_assembly_is_left_to_the_schedule_build()
    {
        var remote = GeneratorHarness
            .Compile(
                "Remote",
                """
                using Tralys.Ecs;
                namespace Remote;
                [SystemSet] public sealed class Play;
                [System, InSet<Play>]
                public sealed partial class Drift : SystemBase
                {
                    protected override void OnRun(in RunContext context) { }
                }
                """,
                []
            )
            .ToMetadataReference();
        var compilation = GeneratorHarness.Compile(
            "Accuracy",
            """
            using Tralys.Ecs;
            namespace App;
            [Schedule, Set<Remote.Play>, PlaybackPoint("Settle", After = typeof(Remote.Drift))]
            public sealed partial class Game;
            """,
            [remote]
        );

        await Assert
            .That(compilation.SyntaxTrees.Any(t => t.FilePath.Contains("Game.Schedule")))
            .IsTrue();
    }

    [Test]
    public async Task A_system_ordered_after_itself_is_an_ordering_error()
    {
        var ids = await Analyze(
            new SystemOrderingAnalyzer(),
            """
            [System, After<Loop>]
            public sealed partial class Loop : SystemBase
            {
                protected override void OnRun(in RunContext context) { }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0059"]);
    }

    [Test]
    public async Task A_set_ordered_against_a_set_inside_it_is_an_error_and_against_the_set_holding_it_is_not()
    {
        var ids = await Analyze(
            new SystemOrderingAnalyzer(),
            """
            [SystemSet, After<Motion>] public sealed class Stage;
            [SystemSet, InSet<Stage>] public sealed class Motion;
            [SystemSet, InSet<Stage>, After<Stage>] public sealed class Closing;
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0059"]);
    }

    [Test]
    public async Task A_set_nested_in_itself_is_an_error_and_its_members_still_generate()
    {
        var ids = await Analyze(
            new SystemOrderingAnalyzer(),
            """
            [SystemSet, InSet<Inner>] public sealed class Outer;
            [SystemSet, InSet<Outer>] public sealed class Inner;
            [System, InSet<Inner>]
            public sealed partial class Walk : SystemBase
            {
                protected override void OnRun(in RunContext context) { }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0059", "TECS0059"]);
    }

    [Test]
    public async Task A_repeated_point_name_or_a_second_finalising_point_is_an_error()
    {
        var ids = await Generated(
            """
            [SystemSet] public sealed class Play;
            [Schedule, Set<Play>, PlaybackPoint("Settle", FinalizesDestroys = true), PlaybackPoint("Settle"), PlaybackPoint("Late", FinalizesDestroys = true)]
            public sealed partial class Game;
            """
        );

        await Assert.That(ids.Count(id => id == "TECS0037")).IsEqualTo(2);
    }

    [Test]
    public async Task A_system_condition_that_can_capture_state_is_flagged()
    {
        var ids = await Analyze(
            new RunConditionAnalyzer(),
            """
            public static class Gates
            {
                public static SystemConfig Gate(SystemConfig config, bool open) =>
                    config.RunIf((in RunContext _) => open).RunIf(static (in RunContext _) => true);
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0030"]);
    }

    [Test]
    public async Task A_condition_handed_over_as_anything_but_a_static_delegate_is_flagged()
    {
        var ids = await Analyze(
            new RunConditionAnalyzer(),
            """
            [SystemSet] public sealed class Play;
            public readonly record struct Tick(double Seconds) : ITickContext;
            public sealed class Switch { public bool Open; }
            public static class Gates
            {
                static readonly RunCondition Shut = static (in RunContext _) => false;

                static bool IsOpen(this Switch gate, in RunContext _) => gate.Open;

                static bool Due(in RunContext _) => true;

                static RunCondition Make(bool open) => (in RunContext _) => open;

                public static void Configure(ScheduleBuilder<Tick> builder, Switch gate, bool open, bool which)
                {
                    RunCondition held = (in RunContext _) => open;
                    builder.ConfigureSet<Play>(s =>
                        s.RunIf(gate.IsOpen)
                            .RunIf(held)
                            .RunIf(Make(open))
                            .RunIf(which ? (in RunContext _) => open : static (in RunContext _) => true)
                            .RunIf(Shut)
                            .RunIf(Due)
                            .RunIf(which ? Shut : static (in RunContext _) => true)
                    );
                }
            }
            """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0030", "TECS0030", "TECS0030", "TECS0030"]);
    }

    static async Task<ImmutableArray<(string Id, string Method)>> RuntimeClosure(string types)
    {
        var compilation = Runtime(
            $$"""
            namespace Tralys.Ecs.Generated
            {
                [System.Flags]
                public enum Effects { None = 0, Structural = 4, MovesEntities = 8, Mutates = 16 }

                [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Field)]
                public sealed class EffectAttribute(Effects effects) : System.Attribute
                {
                    public Effects Effects { get; } = effects;
                }
            }

            namespace Tralys.Ecs
            {
                using Tralys.Ecs.Generated;

                {{types}}
            }
            """
        );
        GeneratorHarness.Compiles(compilation);
        var diagnostics = await compilation
            .WithAnalyzers([new EffectClosureAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.Select(d => (d.Id, d.GetMessage().Split('\'')[1]))];
    }

    static CSharpCompilation Runtime(string source) =>
        CSharpCompilation.Create(
            "Runtime",
            [CSharpSyntaxTree.ParseText(source)],
            [
                .. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "harness.references"))
                    .Where(path =>
                        !Path.GetFileName(path).StartsWith("Tralys.", StringComparison.Ordinal)
                    )
                    .Select(path => MetadataReference.CreateFromFile(path)),
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

    static async Task<ImmutableArray<string>> Analyze(DiagnosticAnalyzer analyzer, string source) =>
        (await GeneratorHarness.Diagnose("Accuracy", Prelude + source, [], analyzer)).Ids;

    static async Task<ImmutableArray<string>> Lines(DiagnosticAnalyzer analyzer, string source)
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Accuracy",
            Prelude + source,
            [],
            analyzer
        );
        return
        [
            .. diagnostics.Select(d =>
                d.Location.SourceTree is { } tree
                    ? tree.GetText()
                        .Lines[d.Location.GetLineSpan().StartLinePosition.Line]
                        .ToString()
                        .Trim()
                    : d.Id
            ),
        ];
    }

    static async Task<ImmutableArray<string>> Stale(string source)
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Accuracy",
            Prelude + source,
            [],
            new RefAcrossStructuralCallAnalyzer()
        );
        return [.. diagnostics.Select(d => d.GetMessage().Split('\'')[1])];
    }

    static async Task<ImmutableArray<string>> Generated(string source) =>
        (await GeneratorHarness.Diagnose("Accuracy", Prelude + source, [])).Ids;
}
