namespace Tralys.Ecs.Tests;

public sealed partial class ScopedParallelRunTests
{
    [Query(Parallel = true)]
    static void Reap(Entity entity, in Health health, Commands commands) =>
        commands.Remove<Health>(entity);

    [Test]
    public async Task A_scoped_run_of_a_parallel_body_records_its_commands_for_the_next_playback()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Health { Value = 1 });

        RunReapFor(world, entity);
        var before = world.Has<Health>(entity);
        world.Playback();

        await Assert.That((before, world.Has<Health>(entity))).IsEqualTo((true, false));
    }
}
