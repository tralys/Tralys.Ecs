namespace Tralys.Ecs.Tests;

public sealed class CommandPlaybackTests
{
    [Test]
    public async Task Each_enable_toggle_of_a_missing_type_is_a_listed_rejection()
    {
        using var world = TestWorlds.Create();
        var first = world.Create();
        var second = world.Create();
        var buffer = world.RentBuffer(1, 0);
        buffer.Commands.SetEnabled<Frozen>(first, true);
        buffer.Commands.SetEnabled<Frozen>(second, true);
        world.Submit(buffer);

        var rejected = Assert.Throws<CommandRejectedException>(() => world.Playback());

        await Assert.That(rejected.Rejections.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Playback_inside_an_iteration_throws_before_playing()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();

        await Assert.That(() => PlayInside(world, entity)).Throws<InvalidOperationException>();
        world.Playback();
        await Assert.That(world.Introspection.LastPlayback.Applied).IsEqualTo(1);
    }

    static void PlayInside(World world, Entity entity)
    {
        var buffer = world.RentBuffer(world.runSequence, 0);
        buffer.Commands.Set(entity, new Health { Value = 1 });
        world.Submit(buffer);
        using var iteration = world.BeginIteration();
        world.Playback();
    }

    [Test]
    public async Task A_recorded_retarget_keeps_the_moved_edge_s_payload()
    {
        using var world = TestWorlds.Create();
        var source = world.Create();
        var first = world.Create();
        var moved = world.Create();
        world.Relate(source, first, new Owes { Amount = 1 });
        world.Relate(source, world.Create(), new Owes { Amount = 2 });
        var buffer = world.RentBuffer(1, 0);
        buffer.Commands.Retarget<Owes>(source, first, moved);
        world.Submit(buffer);

        world.Playback();

        world.TryGetRelation<Owes>(source, moved, out var owed);
        await Assert.That(owed.Amount).IsEqualTo(1);
    }

    sealed class Replaces(Entity next) : IDestroyObserver
    {
        int fed;

        public void OnDestroy(in ObserverContext context, Entity entity)
        {
            // Bounded so a missing round guard fails the test instead of hanging it.
            if (++fed > World.MaxPlaybackRounds * 2)
                return;
            context.World.Destroy(next);
            next = context.World.Create();
        }
    }

    [Test]
    public async Task A_destroy_observer_that_keeps_destroying_what_it_creates_stops_at_the_round_limit()
    {
        using var world = TestWorlds.Create();
        var first = world.Create();
        world.Observers.OnDestroy(new Replaces(world.Create()));
        world.Destroy(first);

        await Assert.That(() => world.Playback()).Throws<InvalidOperationException>();
    }
}
