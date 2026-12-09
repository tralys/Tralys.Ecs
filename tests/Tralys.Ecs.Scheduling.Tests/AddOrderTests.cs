namespace Tralys.Ecs.Scheduling.Tests;

public sealed partial class AddOrderTests
{
    [System]
    sealed partial class Zeta(List<string> log) : SystemBase
    {
        protected override void OnRun(in RunContext context) => log.Add(nameof(Zeta));
    }

    [System]
    sealed partial class Alpha(List<string> log) : SystemBase
    {
        protected override void OnRun(in RunContext context) => log.Add(nameof(Alpha));
    }

    [Test]
    public async Task Timing_lists_systems_in_run_order_with_each_systems_own_sample()
    {
        using var world = Worlds.Create();
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Timed", [typeof(Early), typeof(Late)], [])
        );
        builder.Add(new Zeta([]), c => c.InSet<Late>());
        builder.Add(new Alpha([]), c => c.InSet<Early>());
        var schedule = builder.Build(world);

        schedule.RunSystem<Alpha>(new Tick(0));

        await Assert
            .That(schedule.Timing.ReadAll().Select(e => (e.System.Type, e.Sample.Runs)))
            .IsEquivalentTo(
                [((Type?)typeof(Alpha), 1L), (typeof(Zeta), 0L)],
                TUnit.Assertions.Enums.CollectionOrdering.Matching
            );
    }
}
