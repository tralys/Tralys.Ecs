namespace Tralys.Ecs.Tests;

public sealed class EnableObserverTests
{
    sealed class Records : IAddObserver<Burning>, IRemoveObserver<Burning>
    {
        public readonly List<int> Seen = [];

        public void OnAdd(in ObserverContext context, Entity entity, in Burning value) =>
            Seen.Add(value.Ticks);

        public void OnRemove(in ObserverContext context, Entity entity, in Burning oldValue) =>
            Seen.Add(-oldValue.Ticks);
    }

    static Records Watch(World world)
    {
        var records = new Records();
        world.Observers.OnAdd(records);
        world.Observers.OnRemove(records);
        return records;
    }

    static Entity Disabled(World world, int ticks)
    {
        var entity = world.Create();
        world.Set(entity, new Burning { Ticks = ticks });
        world.SetEnabled<Burning>(entity, false);
        world.Playback();
        return entity;
    }

    [Test]
    public async Task Destroying_an_entity_reports_no_removal_of_a_disabled_component()
    {
        using var world = TestWorlds.Create();
        var entity = Disabled(world, 3);
        var records = Watch(world);

        world.Destroy(entity);
        world.Playback();

        await Assert.That(records.Seen).IsEmpty();
    }

    [Test]
    public async Task Replay_skips_a_disabled_component()
    {
        using var world = TestWorlds.Create();
        Disabled(world, 3);

        var records = new Records();
        world.Observers.OnAdd(records, replayExisting: true);
        world.Playback();

        await Assert.That(records.Seen).IsEmpty();
    }

    [Test]
    public async Task A_component_restored_disabled_is_logged_disabled_and_not_reported_added()
    {
        using var source = TestWorlds.Create();
        var entity = Disabled(source, 3);
        var image = source.Capture([entity]);
        using var target = TestWorlds.Logged();
        var records = Watch(target);
        var tail = new LogTail(target);

        target.Restore(image);
        target.Playback();

        var kinds = new List<LogKind>();
        foreach (var entry in tail.Read())
        {
            if (entry.Is<Burning>())
                kinds.Add(entry.Kind);
        }
        await Assert
            .That(kinds)
            .IsEquivalentTo(
                [LogKind.Added, LogKind.Disabled],
                TUnit.Assertions.Enums.CollectionOrdering.Matching
            );
        await Assert.That(records.Seen).IsEmpty();
    }
}
