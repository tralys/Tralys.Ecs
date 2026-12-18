namespace Tralys.Ecs.Scheduling.Tests;

public sealed partial class RunSetAloneTests
{
    [System]
    sealed partial class Spawner : SystemBase
    {
        [Query(Parallel = true)]
        static void Spawn(in Score score, Commands commands) =>
            commands.Set(commands.Create(), new Spawned());

        protected override void OnRun(in RunContext context) => RunSpawn(context.World);
    }

    [System]
    sealed partial class Reaper : SystemBase
    {
        public Entity Target;

        protected override void OnRun(in RunContext context) => context.World.Destroy(Target);
    }

    [Query]
    static void Count(in Spawned spawned, [Arg] int[] count) => count[0]++;

    [Test]
    public async Task A_set_run_alone_plays_back_its_commands_and_finalises_its_destroys()
    {
        using var world = Worlds.Create();
        world.Set(world.Create(), new Score { Value = 1 });
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Alone", [typeof(Early), typeof(Late)], [])
        );
        builder.Add(new Spawner(), c => c.InSet<Late>());
        var reaper = new Reaper { Target = world.Create() };
        builder.Add(reaper, c => c.InSet<Late>());

        builder.Build(world).RunSet<Late>(new Tick(0));
        var count = new int[1];
        RunCount(world, count);

        await Assert
            .That((count[0], world.StateOf(reaper.Target)))
            .IsEqualTo((1, LifecycleState.Dead));
    }

    [SystemSet]
    sealed class Sowing;

    [SystemSet]
    sealed class Reaping;

    [
        Schedule,
        Set<Sowing>,
        Set<Reaping>,
        PlaybackPoint("Reap", After = typeof(Reaping), FinalizesDestroys = true)
    ]
    sealed partial class Harvest;

    [Test]
    public async Task A_set_run_alone_finalises_its_destroys_when_the_finalising_point_lies_outside_it()
    {
        using var world = Worlds.Create();
        var builder = new ScheduleBuilder<Tick>(Harvest.Declaration);
        var reaper = new Reaper { Target = world.Create() };
        builder.Add(reaper, c => c.InSet<Sowing>());

        builder.Build(world).RunSet<Sowing>(new Tick(0));

        await Assert.That(world.StateOf(reaper.Target)).IsEqualTo(LifecycleState.Dead);
    }
}
