using System.Numerics;
using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal abstract class SparseStorage : IMoveCount
{
    EntityMap map = new();
    public Entity[] Owners = new Entity[16];
    public ulong[] Changed = new ulong[16];
    public ulong[] Added = new ulong[16];
    public int Count;

    [Effect(Effects.MovesEntities)]
    public int Moves;
    public readonly int Type;
    public bool Stamped { get; private set; } = true;

    internal World? propagator;

    protected SparseStorage(int type) => Type = type;

    int IMoveCount.MoveCount => Moves;

    public abstract SparseStorage Clone();

    public void DropStamps()
    {
        Stamped = false;
        Changed = Added = [];
    }

    public void Load(SparseStorage source)
    {
        CopyFrom(source);
        Moves++;
    }

    // The owner, value and, when stamped, stamp arrays grow together, so they keep one length.
    public void CopyFrom(SparseStorage source)
    {
        map.Load(in source.map);
        if (Owners.Length < source.Count)
        {
            var length = source.Owners.Length;
            Owners = new Entity[length];
            if (Stamped)
            {
                Changed = new ulong[length];
                Added = new ulong[length];
            }
            GrowValues(length);
        }
        Copies.Load(ref Owners, source.Owners, source.Count);
        if (Stamped)
        {
            Copies.Load(ref Changed, source.Changed, source.Count);
            Copies.Load(ref Added, source.Added, source.Count);
        }
        LoadValues(source);
        Count = source.Count;
    }

    protected abstract void LoadValues(SparseStorage source);

    [OwnedBy(typeof(ComponentSlot<>))]
    [OwnedBy(typeof(World), nameof(World.StampSparse))]
    public void Stamp(int slot, ulong version)
    {
        Changed[slot] = version;
        propagator?.Propagate(Owners[slot], Type, version);
    }

    [OwnedBy(typeof(World), nameof(World.StampSparse))]
    public void StampAdded(int slot, ulong version)
    {
        Added[slot] = Changed[slot] = version;
        propagator?.Propagate(Owners[slot], Type, version);
    }

    public void ClearStamps(int slot)
    {
        if (Stamped)
            Added[slot] = Changed[slot] = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SlotOf(uint index) => map.Get(index);

    public bool Contains(uint index) => SlotOf(index) >= 0;

    protected int Insert(Entity entity)
    {
        if (Count == Owners.Length)
        {
            Array.Resize(ref Owners, Count * 2);
            if (Stamped)
            {
                Array.Resize(ref Changed, Count * 2);
                Array.Resize(ref Added, Count * 2);
            }
            GrowValues(Count * 2);
        }
        var slot = Count++;
        Moves++;
        Owners[slot] = entity;
        map.Set(entity.Index, slot);
        return slot;
    }

    public bool Remove(uint index)
    {
        var slot = SlotOf(index);
        if (slot < 0)
            return false;
        var last = Count - 1;
        if (slot != last)
        {
            MoveValue(last, slot);
            Owners[slot] = Owners[last];
            if (Stamped)
            {
                Changed[slot] = Changed[last];
                Added[slot] = Added[last];
            }
            map.Set(Owners[slot].Index, slot);
        }
        ClearValue(last);
        Owners[last] = default;
        if (Stamped)
        {
            Changed[last] = 0;
            Added[last] = 0;
        }
        map.Remove(index);
        Count--;
        Moves++;
        return true;
    }

    public void Clear()
    {
        for (var i = 0; i < Count; i++)
        {
            map.Remove(Owners[i].Index);
            ClearValue(i);
            Owners[i] = default;
        }
        if (Stamped)
        {
            Array.Clear(Changed, 0, Count);
            Array.Clear(Added, 0, Count);
        }
        Count = 0;
        Moves++;
    }

    public abstract ref byte RowRef(int slot);

    public abstract int AddFrom(Entity entity, ref byte value);

    public abstract void WriteFrom(int slot, ref byte value);

    protected abstract void GrowValues(int capacity);

    protected abstract void MoveValue(int from, int to);

    protected abstract void ClearValue(int slot);
}

internal sealed class SparseStorage<T> : SparseStorage
    where T : struct
{
    public T[] Values = new T[16];

    public SparseStorage(int type)
        : base(type) { }

    public override SparseStorage Clone()
    {
        var copy = new SparseStorage<T>(Type) { propagator = propagator };
        if (!Stamped)
            copy.DropStamps();
        copy.CopyFrom(this);
        return copy;
    }

    protected override void LoadValues(SparseStorage source) =>
        Copies.Load(ref Values, ((SparseStorage<T>)source).Values, source.Count);

    public ref T Add(Entity entity, in T value, out int slot)
    {
        slot = Insert(entity);
        Values[slot] = value;
        return ref Values[slot];
    }

    public override ref byte RowRef(int slot) => ref Unsafe.As<T, byte>(ref Values[slot]);

    public override int AddFrom(Entity entity, ref byte value)
    {
        Add(entity, Unsafe.As<byte, T>(ref value), out var slot);
        return slot;
    }

    public override void WriteFrom(int slot, ref byte value) =>
        Values[slot] = Unsafe.As<byte, T>(ref value);

    protected override void GrowValues(int capacity) => Array.Resize(ref Values, capacity);

    protected override void MoveValue(int from, int to) => Values[to] = Values[from];

    protected override void ClearValue(int slot) => Values[slot] = default;
}

internal sealed class SparseTagStorage(int type)
{
    public readonly int Type = type;
    ulong[] bits = new ulong[16];

    public bool Contains(uint index)
    {
        var word = (int)(index >> 6);
        return word < bits.Length && (bits[word] & (1UL << (int)index)) != 0;
    }

    public bool Set(uint index, bool present)
    {
        var word = (int)(index >> 6);
        if (word >= bits.Length)
        {
            if (!present)
                return false;
            Array.Resize(ref bits, Math.Max(word + 1, bits.Length * 2));
        }
        var mask = 1UL << (int)index;
        var had = (bits[word] & mask) != 0;
        bits[word] = present ? bits[word] | mask : bits[word] & ~mask;
        return had != present;
    }

    public IEnumerable<uint> Indices()
    {
        for (var word = 0; word < bits.Length; word++)
        {
            for (var rest = bits[word]; rest != 0; rest &= rest - 1)
                yield return (uint)((word << 6) + BitOperations.TrailingZeroCount(rest));
        }
    }

    public void Clear() => Array.Clear(bits);

    public SparseTagStorage Clone()
    {
        var copy = new SparseTagStorage(Type);
        copy.Load(this);
        return copy;
    }

    public void Load(SparseTagStorage source) =>
        Copies.Load(ref bits, source.bits, source.bits.Length);
}
