namespace Tralys.Ecs.Tests;

public sealed partial class RefWriteReindexTests
{
    [Query]
    static void Renumber(ref Badge badge, [Arg] int current, [Arg] int next)
    {
        if (badge.Number == current)
            badge.Number = next;
    }

    [Query]
    static void ReplaceAndRestore(World world, Entity entity, ref Badge badge)
    {
        var original = badge;
        world.Replace(entity, new Badge { Number = 5 });
        badge = original;
    }

    [Test]
    public async Task A_query_ref_spanning_another_write_of_its_key_indexes_its_final_value()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Badge { Number = 1 });

        RunReplaceAndRestore(world);
        world.BadgeByNumber().TryGet(1, out var holder);

        await Assert.That((holder, world.BadgeByNumber().Contains(5))).IsEqualTo((entity, false));
    }

    [Test]
    public async Task A_key_written_through_a_query_ref_in_an_untracked_scope_still_moves_its_entry()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Badge { Number = 1 });

        using (world.Untracked())
            RunRenumber(world, 1, 4);
        world.BadgeByNumber().TryGet(4, out var holder);

        await Assert.That(holder).IsEqualTo(entity);
        await Assert.That(world.BadgeByNumber().Contains(1)).IsFalse();
    }

    [Test]
    public async Task An_edit_spanning_another_write_of_its_key_indexes_its_final_value()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Badge { Number = 1 });

        using (var edit = world.Edit<Badge>(entity))
        {
            world.Replace(entity, new Badge { Number = 5 });
            edit.Value.Number = 1;
        }
        world.BadgeByNumber().TryGet(1, out var holder);

        await Assert.That((holder, world.BadgeByNumber().Contains(5))).IsEqualTo((entity, false));
    }
}
