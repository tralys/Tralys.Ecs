using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

public sealed partial class World
{
    /// <summary>This world's pooled scratch arrays, for the owner thread.</summary>
    public WorldScratch Scratch => scratch ??= new WorldScratch(this);

    WorldScratch? scratch;
}

/// <summary>Per-world pooled scratch arrays, replacing thread-static scratch. Owner thread only: a partitioned query body cannot rent.</summary>
public sealed class WorldScratch
{
    readonly World world;
    object?[] pools = [];

    internal WorldScratch(World world) => this.world = world;

    /// <summary>A pooled buffer whose <see cref="ScratchBuffer{T}.Span"/> is exactly <paramref name="minimumLength"/> long; its contents
    /// are not cleared, and disposing it returns the array.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumLength"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">A partitioned query body is running, or, with <see cref="WorldOptions.CheckThread"/>,
    /// the calling thread does not own the world.</exception>
    [Effect(Effects.OwnerThread)]
    public ScratchBuffer<T> Rent<T>(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
        if (world.context.Partitioned)
            throw new InvalidOperationException(
                "World scratch belongs to the owner thread, so a partitioned query body cannot take a snapshot; take it before or after the run."
            );
        world.CheckOwnerThread();
        var pool = Pool<T>();
        if (!pool.TryPop(out var lease))
            lease = new ScratchLease<T>();
        if (lease.Items.Length < minimumLength)
            lease.Items = new T[Capacity(minimumLength)];
        return new ScratchBuffer<T>(pool, lease, minimumLength);
    }

    [Effect(Effects.OwnerThread)]
    Stack<ScratchLease<T>> Pool<T>()
    {
        var index = ScratchSlot<T>.Index;
        if (index >= pools.Length)
            Array.Resize(ref pools, Math.Max(index + 1, pools.Length * 2));
        return Unsafe.As<Stack<ScratchLease<T>>>(pools[index] ??= new Stack<ScratchLease<T>>());
    }

    static int Capacity(int length) =>
        length > 1 << 30
            ? length
            : Math.Max(16, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)length));
}

internal sealed class ScratchLease<T>
{
    public T[] Items = [];
    public int Generation;
}

/// <summary>A rented array from <see cref="WorldScratch"/>; dispose it to return the array to the pool.</summary>
[MustDispose("its array never returns to the pool")]
public ref struct ScratchBuffer<T>
{
    readonly Stack<ScratchLease<T>> pool;
    readonly ScratchLease<T> lease;
    readonly int generation;

    internal ScratchBuffer(Stack<ScratchLease<T>> pool, ScratchLease<T> lease, int length)
    {
        this.pool = pool;
        this.lease = lease;
        generation = lease.Generation;
        Span = lease.Items.AsSpan(0, length);
    }

    /// <summary>The rented elements, exactly the requested length; do not use it once the buffer is disposed.</summary>
    public Span<T> Span { get; }

    internal T[] Array => lease.Items;

    /// <summary>Returns the array to the pool, clearing it first if <typeparamref name="T"/> holds references; a second dispose, of
    /// this buffer or any copy of it, does nothing.</summary>
    public readonly void Dispose()
    {
        if (lease is null || lease.Generation != generation)
            return;
        lease.Generation++;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Span.Clear();
        pool.Push(lease);
    }
}

internal static class ScratchSlot<T>
{
    public static readonly int Index = ScratchIds.Next();
}

internal static class ScratchIds
{
    static int next;

    public static int Next() => Interlocked.Increment(ref next) - 1;
}
