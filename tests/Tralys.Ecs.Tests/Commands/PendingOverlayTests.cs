namespace Tralys.Ecs.Tests;

public sealed class PendingOverlayTests
{
    [Test]
    public async Task A_tracked_tag_disabled_and_added_again_while_recorded_reads_its_stored_stamp()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Add<Frozen>(entity);
        var stored = world.Changes.VersionOf<Frozen>(entity);

        ulong read;
        using (world.BeginDelivery())
        {
            world.SetEnabled<Frozen>(entity, false);
            world.Add<Frozen>(entity);
            read = world.Changes.VersionOf<Frozen>(entity);
        }
        world.Playback();

        await Assert.That(stored).IsNotEqualTo(0UL);
        await Assert.That(read).IsEqualTo(stored);
    }

    [Test]
    public async Task Single_entity_reads_see_the_stage_pending_remove_and_re_add()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Velocity { X = 1 });

        bool afterRemove,
            afterSet;
        float readInside;
        using (world.BeginDelivery())
        {
            world.Remove<Velocity>(entity);
            afterRemove = world.Has<Velocity>(entity);
            world.Set(entity, new Velocity { X = 7 });
            afterSet = world.Has<Velocity>(entity);
            readInside = world.Get<Velocity>(entity).X;
        }
        world.Playback();

        await Assert.That(afterRemove).IsFalse();
        await Assert.That(afterSet).IsTrue();
        await Assert.That(readInside).IsEqualTo(7f);
        await Assert.That(world.Get<Velocity>(entity).X).IsEqualTo(7f);
    }

    sealed class RewritesOnAdd : IAddObserver<Position>
    {
        public void OnAdd(in ObserverContext context, Entity entity, in Position value)
        {
            context.World.Set(entity, new Velocity { X = 2 });
            context.World.Set(entity, new Position { X = 99 });
        }
    }

    [Test]
    public async Task An_observer_write_after_a_playback_round_reaches_live_storage()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Observers.OnAdd(new RewritesOnAdd());

        using (world.BeginDelivery())
            world.Set(entity, new Position { X = 1 });
        world.Playback();

        await Assert.That(world.Get<Position>(entity).X).IsEqualTo(99f);
    }

    [Test]
    public async Task A_pending_disable_reads_as_disabled_before_playback()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();

        bool enabledInside;
        bool readInside;
        using (world.BeginDelivery())
        {
            world.Set(entity, new Burning { Ticks = 1 });
            world.SetEnabled<Burning>(entity, false);
            enabledInside = world.Has<Burning>(entity);
            readInside = world.TryGet<Burning>(entity, out _);
        }
        world.Playback();

        await Assert.That(enabledInside).IsFalse();
        await Assert.That(readInside).IsFalse();
        await Assert.That(world.Has<Burning>(entity)).IsFalse();
    }

    [Test]
    public async Task Removing_a_component_from_every_holder_includes_a_pending_add()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();

        using (world.BeginDelivery())
        {
            world.Set(entity, new Velocity { X = 1 });
            world.RemoveAll<Velocity>();
        }
        world.Playback();

        await Assert.That(world.Has<Velocity>(entity)).IsFalse();
    }

    [Test]
    public async Task Enabling_a_component_pending_removal_throws()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Burning { Ticks = 1 });

        bool threw;
        using (world.BeginDelivery())
        {
            world.Remove<Burning>(entity);
            try
            {
                world.SetEnabled<Burning>(entity, true);
                threw = false;
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
        }

        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task An_edit_of_a_waiting_value_left_open_across_a_playback_throws()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        using (world.BeginDelivery())
            world.Set(entity, new Dialog { Page = 1 });

        await Assert
            .That(() => EditAcrossPlayback(world, entity))
            .Throws<InvalidOperationException>();
    }

#pragma warning disable TECS0019
    static void EditAcrossPlayback(World world, Entity entity)
    {
        using var edit = world.Edit<Dialog>(entity);
        world.Playback();
        edit.Value.Page = 5;
    }
#pragma warning restore TECS0019

    [Test]
    public async Task An_edit_of_a_batched_value_left_open_past_its_batch_throws_beside_another_batch()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        var other = world.Create();

        await Assert
            .That(() => EditAcrossBatchClose(world, entity, other))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task A_write_through_an_open_edit_after_a_set_that_enables_is_kept()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Permit { Code = 1 });
        world.SetEnabled<Permit>(entity, false);

        using (world.BeginDelivery())
            EnableThenEdit(world, entity);
        world.Playback();
        world.PermitByCode().TryGet(3, out var holder);

        await Assert.That((world.Get<Permit>(entity).Code, holder)).IsEqualTo((3, entity));
    }

#pragma warning disable TECS0019
    static void EditAcrossBatchClose(World world, Entity entity, Entity other)
    {
        using var open = world.Batch(other);
        open.Set(new Dialog { Page = 1 });
        var batch = world.Batch(entity);
        batch.Set(new Dialog { Page = 1 });
        using var edit = world.Edit<Dialog>(entity);
        batch.Dispose();
        edit.Value.Page = 5;
    }

    static void EnableThenEdit(World world, Entity entity)
    {
        world.SetEnabled<Permit>(entity, true);
        using var edit = world.Edit<Permit>(entity);
        world.Set(entity, new Permit { Code = 2 });
        edit.Value.Code = 3;
    }
#pragma warning restore TECS0019
}
