namespace Tralys.Ecs.Tests;

public sealed class ObserverMutationTests
{
    sealed class RemovesItself : IAddObserver<Position>
    {
        public ObserverId Id;
        public int Count;

        public void OnAdd(in ObserverContext context, Entity entity, in Position value)
        {
            Count++;
            context.World.Observers.Remove(Id);
        }
    }

    [Test]
    public async Task An_observer_can_remove_itself_during_delivery()
    {
        using var world = TestWorlds.Create();
        var observer = new RemovesItself();
        observer.Id = world.Observers.OnAdd(observer);
        world.Set(world.Create(), new Position { X = 1 });
        world.Set(world.Create(), new Position { X = 2 });

        world.Playback();

        await Assert.That(observer.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Registering_an_observer_off_the_owner_thread_throws()
    {
        using var world = TestWorlds.Create();
        var threw = false;
        var other = new Thread(() =>
        {
            try
            {
                world.Observers.OnAdd(new Counts());
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
        });
        other.Start();
        other.Join();

        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task Removing_an_observer_twice_does_nothing()
    {
        using var world = TestWorlds.Create();
        var id = world.Observers.OnAdd(new RemovesItself());
        world.Observers.Remove(id);

        await Assert.That(() => world.Observers.Remove(id)).ThrowsNothing();
    }

    sealed class Counts : IAddObserver<Position>
    {
        public int Count;

        public void OnAdd(in ObserverContext context, Entity entity, in Position value) => Count++;
    }

    sealed class RemovesOther : IAddObserver<Position>
    {
        public ObserverId Other;

        public void OnAdd(in ObserverContext context, Entity entity, in Position value) =>
            context.World.Observers.Remove(Other);
    }

    [Test]
    public async Task An_observer_removed_by_an_earlier_one_misses_the_event_being_delivered()
    {
        using var world = TestWorlds.Create();
        var remover = new RemovesOther();
        world.Observers.OnAdd(remover);
        var removed = new Counts();
        remover.Other = world.Observers.OnAdd(removed);
        world.Set(world.Create(), new Position { X = 1 });

        world.Playback();

        await Assert.That(removed.Count).IsEqualTo(0);
    }

    sealed class Hears : IDestroyObserver
    {
        public readonly List<Entity> Heard = [];

        public void OnDestroy(in ObserverContext context, Entity entity) => Heard.Add(entity);
    }

    sealed class RegistersOnce(Hears late) : IDestroyObserver
    {
        bool registered;

        public void OnDestroy(in ObserverContext context, Entity entity)
        {
            if (registered)
                return;
            registered = true;
            context.World.Observers.OnDestroy(late);
        }
    }

    [Test]
    public async Task A_destroy_observer_registered_during_a_release_hears_none_of_it()
    {
        using var world = TestWorlds.Create();
        var late = new Hears();
        world.Observers.OnDestroy(new RegistersOnce(late));
        world.Destroy(world.Create());
        world.Destroy(world.Create());
        world.Playback();
        var duringRelease = late.Heard.Count;

        var next = world.Create();
        world.Destroy(next);
        world.Playback();

        await Assert.That(duringRelease).IsEqualTo(0);
        await Assert.That(late.Heard).IsEquivalentTo([next]);
    }
}
