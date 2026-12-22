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

    [Query, With<Npc>]
    static void ReaddUntracked(World world, [Arg] Entity target)
    {
        using (world.Untracked())
        {
            world.Remove<Health>(target);
            world.Set(target, new Health { Value = 5 });
        }
        RunHeal(world);
    }

    [Query(Parallel = true)]
    static void Heal(ref Health health) => health.Value += 10;

    [Test]
    public async Task A_tracked_parallel_write_to_a_value_recorded_untracked_is_a_change()
    {
        using var world = TestWorlds.Create();
        world.Add<Npc>(world.Create());
        var entity = world.Create();
        world.Set(entity, new Health { Value = 1 });
        var before = world.Changes.VersionOf<Health>(entity);

        RunReaddUntracked(world, entity);

        await Assert.That(world.Get<Health>(entity).Value).IsEqualTo(15);
        await Assert.That(world.Changes.VersionOf<Health>(entity)).IsGreaterThan(before);
    }
}
