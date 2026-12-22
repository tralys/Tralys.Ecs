namespace Tralys.Ecs.Tests;

public sealed partial class PropagationTests
{
    [Query]
    static void Empower(ref Stats stats) => stats.Power++;

    [Test]
    public async Task A_value_write_below_a_root_raises_its_descendant_version()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var child = world.Create();
        world.Set(child, new Stats { Power = 1 });
        world.SetParent(child, root);
        var before = world.Changes.DescendantVersionOf(root);

        world.AdvanceVersion();
        world.Set(child, new Stats { Power = 5 });

        await Assert.That(world.Changes.DescendantVersionOf(root)).IsGreaterThan(before);
    }

    [Test]
    public async Task A_value_written_through_a_query_ref_below_a_root_raises_its_descendant_version()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var child = world.Create();
        world.Set(child, new Stats { Power = 1 });
        world.SetParent(child, root);
        var before = world.Changes.DescendantVersionOf(root);

        world.AdvanceVersion();
        RunEmpower(world);

        await Assert.That(world.Changes.DescendantVersionOf(root)).IsGreaterThan(before);
    }

    [Test]
    public async Task Every_change_to_what_queries_see_of_a_descendant_raises_its_ancestors_descendant_version()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var middle = world.Create();
        var leaf = world.Create();
        world.SetParent(middle, root);
        world.SetParent(leaf, middle);
        var missed = new List<string>();

        void Expect(string change, Entity ancestor, Action act)
        {
            world.AdvanceVersion();
            var before = world.Changes.DescendantVersionOf(ancestor);
            act();
            if (world.Changes.DescendantVersionOf(ancestor) <= before)
                missed.Add(change);
        }

        void Recorded(Action<Commands> act)
        {
            var buffer = world.RentBuffer(world.runSequence, 0);
            act(buffer.Commands);
            world.Submit(buffer);
            world.Playback(finalizeDestroys: false);
        }

        Expect("destroy", root, () => world.Destroy(leaf));
        Expect("cancel", root, () => world.CancelDestroy(leaf));
        Expect("recorded destroy", root, () => Recorded(commands => commands.Destroy(leaf)));
        Expect("recorded cancel", root, () => Recorded(commands => commands.CancelDestroy(leaf)));
        Expect("detach", root, () => world.Detach(leaf));
        Expect("recorded reattach", root, () => Recorded(commands => commands.Reattach(leaf)));
        Expect("child disabled through its parent", middle, () => world.Add<Disabled>(middle));
        Expect("child dying through its parent", middle, () => world.Destroy(middle));

        await Assert.That(missed).IsEmpty();
    }

    [Test]
    public async Task Relating_a_source_raises_its_related_version()
    {
        using var world = TestWorlds.Create();
        var source = world.Create();
        var target = world.Create();
        var before = world.Changes.RelatedVersionOf<Follows>(source);

        world.AdvanceVersion();
        world.Relate(source, target, new Follows());

        await Assert.That(world.Changes.RelatedVersionOf<Follows>(source)).IsGreaterThan(before);
    }

    [Test]
    public async Task Relating_inside_untracked_leaves_the_related_version()
    {
        using var world = TestWorlds.Create();
        var source = world.Create();
        var target = world.Create();
        var before = world.Changes.RelatedVersionOf<Follows>(source);

        world.AdvanceVersion();
        using (world.Untracked())
            world.Relate(source, target, new Follows());

        await Assert.That(world.Changes.RelatedVersionOf<Follows>(source)).IsEqualTo(before);
    }

    [Test]
    public async Task Removing_a_propagating_component_below_a_root_raises_its_descendant_version()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var immediate = world.Create();
        var recorded = world.Create();
        foreach (var child in (Entity[])[immediate, recorded])
        {
            world.Set(child, new Stats());
            world.SetParent(child, root);
        }

        world.AdvanceVersion();
        var before = world.Changes.DescendantVersionOf(root);
        world.Remove<Stats>(immediate);
        var afterImmediate = world.Changes.DescendantVersionOf(root);
        world.AdvanceVersion();
        var buffer = world.RentBuffer(world.runSequence, 0);
        buffer.Commands.Remove<Stats>(recorded);
        world.Submit(buffer);
        world.Playback(finalizeDestroys: false);

        await Assert
            .That(
                (afterImmediate > before, world.Changes.DescendantVersionOf(root) > afterImmediate)
            )
            .IsEqualTo((true, true));
    }

    [Test]
    public async Task A_recorded_removal_raises_its_ancestors_though_the_component_is_added_back_untracked()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var child = world.Create();
        world.Set(child, new Stats { Power = 1 });
        world.SetParent(child, root);
        world.AdvanceVersion();
        var before = world.Changes.DescendantVersionOf(root);

        using (world.BeginDelivery())
        {
            world.Remove<Stats>(child);
            using (world.Untracked())
                world.Set(child, new Stats { Power = 2 });
        }
        world.Playback();

        await Assert.That(world.Changes.DescendantVersionOf(root)).IsGreaterThan(before);
    }

    [Test]
    public async Task Moves_detaches_and_destroys_inside_untracked_leave_the_descendant_version()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var child = world.Create();
        world.SetParent(child, root);
        var leaf = world.Create();
        world.SetParent(leaf, child);
        world.AdvanceVersion();
        var before = world.Changes.DescendantVersionOf(root);

        void Change()
        {
            using var untracked = world.Untracked();
            world.SetParent(world.Create(), root);
            world.Add<Disabled>(child);
            world.Detach(child);
            world.Destroy(child);
        }

        Change();
        var immediate = world.Changes.DescendantVersionOf(root);
        using (world.Untracked())
        {
            world.CancelDestroy(child);
            world.Reattach(child);
            world.Remove<Disabled>(child);
        }
        using (world.BeginDelivery())
            Change();
        world.Playback(finalizeDestroys: false);
        var recorded = world.Changes.DescendantVersionOf(root);
        world.Playback();

        await Assert
            .That((immediate, recorded, world.Changes.DescendantVersionOf(root)))
            .IsEqualTo((before, before, before));
    }

    [Test]
    public async Task A_write_below_an_untracked_move_reaches_the_parent_it_joined()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        var child = world.Create();
        var leaf = world.Create();
        world.SetParent(leaf, child);
        var before = world.Changes.DescendantVersionOf(root);
        world.Set(leaf, new Stats { Power = 1 });

        using (world.Untracked())
            world.SetParent(child, root);
        world.Set(leaf, new Stats { Power = 2 });

        await Assert.That(world.Changes.DescendantVersionOf(root)).IsGreaterThan(before);
    }

    [Test]
    public async Task A_recorded_write_raises_the_parent_its_entity_has_after_the_moves_recorded_before_it()
    {
        using var world = TestWorlds.Create();
        var left = world.Create();
        var joined = world.Create();
        var child = world.Create();
        world.SetParent(child, left);
        world.AdvanceVersion();
        var before = (
            world.Changes.DescendantVersionOf(left),
            world.Changes.DescendantVersionOf(joined)
        );

        using (world.BeginIteration())
        {
            using (world.Untracked())
                world.SetParent(child, joined);
            world.Set(child, new Stats { Power = 1 });
        }

        await Assert.That(world.Changes.DescendantVersionOf(left)).IsEqualTo(before.Item1);
        await Assert.That(world.Changes.DescendantVersionOf(joined)).IsGreaterThan(before.Item2);
    }

    sealed class Reassigns(Entity owned, Entity owner) : IDestroyObserver
    {
        public void OnDestroy(in ObserverContext context, Entity entity)
        {
            using var untracked = context.World.Untracked();
            context.World.Relate(owned, owner, new OwnedBy());
        }
    }

    [Test]
    public async Task An_untracked_edge_that_lands_after_its_target_is_gone_leaves_the_related_version()
    {
        using var world = TestWorlds.Create();
        var owned = world.Create();
        world.Relate(owned, world.Create(), new OwnedBy());
        var owner = world.Create();
        world.Observers.OnDestroy(new Reassigns(owned, owner));
        var before = world.Changes.RelatedVersionOf<OwnedBy>(owned);

        world.Destroy(owner);
        world.Playback();

        await Assert.That(world.Targets<OwnedBy>(owned).Count).IsEqualTo(0);
        await Assert.That(world.Changes.RelatedVersionOf<OwnedBy>(owned)).IsEqualTo(before);
    }
}
