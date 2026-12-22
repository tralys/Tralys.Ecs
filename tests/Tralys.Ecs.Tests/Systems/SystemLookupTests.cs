namespace Tralys.Ecs.Tests;

public sealed partial class SystemLookupTests
{
    [System]
    sealed partial class Medic : SystemBase
    {
        Lookup<Health> health;
        public int Total;

        [Query]
        internal void Tally(Entity entity, in Position position) =>
            Total += health.Get(entity).Value;

        protected override void OnRun(in RunContext context) => RunTally(context.World);
    }

    [Test]
    public async Task A_system_query_runner_called_on_its_own_reads_through_lookups_bound_to_the_world_it_runs_on()
    {
        using var first = TestWorlds.Create();
        using var second = TestWorlds.Create();
        Seed(first, 1);
        Seed(second, 10);
        var medic = new Medic();

        medic.Run(first);
        medic.RunTally(second);

        await Assert.That(medic.Total).IsEqualTo(11);
    }

    abstract class Ward
    {
        protected Lookup<Health> health;
    }

    sealed partial class Rounds : Ward
    {
        public int Total;

        [Query]
        internal void Visit(Entity entity, in Position position) =>
            Total += health.Get(entity).Value;
    }

    [Test]
    public async Task A_query_host_reads_through_a_lookup_its_base_class_declares()
    {
        using var world = TestWorlds.Create();
        Seed(world, 3);
        var rounds = new Rounds();

        rounds.RunVisit(world);

        await Assert.That(rounds.Total).IsEqualTo(3);
    }

    static void Seed(World world, int health)
    {
        var entity = world.Create();
        world.Set(entity, new Position());
        world.Set(entity, new Health { Value = health });
    }
}
