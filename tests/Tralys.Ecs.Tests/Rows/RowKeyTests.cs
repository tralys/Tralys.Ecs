using Tralys.Ecs.RowKeyFixtures;

namespace Tralys.Ecs.Tests
{
    public sealed class RowKeyTests
    {
        [Test]
        public async Task A_row_key_field_named_value_takes_the_key_it_is_added_under()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();
            using (world.Rows<int, Glyph>(owner).EditOrAdd(5, out _)) { }

            await Assert.That(world.Rows<int, Glyph>(owner).TryGet(5, out _)).IsTrue();
        }

        [Test]
        public async Task Removing_a_middle_row_of_an_indexed_block_keeps_each_key_on_its_row()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();
            for (var slot = 0; slot < 12; slot++)
                world.TallyRows(owner).Set(new Tally { Slot = slot, Count = slot + 100 });

            world.TallyRows(owner).Remove(4);
            var found = Enumerable
                .Range(0, 12)
                .Select(slot => world.TallyRows(owner).TryGet(slot, out var row) ? row.Count : -1);

            await Assert
                .That(found)
                .IsEquivalentTo(
                    [100, 101, 102, 103, -1, 105, 106, 107, 108, 109, 110, 111],
                    TUnit.Assertions.Enums.CollectionOrdering.Matching
                );
        }
    }
}

namespace Tralys.Ecs.RowKeyFixtures
{
    [Rows]
    public partial struct Glyph
    {
        [RowKey]
        public int value;
        public int Ink;
    }
}
