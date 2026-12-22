namespace Tralys.Ecs.Tests;

public sealed class TargetPolicyTests
{
    [Test]
    public async Task An_exclusive_relate_onto_a_released_target_still_drops_the_old_edge()
    {
        using var world = TestWorlds.Create();
        var source = world.Create();
        var owner = world.Create();
        var released = world.Create();
        world.Relate(source, owner, new OwnedBy());
        var buffer = world.RentBuffer(1, 0);
        buffer.Commands.Relate(source, released, new OwnedBy());
        world.Destroy(released);
        world.Playback();

        world.Submit(buffer);
        world.Playback();

        await Assert.That(world.HasRelation<OwnedBy>(source, owner)).IsFalse();
    }

    [Test]
    public async Task A_recorded_destroy_spared_out_of_a_dying_parent_spares_the_target_its_throw_edge_holds()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var escort = world.Create();
        var charge = world.Create();
        var guard = world.Create();
        world.SetParent(escort, parent);
        world.Relate(escort, charge, new Escorts());
        world.Destroy(parent);
        world.Destroy(charge);
        var buffer = world.RentBuffer(world.runSequence, 0);
        buffer.Commands.Destroy(escort);
        buffer.Commands.ClearParent(escort);
        buffer.Commands.Relate(guard, escort, new Escorts());
        world.Submit(buffer);

        AggregateException? failure = null;
        try
        {
            world.Playback(finalizeDestroys: false);
        }
        catch (AggregateException error)
        {
            failure = error;
        }

