namespace Tralys.Ecs.Tests;

public sealed class FoldLogTests
{
    sealed class IgnoresAdds : IAddObserver<Burning>
    {
        public void OnAdd(in ObserverContext context, Entity entity, in Burning value) { }
    }

    [Test]
    public async Task Remove_add_remove_of_an_existing_component_folds_to_one_removal()
    {
        using var world = TestWorlds.Logged();
        var entity = world.Create();
        world.Set(entity, new Burning { Ticks = 1 });
        world.Observers.OnAdd(new IgnoresAdds());
        var tail = new LogTail(world);

        using (world.BeginDelivery())
        {
            world.Remove<Burning>(entity);
            world.Set(entity, new Burning { Ticks = 2 });
            world.SetEnabled<Burning>(entity, false);
            world.Remove<Burning>(entity);
        }
        world.Playback();

        var kinds = new List<LogKind>();
        foreach (var entry in tail.Read())
        {
            if (entry.Is<Burning>())
                kinds.Add(entry.Kind);
        }

        await Assert.That(world.Has<Burning>(entity)).IsFalse();
        await Assert.That(kinds).IsEquivalentTo([LogKind.Removed]);
    }
}
