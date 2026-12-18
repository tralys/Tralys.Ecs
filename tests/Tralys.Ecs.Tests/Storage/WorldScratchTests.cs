namespace Tralys.Ecs.Tests;

public sealed class WorldScratchTests
{
    [Test]
    public async Task Rentals_returned_out_of_order_settle_without_allocating()
    {
        using var world = TestWorlds.Create();

        var bytes = AllocationAssert.BytesPerCall(() =>
        {
            var large = world.Scratch.Rent<int>(64);
            var small = world.Scratch.Rent<int>(4);
            large.Dispose();
            small.Dispose();
        });

        await Assert.That(bytes).IsEqualTo(0);
    }

    [Test]
    public async Task Disposing_two_copies_of_a_rental_returns_its_array_once()
    {
        using var world = TestWorlds.Create();
        var rental = world.Scratch.Rent<int>(4);
        var copy = rental;
        rental.Dispose();
        copy.Dispose();

        var first = world.Scratch.Rent<int>(4);
        var second = world.Scratch.Rent<int>(4);
        var shared = first.Span.Overlaps(second.Span);
        first.Dispose();
        second.Dispose();

        await Assert.That(shared).IsFalse();
    }

    [Test]
    public async Task Renting_off_the_owner_thread_throws()
    {
        using var world = TestWorlds.Create();
        var threw = false;
        var other = new Thread(() =>
        {
            try
            {
                using var rental = world.Scratch.Rent<int>(4);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
        });
        other.Start();
        other.Join();

        await Assert.That(threw).IsTrue();
    }
}
