using System.Globalization;

namespace Tralys.Ecs.Tests;

[Component]
[UniqueIndex(nameof(Text))]
[UniqueIndex(nameof(Text), PerParent = true, Name = "ByTextUnderParent")]
[UniqueIndex(KeyFrom = nameof(TextOf))]
public partial struct Nickname
{
    public string Text;

    static bool TextOf(in Nickname nickname, out string text)
    {
        text = nickname.Text;
        return true;
    }
}

[Component, OrderedIndex(nameof(Text))]
public partial struct Heading
{
    public string Text;
}

[Component, OrderedIndex(KeyFrom = nameof(RankOf))]
public partial struct Ranked
{
    public int Tier;
    public string Name;

    static (int, (string, int)?) RankOf(in Ranked ranked) => (ranked.Tier, (ranked.Name, 0));
}

public readonly struct Token(int number) : IEquatable<Token>, IComparable<Token>
{
    public readonly int Number = number;

    public bool Equals(Token other) =>
        Number >= 0 && other.Number >= 0
            ? Number == other.Number
            : throw new ApplicationException("the key's Equals failed");

    public override bool Equals(object? obj) => obj is Token other && Equals(other);

    public override int GetHashCode() => Number;

    public int CompareTo(Token other) =>
        Number >= 0 && other.Number >= 0
            ? Number.CompareTo(other.Number)
            : throw new ApplicationException("the key's order failed");
}

[Component, UniqueIndex(nameof(Id))]
public partial struct Pass
{
    public Token Id;
}

[Component, OrderedIndex(nameof(Rank))]
public partial struct Berth
{
    public Token Rank;
}

public sealed class Latch(int number) : IEquatable<Latch>, IComparable<Latch>
{
    public readonly int Number = number;
    public bool Broken;

    public bool Equals(Latch? other) =>
        Broken || other?.Broken == true
            ? throw new ApplicationException("the key's Equals failed")
            : other is not null && Number == other.Number;

    public override bool Equals(object? obj) => obj is Latch other && Equals(other);

    public override int GetHashCode() =>
        Broken ? throw new ApplicationException("the key's hash failed") : Number;

    public int CompareTo(Latch? other) =>
        Broken || other?.Broken == true
            ? throw new ApplicationException("the key's order failed")
            : Number.CompareTo(other?.Number ?? int.MinValue);
}

[Component, OrderedIndex(nameof(Key))]
public partial struct Clasp
{
    public Latch Key;
}

public sealed class IndexKeyTests
{
    [Test]
    public async Task A_null_reference_key_leaves_its_entity_out_of_the_index()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(world.Create(), new Nickname());

        world.Set(entity, new Nickname());
        world.Set(entity, new Nickname { Text = "ada" });
        var holder = world.NicknameByText().Get("ada");
        world.Set(entity, new Nickname());
        world.Destroy(entity);
        world.Playback();

