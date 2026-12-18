using Tralys.Ecs.RowKeyFixtures;
using Tralys.Ecs.Tests;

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

        [Test]
        public async Task A_row_with_a_null_key_is_refused_before_anything_is_stored()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();

            await Assert
                .That(() => world.Rows<string, Alias>(owner).Set(new Alias()))
                .Throws<ArgumentException>();
            await Assert.That(world.Rows<string, Alias>(owner).Count).IsEqualTo(0);
        }

        [Test]
        public async Task A_row_whose_key_hash_throws_in_the_reverse_index_is_refused_before_anything_is_stored()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();

            await Assert
                .That(() =>
                    world.Rows<Ticket, Visa>(owner).Set(new Visa { Number = new Ticket(-1) })
                )
                .Throws<ApplicationException>();
            await Assert.That(world.Rows<Ticket, Visa>(owner).Count).IsEqualTo(0);
        }

        [Test]
        public async Task A_row_whose_key_throws_on_its_way_out_of_the_reverse_index_is_still_removed()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();
            world.Rows<Token, Pennant>(owner).Set(new Pennant { Id = new Token(-1) });

            world.Rows<Token, Pennant>(owner).Clear();

            await Assert.That(world.Rows<Token, Pennant>(owner).Count).IsEqualTo(0);
        }

        [Test]
        public async Task A_stored_key_whose_hash_throws_leaves_its_block_to_a_scan()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();
            world.Rows<Ticket, Docket>(owner).Set(new Docket { Number = new Ticket(-1) });
            for (var number = 0; number < 8; number++)
                world.Rows<Ticket, Docket>(owner).Set(new Docket { Number = new Ticket(number) });

            await Assert.That(world.Rows<Ticket, Docket>(owner).Contains(new Ticket(7))).IsTrue();
        }

        [Test]
        public async Task An_edit_whose_key_comparison_throws_restores_the_row()
        {
            using var world = TestWorlds.Create();
            var owner = world.Create();
            world.Rows<Token, Pennant>(owner).Set(new Pennant { Id = new Token(1) });

            await Assert
                .That(() =>
                {
                    using var edit = world.Rows<Token, Pennant>(owner).Edit(new Token(1));
                    edit.Value.Id = new Token(-1);
                })
                .Throws<ApplicationException>();
            await Assert.That(world.Rows<Token, Pennant>(owner).Contains(new Token(1))).IsTrue();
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

    [Rows(ReverseKeyIndex = true)]
    public partial struct Alias
    {
        [RowKey]
        public string Name;
    }

    [Rows(ReverseKeyIndex = true)]
    public partial struct Visa
    {
        [RowKey]
        public Ticket Number;
    }

    [Rows(ReverseKeyIndex = true)]
    public partial struct Pennant
    {
        [RowKey]
        public Token Id;
    }

    [Rows]
    public partial struct Docket
    {
        [RowKey]
        public Ticket Number;
    }
}