        await Assert
            .That(failure?.InnerExceptions.Select(e => e.GetType()).Distinct().ToArray())
            .IsEquivalentTo([typeof(TargetPolicyException)]);
        await Assert
            .That((world.StateOf(escort), world.StateOf(charge)))
            .IsEqualTo((LifecycleState.Alive, LifecycleState.Alive));
    }

    [Test]
    public async Task Destroying_an_ancestor_of_a_throw_target_throws()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var target = world.Create();
        world.SetParent(target, parent);
        world.Relate(world.Create(), target, new Escorts());

        await Assert.That(() => world.Destroy(parent)).Throws<TargetPolicyException>();
        await Assert.That(world.IsLive(target)).IsTrue();
    }

    [Test]
    public async Task Moving_a_throw_target_under_a_dying_parent_throws()
    {
        using var world = TestWorlds.Create();
        var dying = world.Create();
        var target = world.Create();
        world.Relate(world.Create(), target, new Escorts());
        world.Destroy(dying);

        await Assert.That(() => world.SetParent(target, dying)).Throws<TargetPolicyException>();
        await Assert.That(world.Parent(target)).IsEqualTo(default(Entity));
    }

    [Test]
    public async Task Relating_to_a_child_of_a_dying_parent_throws()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var child = world.Create();
        world.SetParent(child, parent);
        world.Destroy(parent);

        await Assert
            .That(() => world.Relate(world.Create(), child, new Escorts()))
            .Throws<TargetPolicyException>();
    }

    [Test]
    public async Task A_throw_source_destroyed_with_its_target_does_not_block_the_destroy()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var source = world.Create();
        var target = world.Create();
        world.SetParent(source, parent);
        world.SetParent(target, parent);
        world.Relate(source, target, new Escorts());

        world.Destroy(parent);
        world.Playback();

        await Assert.That(world.Exists(target)).IsFalse();
    }

    [Test]
    public async Task Finalising_spares_a_root_whose_cascade_reaches_a_throw_target_and_reports_it_once()
    {
        using var world = TestWorlds.Create();
        var ship = world.Create();
        var crew = world.Create();
        world.Relate(crew, ship, new CrewOf());
        world.Destroy(ship);
        world.Relate(world.Create(), crew, new Escorts());

        await Assert.That(() => world.Playback()).Throws<TargetPolicyException>();
        world.Playback();
        await Assert
            .That((world.StateOf(ship), world.StateOf(crew)))
            .IsEqualTo((LifecycleState.Alive, LifecycleState.Alive));
    }

    sealed class HearsCrew : IRelationObserver<CrewOf>
    {
        public void OnRelated(
            in ObserverContext context,
            Entity source,
            Entity target,
            in CrewOf payload
        ) { }

        public void OnUnrelated(
            in ObserverContext context,
            Entity source,
            Entity target,
            in CrewOf payload
        ) { }

        public void OnRelationChanged(
            in ObserverContext context,
            Entity source,
            Entity target,
            in CrewOf oldPayload,
            in CrewOf newPayload
        ) { }
    }

    [Test]
    public async Task A_cascade_deeper_than_the_round_limit_finishes_in_one_playback()
    {
        using var world = TestWorlds.Create();
        world.Observers.OnRelation<CrewOf>(new HearsCrew());
        var chain = new Entity[World.MaxPlaybackRounds + 16];
        chain[0] = world.Create();
        for (var i = 1; i < chain.Length; i++)
        {
            chain[i] = world.Create();
            world.Relate(chain[i], chain[i - 1], new CrewOf());
        }

        world.Destroy(chain[0]);
        world.Playback();

        await Assert.That(world.Exists(chain[^1])).IsFalse();
    }

    sealed class Enlists(Entity ship, Entity crew) : IDestroyObserver
    {
        public void OnDestroy(in ObserverContext context, Entity entity)
        {
            if (entity == ship)
                context.World.Relate(crew, ship, new CrewOf());
        }
    }

    [Test]
    public async Task An_edge_a_destroy_observer_makes_onto_a_finalising_target_gets_the_target_s_policy()
    {
        using var world = TestWorlds.Create();
        var ship = world.Create();
        var crew = world.Create();
        world.Observers.OnDestroy(new Enlists(ship, crew));

        world.Destroy(ship);
        world.Playback();

        await Assert.That((world.Exists(ship), world.Exists(crew))).IsEqualTo((false, false));
    }

    [Test]
    public async Task A_throw_source_that_only_a_cascade_destroys_blocks_its_target()
    {
        using var world = TestWorlds.Create();
        var ship = world.Create();
        var crew = world.Create();
        world.Relate(crew, ship, new CrewOf());
        world.Relate(crew, ship, new Escorts());

        await Assert.That(() => world.Destroy(ship)).Throws<TargetPolicyException>();
    }

    [Test]
    public async Task A_throw_source_released_by_the_same_cascade_as_its_target_does_not_block()
    {
        using var world = TestWorlds.Create();
        var ship = world.Create();
        var crew = world.Create();
        var mate = world.Create();
        world.SetParent(mate, crew);
        world.Relate(crew, ship, new CrewOf());
        world.Relate(mate, crew, new Escorts());

        world.Destroy(ship);
        world.Playback();

        await Assert.That((world.Exists(crew), world.Exists(mate))).IsEqualTo((false, false));
    }

    [Test]
    public async Task An_entity_created_this_stage_with_a_live_throw_source_is_not_silently_cancelled()
    {
        using var world = TestWorlds.Create();
        var source = world.Create();
        Entity created;
        using (world.BeginDelivery())
        {
            created = world.Create();
            world.Relate(source, created, new Escorts());
        }
        world.Destroy(source);
        world.Destroy(created);
        world.CancelDestroy(source);

        await Assert.That(() => world.Playback()).Throws<TargetPolicyException>();
        await Assert.That(world.Targets<Escorts>(source).Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_recorded_destroy_is_guarded_against_the_reparents_recorded_with_it()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var moved = world.Create();
        var kept = world.Create();
        world.SetParent(moved, parent);
        world.Relate(world.Create(), moved, new Escorts());
        world.Relate(world.Create(), kept, new Escorts());
        var buffer = world.RentBuffer(world.runSequence, 0);
        buffer.Commands.ClearParent(moved);
        buffer.Commands.Destroy(parent);
        buffer.Commands.SetParent(kept, parent);
        world.Submit(buffer);

        await Assert.That(() => world.Playback()).Throws<TargetPolicyException>();
        await Assert.That((world.IsLive(parent), world.Parent(kept))).IsEqualTo((true, parent));
    }

    static void DestroyInBatch(World world, Entity entity)
    {
        using (world.Batch(entity))
            world.Destroy(entity);
    }

    [Test]
    public async Task A_destroy_in_an_open_batch_is_guarded_when_the_batch_closes()
    {
        using var world = TestWorlds.Create();
        var target = world.Create();
        world.Relate(world.Create(), target, new Escorts());

        await Assert.That(() => DestroyInBatch(world, target)).Throws<TargetPolicyException>();
        await Assert.That(world.IsLive(target)).IsTrue();
    }

    static void ReparentAfterDestroy(World world, Entity root, Entity child)
    {
        using (world.Batch(child))
        {
            using (world.Batch(root))
            {
                world.Destroy(root);
                world.SetParent(child, root);
            }
        }
    }

    [Test]
    public async Task A_batch_s_destroy_waits_for_a_reparent_recorded_after_it_and_is_judged_with_it()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var escorted = world.Create();
        world.Relate(world.Create(), escorted, new Escorts());

        ReparentAfterDestroy(world, root, escorted);

        await Assert.That(() => world.Playback()).Throws<TargetPolicyException>();
        await Assert
            .That((world.StateOf(root), world.Parent(escorted)))
            .IsEqualTo((LifecycleState.Alive, root));
    }

    [Test]
    public async Task A_recorded_destroy_is_guarded_again_once_a_later_one_is_spared()
    {
        using var world = TestWorlds.Create();
        var chain = new Entity[4];
        chain[0] = world.Create();
        for (var i = 1; i < chain.Length; i++)
        {
            chain[i] = world.Create();
            world.Relate(chain[i], chain[i - 1], new Escorts());
        }
        var buffer = world.RentBuffer(world.runSequence, 0);
        for (var i = 0; i < chain.Length - 1; i++)
            buffer.Commands.Destroy(chain[i]);
        world.Submit(buffer);

        var thrown = await Assert
            .That(() => world.Playback(finalizeDestroys: false))
            .Throws<AggregateException>();
        await Assert
            .That(thrown?.InnerExceptions.Select(e => e.GetType()))
            .IsEquivalentTo(Enumerable.Repeat(typeof(TargetPolicyException), 3));
        await Assert.That(chain.All(world.IsLive)).IsTrue();
    }

    [Test]
    public async Task A_destroy_waits_behind_the_one_that_takes_its_throw_source()
    {
        using var world = TestWorlds.Create();
        var escort = world.Create();
        var charge = world.Create();
        world.Relate(escort, charge, new Escorts());

        using (world.Batch(escort))
        {
            world.Destroy(escort);
            world.Destroy(charge);
        }
        world.Playback();

        await Assert.That((world.Exists(escort), world.Exists(charge))).IsEqualTo((false, false));
    }

    [Test]
    public async Task A_destroy_waits_behind_the_reparent_that_takes_a_throw_target_out_of_it()
    {
        using var world = TestWorlds.Create();
        var convoy = world.Create();
        var charge = world.Create();
        world.SetParent(charge, convoy);
        world.Relate(world.Create(), charge, new Escorts());

        using (world.BeginDelivery())
        {
            world.SetParent(charge, world.Create());
            world.Destroy(convoy);
        }
        world.Playback();

        await Assert.That((world.Exists(convoy), world.IsLive(charge))).IsEqualTo((false, true));
    }

    [Test]
    public async Task An_edge_waits_behind_the_cancel_that_spares_its_target()
    {
        using var world = TestWorlds.Create();
        var escort = world.Create();
        var charge = world.Create();
        world.Destroy(charge);

        using (world.BeginDelivery())
        {
            world.Set(charge, new Position());
            world.CancelDestroy(charge);
            world.Relate(escort, charge, new Escorts());
        }
        world.Playback();

        await Assert.That(world.HasRelation<Escorts>(escort, charge)).IsTrue();
    }

    [Test]
    public async Task A_walk_s_calls_onto_a_dying_entity_are_judged_after_what_it_recorded_before_them()
    {
        using var world = TestWorlds.Create();
        world.Set(world.Create(), new Position());
        var dying = world.Create();
        world.Destroy(dying);
        var escort = world.Create();
        var charge = world.Create();
        world.Relate(escort, charge, new Escorts());
        var doomed = world.Create();

        foreach (var chunk in world.Query(QueryDesc.Builder().Read<Position>().Build()))
        foreach (var _ in chunk.Rows)
        {
            world.Unrelate<Escorts>(escort, charge);
            world.SetParent(charge, dying);
            world.Destroy(doomed);
            world.Relate(doomed, dying, new Escorts());
        }

        await Assert
            .That((world.Parent(charge), world.HasRelation<Escorts>(doomed, dying)))
            .IsEqualTo((dying, true));
    }

    sealed class Bonds(Entity dying, Entity mate) : IDestroyObserver
    {
        public void OnDestroy(in ObserverContext context, Entity entity)
        {
            if (entity == dying)
                context.World.Relate(dying, mate, new Bonded());
        }
    }

    [Test]
    public async Task A_symmetric_edge_made_from_a_finalising_entity_gets_its_policy_at_the_other_end()
    {
        using var world = TestWorlds.Create();
        var dying = world.Create();
        var mate = world.Create();
        world.Observers.OnDestroy(new Bonds(dying, mate));

        world.Destroy(dying);
        world.Playback();

        await Assert.That(world.Exists(mate)).IsFalse();
    }
}
