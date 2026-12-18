namespace Tralys.Ecs.Tests;

public sealed class EntityWatchTests
{
    [Test]
    public async Task The_first_poll_after_a_reset_reports_a_present_component_as_changed()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        using (world.Untracked())
            world.Set(entity, new Health { Value = 1 });
        var snapshot = world.Snapshot();
        var watch = new EntityWatch<Health>(entity);
        watch.Poll(world);
        world.Set(entity, new Health { Value = 2 });
        watch.Poll(world);

        world.Reset(snapshot);

        await Assert.That(watch.Poll(world)).IsEqualTo(WatchResult.Changed);
    }

    [Test]
    public async Task A_write_after_a_poll_at_the_same_version_reads_as_changed()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        var watch = new EntityWatch<Health>(entity);

        world.Set(entity, new Health { Value = 1 });
        var first = watch.Poll(world);
        world.Set(entity, new Health { Value = 2 });
        var second = watch.Poll(world);

        await Assert.That((first, second)).IsEqualTo((WatchResult.Changed, WatchResult.Changed));
    }
}
