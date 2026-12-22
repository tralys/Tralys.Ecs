using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tralys.Ecs;

internal abstract class RowStore(int type)
{
    public readonly int Type = type;

    public abstract void ApplyUpsert(Entity entity, ref byte row, LifecycleReason reason);

    public abstract void ApplyRemove(Entity entity, ref byte row);

    public abstract void ReleaseEntity(Entity entity, LifecycleReason reason);

    public abstract void Clear();

    public abstract RowStore Clone();

    public abstract void Load(RowStore source);

    public abstract int LiveRows(Entity owner);

    public abstract void CopyRows(Entity owner, Array into, int at);

    // Counts removed slots too; SlotRef returns a null ref for those.
    public abstract int SlotCount(Entity owner);

    public abstract ref byte SlotRef(Entity owner, int slot);
}

internal sealed class RowStore<TKey, TRow> : RowStore
    where TKey : notnull
    where TRow : struct, IRow<TKey>
{
    const int IndexAbove = 8;

    // Shared by every copy of an enumerator or edit, so only the first dispose ends it.
    internal sealed class Lease
    {
        public int Generation;
        public Lease? Next;
    }

    internal sealed class Block(bool stamped, bool listed) : IMoveCount
    {
        public readonly bool Stamped = stamped;
        public readonly bool Listed = listed;
        public Entity Owner;
        public TRow[] Rows = new TRow[4];
        public ulong[] Changed = stamped ? new ulong[4] : [];
        public ulong[] Added = stamped ? new ulong[4] : [];

        // Each row's list in the reverse key index, so a removal never looks its key up again.
        public int[] Lists = listed ? new int[4] : [];
        public bool[] Dead = new bool[4];
        public int Count;
        public int Live;
        public int Iterating;
        public int Editing;

        // Bumped whenever Iterating and Editing are reset, so an iteration or edit opened before ends without touching them.
        public int Generation;

        // Bumped whenever rows move, so an open edit can tell its ref went stale.
        [Effect(Effects.MovesRowBlocks)]
        public int Moves;

        // Bumped whenever a row is added, removed or moved, so a reader can tell its walk went stale.
        public int Edits;
        public ulong Presence;
        public Dictionary<TKey, int>? Index;

        public int Slot;
        public ulong MaxChanged;
        public int Newer = -1;
        public int Older = -1;
        public bool Raised;

        int IMoveCount.MoveCount => Moves;

        public void Invalidate()
        {
            Iterating = 0;
            Editing = 0;
            Generation++;
            Moves++;
            Edits++;
        }

        public void Release()
        {
            Invalidate();
            Owner = default;
            Presence = 0;
            Index = null;
            MaxChanged = 0;
        }

        // Rows, Dead and the stamp and list arrays grow together, so they share one length.
        public void CopyFrom(Block source)
        {
            Owner = source.Owner;
            Slot = source.Slot;
            MaxChanged = source.MaxChanged;
            Newer = source.Newer;
            Older = source.Older;
            Raised = source.Raised;
            if (Rows.Length < source.Count)
            {
                var length = source.Rows.Length;
                Rows = new TRow[length];
                if (Stamped)
                {
                    Changed = new ulong[length];
                    Added = new ulong[length];
                }
                if (Listed)
                    Lists = new int[length];
                Dead = new bool[length];
            }
            Copies.Load(ref Rows, source.Rows, source.Count);
            if (Stamped)
            {
                Copies.Load(ref Changed, source.Changed, source.Count);
                Copies.Load(ref Added, source.Added, source.Count);
            }
            if (Listed)
                Copies.Load(ref Lists, source.Lists, source.Count);
            Copies.Load(ref Dead, source.Dead, source.Count);
            Count = source.Count;
            Live = source.Live;
            Presence = source.Presence;
            Copies.Load(ref Index, source.Index);
        }
    }

    static readonly EqualityComparer<TKey> Keys = EqualityComparer<TKey>.Default;

    readonly World world;
    readonly bool tracked;
    readonly bool presence;
    readonly bool ownsBuffers;
    EntityMap map = new();
    Block[] blocks = new Block[8];
    int blockCount;
    readonly Stack<int> freeBlocks = new();
    readonly Dictionary<TKey, int>? owners;
    readonly ListArena<Entity> ownerLists = new();

    // Stamped blocks, newest first by MaxChanged as of the last Settle; blocks raised since wait in `raised`.
    int newest = -1;
    int[] raised = new int[8];
    ulong[] raisedOrder = new ulong[8];
    int raisedCount;
    bool walking;
    Lease? idle;

    public RowStore(World world, int type)
        : base(type)
    {
        this.world = world;
        var descriptor = world.registry[type];
        tracked = descriptor.IsStamped;
        ownsBuffers = world.layout.OwnsBuffers[type];
        presence = RowKeys.HasPresenceMask(descriptor);
        RowKeys.CheckKeyType<TKey>(descriptor);
        if (RowKeys.HasReverseIndex(descriptor))
            owners = [];
    }

    RowStore(RowStore<TKey, TRow> config)
        : base(config.Type)
    {
        world = config.world;
        tracked = config.tracked;
        presence = config.presence;
        ownsBuffers = config.ownsBuffers;
        if (config.owners is not null)
            owners = [];
    }

    public override RowStore Clone()
    {
        var copy = new RowStore<TKey, TRow>(this);
        copy.CopyFrom(this);
        return copy;
    }

    public override void Load(RowStore other)
    {
        for (var i = 0; i < blockCount; i++)
            blocks[i].Invalidate();
        CopyFrom((RowStore<TKey, TRow>)other);
    }

    void CopyFrom(RowStore<TKey, TRow> source)
    {
        map.Load(source.map);
        if (blocks.Length < source.blockCount)
            Array.Resize(ref blocks, source.blocks.Length);
        for (var i = 0; i < source.blockCount; i++)
            (blocks[i] ??= new Block(tracked, owners is not null)).CopyFrom(source.blocks[i]);
        Array.Clear(blocks, source.blockCount, blocks.Length - source.blockCount);
        blockCount = source.blockCount;
        Copies.Load(freeBlocks, source.freeBlocks);
        newest = source.newest;
        Copies.Load(ref raised, source.raised, source.raisedCount);
        raisedCount = source.raisedCount;
        if (owners is not null && source.owners is { } sourceOwners)
            Copies.Load(owners, sourceOwners);
        ownerLists.Load(source.ownerLists);
    }

    public override int LiveRows(Entity owner) => BlockOf(owner)?.Live ?? 0;

    public override int SlotCount(Entity owner) => BlockOf(owner)?.Count ?? 0;

    public override ref byte SlotRef(Entity owner, int slot)
    {
        if (BlockOf(owner) is not { } block || block.Dead[slot])
            return ref Unsafe.NullRef<byte>();
        return ref Unsafe.As<TRow, byte>(ref block.Rows[slot]);
    }

    public override void CopyRows(Entity owner, Array into, int at)
    {
        if (BlockOf(owner) is not { } block)
            return;
        var rows = Unsafe.As<TRow[]>(into);
        for (var i = 0; i < block.Count; i++)
        {
            if (!block.Dead[i])
                rows[at++] = block.Rows[i];
        }
    }

    public Block? BlockOf(Entity entity)
    {
        var slot = map.Get(entity.Index);
        if (slot < 0)
            return null;
        var block = blocks[slot];
        return block.Owner == entity ? block : null;
    }

    Block EnsureBlock(Entity entity)
    {
        if (BlockOf(entity) is { } existing)
            return existing;
        int slot;
        if (freeBlocks.Count > 0)
            slot = freeBlocks.Pop();
        else
        {
            slot = blockCount++;
            if (slot == blocks.Length)
                Array.Resize(ref blocks, blocks.Length * 2);
            blocks[slot] = new Block(tracked, owners is not null) { Slot = slot };
        }
        var block = blocks[slot];
        block.Owner = entity;
        map.Set(entity.Index, slot);
        return block;
    }

    public bool TryLocate(
        Entity owner,
        in TKey key,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Block? block,
        out int at
    )
    {
        block = BlockOf(owner);
        at = block is null ? -1 : Find(block, key);
        return at >= 0;
    }

    public int Find(Block block, in TKey key)
    {
        if (key is null)
            return -1;
        if (presence && (!TryBit(key, out var bit) || (block.Presence & bit) == 0))
            return -1;
        if (block.Index is { } index)
            return index.TryGetValue(key, out var at) ? at : -1;
        for (var i = 0; i < block.Count; i++)
        {
            if (!block.Dead[i] && Keys.Equals(block.Rows[i].RowKey, key))
                return i;
        }
        return -1;
    }

    public int Upsert(
        Entity entity,
        in TKey key,
        out Block block,
        out bool added,
        LifecycleReason reason = default
    )
    {
        if (presence)
            _ = Bit(key);
        block = EnsureBlock(entity);
        var at = Find(block, key);
        added = at < 0;
        return added ? Insert(block, key, reason) : at;
    }

    int Insert(Block block, in TKey key, LifecycleReason reason)
    {
        Serial();
        CheckNotEditing(block);
        // The one call on the key that can refuse the row, so it comes before anything changes.
        var list = owners is null ? -1 : AddOwner(owners, key, block.Owner);
        if (block.Count == block.Rows.Length)
            Grow(block);
        var at = block.Count++;
        block.Live++;
        block.Edits++;
        ref var row = ref block.Rows[at];
        row = default;
        row.RowKey = key;
        block.Dead[at] = false;
        if (block.Listed)
            block.Lists[at] = list;
        var stamp = tracked && world.Tracking ? world.version : 0;
        if (tracked)
            block.Changed[at] = block.Added[at] = stamp;
        Raise(block, stamp);
        if (block.Index is { } index)
        {
            try
            {
                index[key] = at;
            }
            catch
            {
                block.Index = null;
            }
        }
        else if (block.Live > IndexAbove)
            BuildIndex(block);
        if (presence)
            block.Presence |= Bit(key);
        world.changes.Append(LogKind.RowAdded, block.Owner, Type, reason);
        return at;
    }

    public void NotifyAdded(Block block, int at, LifecycleReason reason) =>
        world.observers.QueueAdd(
            block.Owner,
            Type,
            ref Unsafe.As<TRow, byte>(ref block.Rows[at]),
            reason
        );

    [Conditional("DEBUG")]
    void Serial() =>
        Debug.Assert(
            !world.context.Partitioned,
            "A partitioned query body wrote rows bookkeeping its workers share."
        );

    void CheckNotEditing(Block block)
    {
        if (block.Editing > 0)
            throw new InvalidOperationException(
                $"{block.Owner}'s {world.registry[Type].Name} rows cannot be added or removed while an edit of one of them is open; dispose the edit first."
            );
    }

    public Lease BeginEdit(Block block)
    {
        Serial();
        block.Editing++;
        return Lent();
    }

    Lease Lent()
    {
        var lease = idle ?? new Lease();
        idle = lease.Next;
        return lease;
    }

    public bool End(Lease lease, int leased)
    {
        if (lease.Generation != leased)
            return false;
        lease.Generation++;
        lease.Next = idle;
        idle = lease;
        return true;
    }

    public void EndEdit(Block block, int generation)
    {
        Serial();
        if (block.Generation != generation)
            return;
        if (--block.Editing == 0 && block.Iterating == 0 && block.Live != block.Count)
            Compact(block);
    }

    void Raise(Block block, ulong stamp)
    {
        if (stamp <= block.MaxChanged)
            return;
        block.MaxChanged = stamp;
        if (block.Raised)
            return;
        block.Raised = true;
        if (raisedCount == raised.Length)
            Array.Resize(ref raised, raised.Length * 2);
        raised[raisedCount++] = block.Slot;
    }

    public Block At(int slot) => blocks[slot];

    // A settle moves raised blocks ahead of an open walk, which then never reaches them.
    public int BeginWalk()
    {
        Serial();
        if (walking)
            throw new InvalidOperationException(
                $"A ChangedRows walk of {world.registry[Type].Name} is already open; finish or dispose it before starting another."
            );
        walking = true;
        return Settle();
    }

    public void EndWalk()
    {
        Serial();
        walking = false;
    }

    int Settle()
    {
        if (raisedCount == 0)
            return newest;
        if (raisedOrder.Length < raisedCount)
            raisedOrder = new ulong[raised.Length];
        for (var i = 0; i < raisedCount; i++)
            raisedOrder[i] = blocks[raised[i]].MaxChanged;
        Array.Sort(raisedOrder, raised, 0, raisedCount);
        for (var i = 0; i < raisedCount; i++)
        {
            var block = blocks[raised[i]];
            block.Raised = false;
            if (block.MaxChanged == 0)
                continue;
            Unlink(block);
            block.Older = newest;
            if (newest >= 0)
                blocks[newest].Newer = block.Slot;
            newest = block.Slot;
        }
        raisedCount = 0;
        return newest;
    }

    void Unlink(Block block)
    {
        if (block.Newer >= 0)
            blocks[block.Newer].Older = block.Older;
        else if (newest == block.Slot)
            newest = block.Older;
        else
            return;
        if (block.Older >= 0)
            blocks[block.Older].Newer = block.Newer;
        block.Newer = block.Older = -1;
    }

    public void Remove(Block block, int at, LifecycleReason reason)
    {
        Serial();
        CheckNotEditing(block);
        var departing = block.Rows[at];
        var key = departing.RowKey;
        block.Live--;
        block.Edits++;
        if (presence)
            block.Presence &= ~Bit(key);
        if (block.Index is { } index)
        {
            try
            {
                index.Remove(key);
            }
            catch
            {
                block.Index = null;
            }
        }
        if (owners is not null)
            RemoveOwner(owners, block.Lists[at], key, block.Owner);
        if (block.Iterating > 0)
        {
            block.Dead[at] = true;
            block.Rows[at] = default;
        }
        else
            Shift(block, at);
        world.changes.Append(LogKind.RowRemoved, block.Owner, Type, reason);
        ref var bytes = ref Unsafe.As<TRow, byte>(ref departing);
        if (ownsBuffers)
            world.FreeBuffers(Type, ref bytes);
        world.observers.QueueRemove(block.Owner, Type, ref bytes, reason);
    }

    public void RemoveAll(Block block, LifecycleReason reason)
    {
        Serial();
        CheckNotEditing(block);
        for (var at = 0; at < block.Count; at++)
        {
            if (!block.Dead[at])
            {
                block.Iterating++;
                Remove(block, at, reason);
                block.Iterating--;
            }
        }
        if (block.Iterating == 0)
            Compact(block);
    }

    public Lease BeginIteration(Block block)
    {
        Serial();
        block.Iterating++;
        return Lent();
    }

    public void EndIteration(Block block, int generation, Lease lease, int leased)
    {
        Serial();
        if (!End(lease, leased) || block.Generation != generation)
            return;
        if (--block.Iterating == 0 && block.Editing == 0 && block.Live != block.Count)
            Compact(block);
    }

    void Shift(Block block, int at)
    {
        var tail = block.Count - at - 1;
        Array.Copy(block.Rows, at + 1, block.Rows, at, tail);
        if (tracked)
        {
            Array.Copy(block.Changed, at + 1, block.Changed, at, tail);
            Array.Copy(block.Added, at + 1, block.Added, at, tail);
        }
        if (block.Listed)
            Array.Copy(block.Lists, at + 1, block.Lists, at, tail);
        Array.Copy(block.Dead, at + 1, block.Dead, at, tail);
        block.Count--;
        block.Rows[block.Count] = default;
        block.Moves++;
        if (block.Index is not { } index)
            return;
        try
        {
            for (var i = at; i < block.Count; i++)
            {
                if (!block.Dead[i])
                    index[block.Rows[i].RowKey] = i;
            }
        }
        catch
        {
            block.Index = null;
        }
    }

    void Compact(Block block)
    {
        var to = 0;
        for (var from = 0; from < block.Count; from++)
        {
            if (block.Dead[from])
                continue;
            if (to != from)
            {
                block.Rows[to] = block.Rows[from];
                if (tracked)
                {
                    block.Changed[to] = block.Changed[from];
                    block.Added[to] = block.Added[from];
                }
                if (block.Listed)
                    block.Lists[to] = block.Lists[from];
                block.Dead[to] = false;
            }
            to++;
        }
        Array.Clear(block.Rows, to, block.Count - to);
        Array.Clear(block.Dead, to, block.Count - to);
        block.Count = to;
        block.Moves++;
        block.Edits++;
        if (block.Index is not null)
            BuildIndex(block);
    }

    void Grow(Block block)
    {
        var size = block.Rows.Length * 2;
        Array.Resize(ref block.Rows, size);
        if (tracked)
        {
            Array.Resize(ref block.Changed, size);
            Array.Resize(ref block.Added, size);
        }
        if (block.Listed)
            Array.Resize(ref block.Lists, size);
        Array.Resize(ref block.Dead, size);
        block.Moves++;
    }

    // The block index only speeds up lookups: a key whose Equals or GetHashCode throws leaves the block to a scan.
    void BuildIndex(Block block)
    {
        var index = block.Index ?? new Dictionary<TKey, int>(Keys);
        block.Index = null;
        index.Clear();
        try
        {
            for (var i = 0; i < block.Count; i++)
            {
                if (!block.Dead[i])
                    index[block.Rows[i].RowKey] = i;
            }
        }
        catch
        {
            return;
        }
        block.Index = index;
    }

    static ulong Bit(in TKey key) => RowKeys.Bit(key);

    static bool TryBit(in TKey key, out ulong bit) => RowKeys.TryBit(key, out bit);

    int AddOwner(Dictionary<TKey, int> byKey, in TKey key, Entity entity)
    {
        ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(byKey, key, out var exists);
        if (!exists)
            list = ownerLists.New();
        ownerLists.Add(list, entity);
        return list;
    }

    void RemoveOwner(Dictionary<TKey, int> byKey, int list, in TKey key, Entity entity)
    {
        var at = ownerLists.Span(list).IndexOf(entity);
        if (at >= 0)
            ownerLists.RemoveAt(list, at);
        if (ownerLists.Count(list) > 0)
            return;
        try
        {
            byKey.Remove(key);
        }
        catch
        {
            // Left under its key, the empty list lists no owner and takes the next one.
            return;
        }
        ownerLists.Free(list);
    }

    public EntityList ListOwners(in TKey key)
    {
        if (owners is null)
            throw RowKeys.NoReverseIndex(world.registry[Type]);
        return key is not null && owners.TryGetValue(key, out var list)
            ? new EntityList(ownerLists, list)
            : default;
    }

    public override void ApplyUpsert(Entity entity, ref byte row, LifecycleReason reason)
    {
        ref var incoming = ref Unsafe.As<byte, TRow>(ref row);
        var at = Upsert(entity, incoming.RowKey, out var block, out var added, reason);
        ref var stored = ref block.Rows[at];
        if (added)
        {
            stored = incoming;
            NotifyAdded(block, at, reason);
            return;
        }
        var before = stored;
        stored = incoming;
        Release(block, at, in before);
    }

    public bool Release(Block block, int at, in TRow before)
    {
        var slot = new Slot(this, block);
        return WriteScope.Release(ref slot, at, in before);
    }

    public void Refuse(Block block, int at, in TRow before)
    {
        var slot = new Slot(this, block);
        WriteScope.Refuse(ref slot, at, in before);
    }

    internal readonly ref struct Slot(RowStore<TKey, TRow> store, Block block) : IReleaseSlot<TRow>
    {
        bool IReleaseSlot<TRow>.Compares => true;

        bool IReleaseSlot<TRow>.Stale => false;

        ref TRow IReleaseSlot<TRow>.At(int row) => ref block.Rows[row];

        void IReleaseSlot<TRow>.ReleaseBuffers(int row, in TRow before)
        {
            if (store.ownsBuffers)
                store.world.ReleaseBuffers(store.Type, in before, in block.Rows[row]);
        }

        void IReleaseSlot<TRow>.Stamp(int row)
        {
            store.Serial();
            if (store.tracked && store.world.Tracking)
            {
                block.Changed[row] = store.world.version;
                store.Raise(block, store.world.version);
            }
        }

        void IReleaseSlot<TRow>.Notify(int row, in TRow before) { }

        void IReleaseSlot<TRow>.Reindex(int row, in TRow before) { }
    }

    public override void ApplyRemove(Entity entity, ref byte row)
    {
        if (TryLocate(entity, Unsafe.As<byte, TRow>(ref row).RowKey, out var block, out var at))
            Remove(block, at, default);
    }

    public override void ReleaseEntity(Entity entity, LifecycleReason reason)
    {
        var slot = map.Get(entity.Index);
        if (slot < 0 || blocks[slot].Owner != entity)
            return;
        var block = blocks[slot];
        block.Editing = 0;
        RemoveAll(block, reason);
        Array.Clear(block.Rows, 0, block.Count);
        Array.Clear(block.Dead, 0, block.Count);
        block.Count = block.Live = 0;
        Unlink(block);
        block.Release();
        map.Remove(entity.Index);
        freeBlocks.Push(slot);
    }

    public override void Clear()
    {
        map.Clear();
        for (var i = 0; i < blockCount; i++)
        {
            var block = blocks[i];
            Array.Clear(block.Rows, 0, block.Count);
            block.Count = block.Live = 0;
            block.Newer = block.Older = -1;
            block.Raised = false;
            block.Release();
        }
        newest = -1;
        raisedCount = 0;
        freeBlocks.Clear();
        for (var i = blockCount - 1; i >= 0; i--)
            freeBlocks.Push(i);
        owners?.Clear();
        ownerLists.Clear();
    }
}
