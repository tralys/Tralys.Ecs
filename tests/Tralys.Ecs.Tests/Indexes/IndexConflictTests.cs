namespace Tralys.Ecs.Tests;

public sealed partial class IndexConflictTests
{
    [Query(Parallel = true)]
    static void Respawn(Entity entity, in Serial serial, Commands commands)
    {
        var spawned = commands.Create();
        commands.Set(spawned, new Serial { Code = serial.Code });
        commands.Destroy(entity);
    }

    [Query]
    static void TakeCode(Entity entity, ref Serial serial, [Arg] int code, [Arg] Entity failing)
    {
        if (entity == failing)
            throw new ApplicationException("the body failed");
        serial.Code = code;
    }

    [Query(Parallel = true)]
    static void Renumber(Entity entity, ref Stub stub, [Arg] Entity failing, Commands commands)
    {
        stub.Id = new Ticket(entity == failing ? -1 : 5);
        commands.Add<Npc>(entity);
    }

    [Test]
    public async Task A_key_whose_hash_throws_as_a_parallel_run_reindexes_drops_none_of_the_run()
    {
        using var world = TestWorlds.Create();
        var failing = world.Create();
        world.Set(failing, new Stub { Id = new Ticket(1) });
        var other = world.Create();
        world.Set(other, new Stub { Id = new Ticket(2) });

        await Assert.That(() => RunRenumber(world, failing)).Throws<ApplicationException>();
        world.Playback();
        world.StubById().TryGet(new Ticket(5), out var holder);

        await Assert.That(holder).IsEqualTo(other);
        await Assert.That(world.Has<Npc>(failing) && world.Has<Npc>(other)).IsTrue();
    }

    [Test]
    public async Task A_conflict_from_CancelDestroy_is_thrown_after_its_children_are_restored()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        world.Set(parent, new Serial { Code = 1 });
        var child = world.Create();
        world.Set(child, new Lot { Code = 7 });
        world.SetParent(child, parent);
        world.Destroy(parent);
        var respawned = world.Create();
        world.Set(respawned, new Serial { Code = 1 });

        IndexConflictException? conflict = null;
        try
        {
            world.CancelDestroy(parent);
        }
        catch (IndexConflictException error)
        {
            conflict = error;
        }
        world.LotByCode().TryGet(7, out var restored);

