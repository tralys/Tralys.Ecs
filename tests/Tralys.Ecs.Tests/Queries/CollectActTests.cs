namespace Tralys.Ecs.Tests;

public sealed class CollectActTests
{
    [Test]
    public async Task An_entry_destroyed_by_an_earlier_entrys_act_is_not_acted_on()
    {
        using var world = TestWorlds.Create();
        var reaper = new Reaper { Killer = world.Create(), Victim = world.Create() };
        world.Set(reaper.Killer, new Health { Value = 0 });
        world.Set(reaper.Victim, new Health { Value = 0 });

        reaper.RunSpent(world);

        await Assert.That(reaper.Acted).IsEquivalentTo([reaper.Killer]);
    }

    [Test]
    public async Task A_throwing_act_leaves_no_entries_for_the_next_run()
    {
        using var world = TestWorlds.Create();
        var reaper = new Reaper();
        var entity = world.Create();
        world.Set(entity, new Health { Value = 1 });

        await Assert.That(() => reaper.RunBelow(world, 5)).Throws<InvalidOperationException>();
        reaper.RunBelow(world, 0);

        await Assert.That(reaper.Acted).IsEquivalentTo([entity]);
    }

    [Test]
    public async Task An_entry_its_predicate_destroyed_is_not_acted_on_when_the_walk_cannot_apply()
    {
        using var world = TestWorlds.Create();
        var doomed = world.Create();
        world.Set(doomed, new Health { Value = 0 });
        var reaper = new SelfReaper();

        using (world.Batch(world.Create()))
            reaper.RunDoom(world);

        await Assert.That(reaper.Acted).IsEmpty();
    }

    [Test]
    public async Task An_act_parameter_named_as_an_entity_arg_takes_the_argument()
    {
        using var world = TestWorlds.Create();
        var attacker = world.Create();
        var victim = world.Create();
        world.Set(victim, new Health { Value = 1 });
        var fight = new Fight();

        fight.RunHurt(world, attacker);

        await Assert.That(fight.Hits).IsEquivalentTo([(victim, attacker)]);
    }
}

sealed partial class Fight
{
    public readonly List<(Entity Victim, Entity Attacker)> Hits = [];

    [Collect(Act = nameof(Hit))]
    internal static bool Hurt(in Health health, [Arg] Entity attacker) => health.Value > 0;

    void Hit(Entity victim, Entity attacker) => Hits.Add((victim, attacker));
}

sealed partial class SelfReaper
{
    public readonly List<Entity> Acted = [];

    [Collect(Act = nameof(Note))]
    internal static bool Doom(World world, Entity entity, in Health health)
    {
        world.Destroy(entity);
        return health.Value == 0;
    }

    void Note(Entity entity) => Acted.Add(entity);
}

sealed partial class Reaper
{
    public readonly List<Entity> Acted = [];
    public Entity Killer;
    public Entity Victim;

    [Collect(Act = nameof(Kill))]
    internal static bool Spent(in Health health) => health.Value == 0;

    void Kill(WorldEntity entity)
    {
        Acted.Add(entity.Entity);
        if (entity.Entity == Killer)
            entity.World.Destroy(Victim);
    }

    [Collect(Act = nameof(Explode))]
    internal static bool Below(in Health health, [Arg] int threshold) => health.Value < threshold;

    void Explode(Entity entity)
    {
        Acted.Add(entity);
        throw new InvalidOperationException("boom");
    }

    [Test]
    public async Task An_act_may_run_another_collect_of_equal_terms()
    {
        using var world = TestWorlds.Create();
        var first = world.Create();
        var second = world.Create();
        world.Set(first, new Health { Value = 0 });
        world.Set(second, new Health { Value = 0 });
        var chain = new Chain();

        chain.RunOuter(world);

        await Assert.That(chain.Inner).IsEquivalentTo([first, second, first, second]);
        await Assert.That(chain.Outer).IsEquivalentTo([first, second]);
    }
}

sealed partial class Chain
{
    public readonly List<Entity> Outer = [];
    public readonly List<Entity> Inner = [];

    [Collect(Act = nameof(ActOuter))]
    internal static bool IsOuter(in Health health) => health.Value == 0;

    internal void RunOuter(World world) => RunIsOuter(world);

    void ActOuter(WorldEntity entity)
    {
        Outer.Add(entity.Entity);
        RunIsInner(entity.World);
    }

    [Collect(Act = nameof(ActInner))]
    internal static bool IsInner(in Health health) => health.Value == 0;

    void ActInner(Entity entity) => Inner.Add(entity);
}
