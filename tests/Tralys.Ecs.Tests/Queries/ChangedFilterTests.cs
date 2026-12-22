namespace Tralys.Ecs.Tests;

public sealed partial class ChangedFilterTests
{
    [Query, Changed<Position>]
    static void Moved(Entity entity, [Arg] List<Entity> seen) => seen.Add(entity);

    [Test]
    public async Task A_write_after_a_changed_run_is_seen_by_the_next_run()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Position());
        RunMoved(world, []);

        world.Set(entity, new Position { X = 5 });
        var seen = new List<Entity>();
        RunMoved(world, seen);

        await Assert.That(seen).IsEquivalentTo([entity]);
    }

    [System]
    sealed partial class TwinChanged : SystemBase
    {
        public int First;
        public int Second;

        [Query, Changed<Health>]
        void CountFirst(in Health health) => First++;

        [Query, Changed<Health>]
        void CountSecond(in Health health) => Second++;

        protected override void OnRun(in RunContext context)
        {
            RunCountFirst(context.World);
            RunCountSecond(context.World);
        }
    }

    [Test]
    public async Task Two_changed_queries_of_equal_terms_in_one_system_each_see_a_change()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Health { Value = 1 });
        var system = new TwinChanged();

        system.Run(world);

        await Assert.That((system.First, system.Second)).IsEqualTo((1, 1));
    }

    struct CountChanged : IChunkKernel
    {
        public int Rows;

        public void Execute(ref ChunkView chunk)
        {
            foreach (var _ in chunk.Rows)
                Rows++;
        }
    }

    struct WriteAfterChangedRun(CachedQuery changed) : IChunkKernel
    {
        public void Execute(ref ChunkView chunk)
        {
            var health = chunk.Write<Health>();
            foreach (var row in chunk.Rows)
            {
                var nested = new CountChanged();
                changed.Run(ref nested);
                using var edit = health.Edit(row);
                edit.Value.Value++;
            }
        }
    }

    [Test]
    public async Task A_write_released_after_a_nested_changed_run_reaches_that_query_s_next_run()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Health { Value = 1 });
        var changed = world.Query(QueryDesc.Builder().Read<Health>().Changed<Health>().Build());
        var writer = world.Query(QueryDesc.Builder().Write<Health>().Build());

        int seen;
        using (world.BeginSystemRun(SystemId.Next()))
        {
            var first = new CountChanged();
            changed.Run(ref first);
            var kernel = new WriteAfterChangedRun(changed);
            writer.Run(ref kernel);
            var next = new CountChanged();
            changed.Run(ref next);
            seen = next.Rows;
        }

        await Assert.That(seen).IsEqualTo(1);
    }

    struct Spread(Entity from, Entity to, List<Entity> seen) : IChunkKernel
    {
        public void Execute(ref ChunkView chunk)
        {
            foreach (var row in chunk.Rows)
                Visit(chunk, row);
        }

        public readonly void Visit(in ChunkView chunk, int row)
        {
            var entity = chunk.Entities[row];
            seen.Add(entity);
            if (entity == from)
                chunk.world.Replace(to, new Health { Value = 7 });
        }
    }

    public enum RunForm
    {
        Serial,
        DepthOrdered,
        Enumerated,
    }

    [Test]
    [Arguments(RunForm.Serial)]
    [Arguments(RunForm.DepthOrdered)]
    [Arguments(RunForm.Enumerated)]
    public async Task What_a_changed_run_writes_is_seen_by_its_next_run(RunForm form)
    {
        using var world = TestWorlds.Create();
        var target = world.Create();
        var source = world.Create();
        world.Set(target, new Health { Value = 1 });
        world.Set(source, new Health { Value = 1 });
        var query = world.Query(QueryDesc.Builder().Changed<Health>().Build());
        Run(query, form, new Spread(default, default, []));
        world.Set(source, new Health { Value = 2 });

        var first = new List<Entity>();
        Run(query, form, new Spread(source, target, first));
        var second = new List<Entity>();
        Run(query, form, new Spread(default, default, second));

        await Assert.That(first).IsEquivalentTo([source]);
        await Assert.That(second).IsEquivalentTo([target]);
    }

    static void Run(CachedQuery query, RunForm form, Spread kernel)
    {
        switch (form)
        {
            case RunForm.Serial:
                query.Run(ref kernel);
                break;
            case RunForm.DepthOrdered:
                query.RunDepthOrdered(ref kernel);
                break;
            case RunForm.Enumerated:
                foreach (var chunk in query)
                foreach (var row in chunk.Rows)
                    kernel.Visit(chunk, row);
                break;
        }
    }

    [Query(Parallel = true), Changed<Health>]
    static void Raise(ref Health health, [Arg] int to) => health.Value = to;

    [Test]
    public async Task What_a_parallel_changed_run_writes_is_seen_by_its_next_run()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Health { Value = 1 });

        RunRaise(world, 2);
        RunRaise(world, 3);

        await Assert.That(world.Get<Health>(entity).Value).IsEqualTo(3);
    }

    struct RunsItself(CachedQuery query) : IChunkKernel
    {
        public void Execute(ref ChunkView chunk)
        {
            chunk.world.Replace(chunk.Entities[0], new Health { Value = 7 });
            var nested = new CountChanged();
            query.Run(ref nested);
        }
    }

    [Test]
    public async Task A_run_that_ran_its_own_query_inside_keeps_what_the_inner_one_consumed()
    {
        using var world = TestWorlds.Create();
        world.Set(world.Create(), new Health { Value = 1 });
        var query = world.Query(QueryDesc.Builder().Changed<Health>().Build());
        var outer = new RunsItself(query);

        query.Run(ref outer);

        await Assert.That(query.Count()).IsEqualTo(0);
    }
}
