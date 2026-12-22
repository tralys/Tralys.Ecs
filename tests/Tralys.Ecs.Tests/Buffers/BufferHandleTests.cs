using Tralys.Ecs.Layouts;

namespace Tralys.Ecs.Tests;

public sealed partial class BufferHandleTests
{
    [Query]
    static void Reroute(ref Itinerary itinerary, [Arg] BufferHandle<int> stops) =>
        itinerary.Stops = stops;

    [Test]
    public async Task A_query_ref_write_that_replaces_a_buffer_handle_frees_the_old_buffer()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var entity = world.Create();
        world.Set(entity, new Position());
        var old = arena.Allocate(2);
        world.Set(entity, new Itinerary { Stops = old });

        RunReroute(world, arena.Allocate(3));

        await Assert.That((arena.TryGet(old, out _), arena.LiveCount)).IsEqualTo((false, 1));
    }

    [Test]
    public async Task A_freed_handle_does_not_reach_the_buffer_that_reuses_its_slot()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var stale = arena.Allocate(4);
        arena.Free(stale);
        var reused = arena.Allocate(4);
        arena.Get(reused)[0] = 42;

        await Assert.That(arena.TryGet(stale, out _)).IsFalse();
    }

    [Test]
    public async Task An_edit_that_moves_a_handle_to_another_field_keeps_its_buffer()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var entity = world.Create();
        var queued = arena.Allocate(2);
        world.Set(entity, new Legs { Current = arena.Allocate(3), Queued = queued });

        using (var edit = world.Edit<Legs>(entity))
            edit.Value = edit.Value with { Current = queued, Queued = default };

        await Assert.That((arena.TryGet(queued, out _), arena.LiveCount)).IsEqualTo((true, 1));
    }

    [Test]
    public async Task A_dropped_handle_is_freed_though_another_buffer_type_holds_the_same_slot()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(
            entity,
            new Legs
            {
                Current = world.Buffers<int>().Allocate(2),
                Weights = world.Buffers<float>().Allocate(2),
            }
        );

        using (var edit = world.Edit<Legs>(entity))
            edit.Value.Current = default;

        await Assert
            .That((world.Buffers<int>().LiveCount, world.Buffers<float>().LiveCount))
            .IsEqualTo((0, 1));
    }

    [Test]
    public async Task Overwriting_a_row_frees_the_buffer_it_replaced()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var rows = world.LegRows(world.Create());
        rows.Set(new Leg { Slot = 1, Stops = arena.Allocate(2) });
        rows.Set(new Leg { Slot = 1, Stops = arena.Allocate(3) });

        using (var edit = rows.Edit(1))
            edit.Value.Stops = arena.Allocate(4);

        await Assert.That(arena.LiveCount).IsEqualTo(1);
    }

    [Query(Parallel = true)]
    static void DropStops(ref Itinerary itinerary, ref Legs legs, ref Badge badge, [Arg] int number)
    {
        itinerary.Stops = default;
        legs.Current = default;
        badge.Number = number;
    }

    [Test]
    public async Task A_parallel_write_refused_for_its_buffer_keeps_the_row_and_releases_the_other_terms()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var entity = world.Create();
        world.Set(entity, new Position());
        var stops = arena.Allocate(2);
        world.Set(entity, new Itinerary { Stops = stops });
        world.Set(entity, new Legs { Current = arena.Allocate(1) });
        world.Set(entity, new Badge { Number = 1 });

        await Assert.That(() => RunDropStops(world, 2)).Throws<InvalidOperationException>();

        world.BadgeByNumber().TryGet(2, out var holder);
        await Assert.That(world.Get<Itinerary>(entity).Stops).IsEqualTo(stops);
        await Assert.That(holder).IsEqualTo(entity);
    }

    [Query(Parallel = true)]
    static void HandOver(ref Itinerary itinerary, Commands commands, [Arg] Entity heir)
    {
        var stops = itinerary.Stops;
        itinerary.Stops = default;
        commands.Set(heir, new Itinerary { Stops = stops });
    }

    [Test]
    public async Task A_parallel_write_refused_for_its_buffer_keeps_it_though_the_body_recorded_it_too()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var entity = world.Create();
        world.Set(entity, new Position());
        world.Set(entity, new Itinerary { Stops = arena.Allocate(2) });

        await Assert
            .That(() => RunHandOver(world, world.Create()))
            .Throws<InvalidOperationException>();

        await Assert.That(arena.TryGet(world.Get<Itinerary>(entity).Stops, out _)).IsTrue();
    }

    [Test]
    public async Task An_edit_whose_component_goes_frees_the_buffer_it_replaced()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var entity = world.Create();
        world.Set(entity, new Legs { Current = arena.Allocate(2) });

        await Assert
            .That(() => ReplaceThenRemove(world, entity))
            .Throws<InvalidOperationException>();

        await Assert.That(arena.LiveCount).IsEqualTo(0);
    }

    [Test]
    public async Task An_edit_whose_component_is_disabled_leaves_the_buffer_it_still_holds()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<int>();
        var entity = world.Create();
        world.Set(entity, new Pouch { Coins = arena.Allocate(2) });

        await Assert
            .That(() => DisableUnderEdit(world, entity))
            .Throws<InvalidOperationException>();

        world.TryGetStored<Pouch>(entity, out var pouch);
        await Assert.That(arena.TryGet(pouch.Coins, out _)).IsTrue();
    }

#pragma warning disable TECS0019
    static void DisableUnderEdit(World world, Entity entity)
    {
        using var edit = world.Edit<Pouch>(entity);
        world.SetEnabled<Pouch>(entity, false);
        world.Add<Disabled>(entity);
    }

    static void ReplaceThenRemove(World world, Entity entity)
    {
        using var edit = world.Edit<Legs>(entity);
        edit.Value.Current = world.Buffers<int>().Allocate(3);
        world.Remove<Legs>(entity);
    }
#pragma warning restore TECS0019

    [Test]
    public async Task An_allocation_that_fails_takes_no_slot()
    {
        using var world = TestWorlds.Create();
        var arena = world.Buffers<long>();

        await Assert.That(() => arena.Allocate(int.MaxValue)).Throws<OutOfMemoryException>();

        await Assert.That(arena.LiveCount).IsEqualTo(0);
    }
}