        await Assert.That(holder).IsEqualTo(entity);
    }

    [Test]
    public async Task A_key_that_throws_in_playback_leaves_its_entity_out_and_the_rest_applied()
    {
        using var world = TestWorlds.Create();
        var fuse = world.Create();
        var child = world.Create();
        world.Set(fuse, new Fuse());
        var buffer = world.RentBuffer(world.runSequence, 0);
        buffer.Commands.Set(fuse, new Fuse { Lit = true });
        buffer.Commands.SetParent(child, fuse);
        world.Submit(buffer);

        await Assert.That(() => world.Playback()).Throws<ApplicationException>();
        await Assert
            .That((world.Get<Fuse>(fuse).Lit, world.FuseLit().Count, world.Parent(child)))
            .IsEqualTo((true, 0, fuse));
    }

    [Test]
    public async Task A_key_whose_hash_throws_as_it_is_linked_leaves_its_entity_free_to_take_another()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Stub { Id = new Ticket(1) });

        await Assert
            .That(() => world.Set(entity, new Stub { Id = new Ticket(-1) }))
            .Throws<ApplicationException>();
        world.Set(entity, new Stub { Id = new Ticket(2) });
        world.StubById().TryGet(new Ticket(2), out var holder);

        await Assert.That(holder).IsEqualTo(entity);
    }

    [Test]
    public async Task A_stored_key_that_throws_on_its_way_out_leaves_the_rest_of_the_index_whole()
    {
        using var world = TestWorlds.Create();
        var marked = world.Create();
        world.Set(marked, new Pass { Id = new Token(-1) });
        var other = world.Create();
        world.Set(other, new Pass { Id = new Token(2) });

        await Assert.That(() => world.Remove<Pass>(marked)).Throws<ApplicationException>();
        world.Set(marked, new Pass { Id = new Token(5) });
        world.PassById().TryGet(new Token(2), out var kept);
        world.PassById().TryGet(new Token(5), out var retaken);

        await Assert.That((kept, retaken)).IsEqualTo((other, marked));
    }

    [Test]
    public async Task An_ordered_key_whose_order_throws_against_itself_is_refused_before_it_can_fail_another()
    {
        using var world = TestWorlds.Create();

        await Assert
            .That(() => world.Set(world.Create(), new Berth { Rank = new Token(-1) }))
            .Throws<ApplicationException>();
        world.Set(world.Create(), new Berth { Rank = new Token(1) });

        await Assert.That(world.BerthByRank().Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_ordered_key_whose_order_throws_against_a_stored_one_leaves_the_heap_as_it_was()
    {
        using var world = TestWorlds.Create();
        var latches = new[] { new Latch(1), new Latch(2), new Latch(3) };
        foreach (var latch in latches)
            world.Set(world.Create(), new Clasp { Key = latch });
        latches[1].Broken = true;

        await Assert
            .That(() => world.Set(world.Create(), new Clasp { Key = new Latch(0) }))
            .Throws<ApplicationException>();

        await Assert.That(world.ClaspByKey().Count).IsEqualTo(3);
    }

    [Test]
    public async Task An_overwrite_whose_key_comparison_throws_leaves_no_old_entry()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Pass { Id = new Token(1) });

        await Assert
            .That(() => world.Set(entity, new Pass { Id = new Token(-1) }))
            .Throws<ApplicationException>();

        await Assert.That(world.PassById().Contains(new Token(1))).IsFalse();
    }

    [Test]
    public async Task A_destroy_whose_descendant_key_throws_takes_every_descendant_before_it_throws()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var lit = world.Create();
        var other = world.Create();
        world.SetParent(lit, parent);
        world.SetParent(other, parent);
        world.Set(other, new Fuse { Code = 2 });
        await Assert
            .That(() => world.Set(lit, new Fuse { Code = 1, Lit = true }))
            .Throws<ApplicationException>();

        await Assert.That(() => world.Destroy(parent)).Throws<ApplicationException>();

        await Assert.That(world.FuseByCode().Contains(2)).IsFalse();
    }

    [Test]
    public async Task An_ordered_string_key_orders_ordinally_whatever_the_culture()
    {
        using var world = TestWorlds.Create();
        var culture = CultureInfo.CurrentCulture;
        string? first;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            world.Set(world.Create(), new Heading { Text = "a" });
            world.Set(world.Create(), new Heading { Text = "B" });
            world.HeadingByText().TryPeek(out first, out _);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        await Assert.That(first).IsEqualTo("B");
    }

    [Test]
    public async Task A_string_inside_an_ordered_tuple_key_orders_ordinally_whatever_the_culture()
    {
        using var world = TestWorlds.Create();
        var culture = CultureInfo.CurrentCulture;
        (int, (string, int)?) first;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            world.Set(world.Create(), new Ranked { Tier = 1, Name = "a" });
            world.Set(world.Create(), new Ranked { Tier = 1, Name = "B" });
            world.RankedByRankOf().TryPeek(out first, out _);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        await Assert.That(first.Item2?.Item1).IsEqualTo("B");
    }

    [Test]
    public async Task A_restore_whose_key_throws_reports_it_and_keeps_its_mapping()
    {
        using var source = TestWorlds.Create();
        var origin = source.Create();
        try
        {
            source.Set(origin, new Berth { Rank = new Token(-1) });
        }
        catch (ApplicationException) { }
        var image = source.Capture([origin]);
        using var target = TestWorlds.Create();

        var result = target.Restore(image);
        var failures = result.KeyFailures?.InnerExceptions.Count;
        var restored = result.Map(origin);

        await Assert.That(failures).IsEqualTo(1);
        await Assert.That(target.Get<Berth>(restored).Rank.Number).IsEqualTo(-1);
    }
}
