namespace Tralys.Ecs.Tests;

public sealed class WorldDiffTests
{
    [Test]
    public async Task Worlds_pair_live_entities_by_handle_order_and_report_the_value_that_differs()
    {
        using var left = TestWorlds.Create();
        using var right = TestWorlds.Create();
        Build(left, x: 2);
        Build(right, x: 3);
        left.Destroy(left.Create());

        var differences = WorldDiff.Compare(left, right);

        await Assert
            .That(differences.Select(d => (d.Kind, d.Position, d.Type?.Name)))
            .IsEquivalentTo([
                (DifferenceKind.ValueDiffers, 1, (string?)left.Registry.Get<Position>().Name),
            ]);
    }

    static void Build(World world, float x)
    {
        var moving = world.Create();
        world.Set(moving, new Position());
        world.Set(moving, new Velocity());
        world.Set(world.Create(), new Position { X = x });
    }
}