        await Assert.That(conflict?.Holder).IsEqualTo(parent);
        await Assert.That(conflict?.Incoming).IsEqualTo(respawned);
        await Assert.That(restored).IsEqualTo(child);
    }

    [Test]
    public async Task A_conflict_is_thrown_together_with_a_finalisation_failure_of_the_same_playback()
    {
        using var world = TestWorlds.Create();
        var ship = world.Create();
        var crew = world.Create();
        world.Relate(crew, ship, new CrewOf());
        world.Destroy(ship);
        world.Relate(world.Create(), crew, new Escorts());
        world.Set(world.Create(), new Serial { Code = 1 });
        var rival = world.Create();
        var buffer = world.RentBuffer(1, 0);
        buffer.Commands.Set(rival, new Serial { Code = 1 });
        world.Submit(buffer);

        AggregateException? failure = null;
        try
        {
            world.Playback();
        }
        catch (AggregateException error)
        {
            failure = error;
        }

        await Assert
            .That(failure?.InnerExceptions.Select(e => e.GetType()).ToArray())
            .IsEquivalentTo([typeof(TargetPolicyException), typeof(IndexConflictException)]);
    }

    [Test]
    public async Task A_key_handed_to_a_respawn_within_one_playback_is_no_conflict()
    {
        using var world = TestWorlds.Create();
        var original = world.Create();
        world.Set(original, new Serial { Code = 42 });

        RunRespawn(world);
        world.Playback();
        world.SerialByCode().TryGet(42, out var holder);

        await Assert.That(holder).IsNotEqualTo(original);
        await Assert.That(world.StateOf(holder)).IsEqualTo(LifecycleState.Alive);
    }

    [Test]
    public async Task A_walk_that_throws_while_commands_wait_throws_its_conflict_with_the_fault()
    {
        using var world = TestWorlds.Create();
        var waiting = world.Create();
        using (world.BeginDelivery())
            world.Set(waiting, new Health { Value = 1 });
        world.Set(world.Create(), new Serial { Code = 1 });
        world.Set(world.Create(), new Serial { Code = 2 });
        var failing = world.Create();
        world.Set(failing, new Serial { Code = 3 });

        Exception? thrown = null;
        try
        {
            RunTakeCode(world, 1, failing);
        }
        catch (Exception error)
        {
            thrown = error;
        }

        await Assert
            .That(
                (thrown as AggregateException)?.InnerExceptions.Select(e => e.GetType()).ToArray()
            )
            .IsEquivalentTo([typeof(ApplicationException), typeof(IndexConflictException)]);
        await Assert.That(() => world.Set(world.Create(), new Position())).ThrowsNothing();
    }

    [Test]
    public async Task A_write_in_a_walk_throws_its_key_failure_and_the_walk_s_close_its_conflict()
    {
        using var world = TestWorlds.Create();
        world.Set(world.Create(), new Fuse { Code = 1 });
        var rival = world.Create();
        world.Set(rival, new Position());

        Exception? thrown = null;
        Exception? closing = null;
        try
        {
            foreach (var chunk in world.Query(QueryDesc.Builder().Read<Position>().Build()))
            {
                try
                {
                    world.Set(rival, new Fuse { Code = 1, Lit = true });
                }
                catch (Exception error)
                {
                    thrown = error;
                }
            }
        }
        catch (Exception error)
        {
            closing = error;
        }

        await Assert.That(thrown).IsTypeOf<ApplicationException>();
        await Assert
            .That(
                (closing as AggregateException)?.InnerExceptions.Select(e => e.GetType()).ToArray()
            )
            .IsEquivalentTo([typeof(ApplicationException), typeof(IndexConflictException)]);
    }

    [Query]
    static void ShiftCode(World world, ref Serial serial, [Arg] Entity beside)
    {
        serial.Code++;
        world.Set(beside, new Velocity { X = serial.Code });
    }

    [Test]
    public async Task A_write_in_a_walk_does_not_throw_the_conflict_a_later_row_clears()
    {
        using var world = TestWorlds.Create();
        var first = world.Create();
        world.Set(first, new Serial { Code = 1 });
        world.Set(world.Create(), new Serial { Code = 2 });

        RunShiftCode(world, world.Create());
        world.SerialByCode().TryGet(2, out var holder);

        await Assert.That(holder).IsEqualTo(first);
    }

    [Query]
    static void LightFuse(World world, ref Fuse fuse, [Arg] Entity beside, [Arg] List<bool> wrote)
    {
        if (!fuse.Lit)
            world.Set(beside, new Velocity { X = 1 });
        wrote.Add(true);
        fuse.Lit = true;
    }

    [Test]
    public async Task A_write_in_a_walk_does_not_throw_the_key_failure_another_row_s_ref_left()
    {
        using var world = TestWorlds.Create();
        world.Set(world.Create(), new Fuse { Code = 1 });
        world.Set(world.Create(), new Fuse { Code = 2 });
        var wrote = new List<bool>();

        await Assert
            .That(() => RunLightFuse(world, world.Create(), wrote))
            .Throws<AggregateException>();
        await Assert.That(wrote.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_key_passes_to_an_heir_while_its_holder_s_destroy_waits()
    {
        using var world = TestWorlds.Create();
        var original = world.Create();
        world.Set(original, new Serial { Code = 42 });
        var heir = world.Create();

        using (world.Batch(original))
        {
            world.Destroy(original);
            world.Set(heir, new Serial { Code = 42 });
        }
        world.SerialByCode().TryGet(42, out var holder);

        await Assert.That(holder).IsEqualTo(heir);
    }

    struct TakesSerial(World world, Entity entity, int code) : IComponentVisitor
    {
        public void Visit<T>(ComponentDescriptor descriptor, in T value)
            where T : struct => world.Set(entity, new Serial { Code = code });
    }

    [Test]
    public async Task A_visitor_s_conflict_is_thrown_as_the_visit_ends()
    {
        using var world = TestWorlds.Create();
        world.Set(world.Create(), new Serial { Code = 1 });
        var entity = world.Create();
        world.Set(entity, new Serial { Code = 2 });

        await Assert
            .That(() =>
            {
                var visitor = new TakesSerial(world, entity, 1);
                world.Introspection.VisitEntity(entity, ref visitor);
            })
            .Throws<IndexConflictException>();
    }
}

public readonly struct Ticket(int number) : IEquatable<Ticket>
{
    public readonly int Number = number;

    public bool Equals(Ticket other) => Number == other.Number;

    public override bool Equals(object? obj) => obj is Ticket other && Equals(other);

    public override int GetHashCode() =>
        Number >= 0 ? Number : throw new ApplicationException("the key's hash failed");
}

[Component, UniqueIndex(nameof(Id))]
public partial struct Stub
{
    public Ticket Id;
}
