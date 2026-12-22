namespace Tralys.Ecs.Tests;

public sealed class ReparentTests
{
    [Test]
    public async Task A_typed_reparent_moves_only_a_child_that_stores_its_type()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var child = world.Create();
        world.Set(child, new Health { Value = 1 });

        await Assert
            .That(() => world.SetParent<Velocity>(child, parent))
            .Throws<InvalidOperationException>();
        await Assert.That(world.Parent(child).IsDefault).IsTrue();

        world.SetParent<Health>(child, parent);
        await Assert
            .That(() => world.ClearParent<Velocity>(child))
            .Throws<InvalidOperationException>();
        await Assert.That(world.Parent(child)).IsEqualTo(parent);

        world.ClearParent<Health>(child);
        await Assert.That(world.Parent(child).IsDefault).IsTrue();
    }

    [Test]
    public async Task A_recorded_reparent_that_closes_a_cycle_with_another_recorded_one_throws_at_the_call()
    {
        using var world = TestWorlds.Create();
        var a = world.Create();
        var b = world.Create();

        var threw = SecondCallThrows(world, a, b);

        await Assert.That(threw).IsTrue();
        await Assert.That(world.Parent(a)).IsEqualTo(b);
        await Assert.That(world.Parent(b).IsDefault).IsTrue();
    }

    [Test]
    public async Task A_reparent_onto_a_parent_with_a_waiting_child_keeps_call_order()
    {
        using var world = TestWorlds.Create();
        Entity waiting;
        using (world.BeginDelivery())
            waiting = world.Create();
        var parent = world.Create();
        var later = world.Create();

        world.SetParent(waiting, parent);
        world.SetParent(later, parent);
        world.Playback();

        await Assert
            .That(world.Children(parent).ToArray())
            .IsEquivalentTo([waiting, later], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    static bool SecondCallThrows(World world, Entity a, Entity b)
    {
        using var walk = world.BeginIteration();
        world.SetParent(a, b);
        try
        {
            world.SetParent(b, a);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        return false;
    }

    [Test]
    public async Task A_reparent_waits_behind_the_move_that_clears_its_cycle()
    {
        using var world = TestWorlds.Create();
        var top = world.Create();
        var middle = world.Create();
        world.SetParent(middle, top);
        var moved = world.Create();
        var bottom = world.Create();
        world.SetParent(moved, middle);
        world.SetParent(bottom, moved);

        using (world.BeginDelivery())
        {
            world.SetParent(moved, world.Create());
            world.SetParent(top, bottom);
        }
        world.Playback();

        await Assert.That(world.Parent(top)).IsEqualTo(bottom);
    }
}
