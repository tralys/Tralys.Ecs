using System.Diagnostics.CodeAnalysis;

namespace Tralys.Ecs;

/// <summary>Entities ordered by key, such as deadlines. Pending-destroy entities are never listed; detached ones only through
/// <see cref="IncludeDetached"/>. Equal keys come due in the order of the calls that wrote them.</summary>
public readonly ref struct OrderedIndex<TKey>
    where TKey : notnull
{
    readonly OrderedStore<TKey>? store;
    readonly bool includeDetached;

    internal OrderedIndex(OrderedStore<TKey>? store, bool includeDetached)
    {
        this.store = store;
        this.includeDetached = includeDetached;
    }

    /// <summary>Every entity whose key is at most <paramref name="upToInclusive"/>, in key order. Each <c>foreach</c> walks a snapshot, so
    /// the body may change values, add and destroy; an entity is skipped once it leaves the index or its key rises past the bound. The
    /// snapshot lives in world scratch, so a partitioned query body cannot take one.</summary>
    [Effect(Effects.None)]
    public DueEntities<TKey> Due(scoped in TKey upToInclusive) =>
        new(store, upToInclusive, includeDetached);

    /// <summary>The entry with the smallest key.</summary>
    [Effect(Effects.None)]
    public bool TryPeek([MaybeNullWhen(false)] out TKey key, out Entity entity)
    {
        if (store is not null)
            return store.TryPeek(includeDetached, out key, out entity);
        key = default;
        entity = default;
        return false;
    }

    /// <summary>How many entities the index lists.</summary>
    public int Count => store?.Count(includeDetached) ?? 0;

    /// <summary>The same index, also listing detached entities.</summary>
    [Effect(Effects.None)]
    public OrderedIndex<TKey> IncludeDetached() => new(store, true);
}

/// <summary>The entities <see cref="OrderedIndex{TKey}.Due"/> found; each <c>foreach</c> takes a fresh snapshot.</summary>
public readonly ref struct DueEntities<TKey>
    where TKey : notnull
{
    readonly OrderedStore<TKey>? store;
    readonly TKey upTo;
    readonly bool includeDetached;

    internal DueEntities(OrderedStore<TKey>? store, scoped in TKey upTo, bool includeDetached)
    {
        this.store = store;
        this.upTo = upTo;
        this.includeDetached = includeDetached;
    }

    /// <summary>Snapshots the due entities from world scratch and walks them in key order.</summary>
    /// <exception cref="InvalidOperationException">A partitioned query body is running.</exception>
    [Effect(Effects.OwnerThread)]
    public DueEnumerator<TKey> GetEnumerator() => new(store, upTo, includeDetached);
}

/// <summary>Walks a snapshot of due entities taken from world scratch; disposing it returns the scratch.</summary>
[MustDispose("its snapshot never returns to the pool")]
public ref struct DueEnumerator<TKey>
    where TKey : notnull
{
    readonly OrderedStore<TKey>? store;
    readonly TKey upTo;
    readonly bool includeDetached;
    ScratchBuffer<Entity> snapshot;
    int at;

    internal DueEnumerator(OrderedStore<TKey>? store, scoped in TKey upTo, bool includeDetached)
    {
        this.store = store;
        this.upTo = upTo;
        this.includeDetached = includeDetached;
        snapshot = store is null ? default : store.Snapshot(upTo, includeDetached);
        at = -1;
    }

    /// <summary>The due entity at the current position.</summary>
    public readonly Entity Current => snapshot.Span[at];

    /// <summary>Advances to the next snapshot entry still in the index with its key within the bound; false when none is left.</summary>
    [Effect(Effects.None)]
    public bool MoveNext()
    {
        if (store is null)
            return false;
        var due = snapshot.Span;
        while (++at < due.Length)
        {
            if (store.IsDue(due[at], upTo, includeDetached))
                return true;
        }
        return false;
    }

    /// <summary>Returns the snapshot to world scratch.</summary>
    [Effect(Effects.None)]
    public void Dispose() => snapshot.Dispose();
}

internal sealed class OrderedStore<TKey> : KeyedIndexStore<TKey, OrderedStore<TKey>.Entry>
    where TKey : notnull
{
    internal struct Entry : IKeyedEntry<TKey>
    {
        public TKey Key;
        public long Claim;
        public KeyLane Lane;
        public int Position;

        readonly TKey IKeyedEntry<TKey>.Key => Key;

        readonly KeyLane IKeyedEntry<TKey>.Lane => Lane;

        readonly long IKeyedEntry<TKey>.Claim => Claim;
    }

    sealed class Heap
    {
        public int[] Ids = new int[16];
        public int Count;

        public void Load(Heap source)
        {
            Copies.Load(ref Ids, source.Ids, source.Count);
            Count = source.Count;
        }
    }

    readonly struct ByKey(OrderedStore<TKey> store) : IComparer<int>
    {
        public int Compare(int a, int b) =>
            a == b ? 0
            : store.Before(a, b) ? -1
            : 1;
    }

    static readonly Comparer<TKey> Order = Comparer<TKey>.Default;

    readonly Heap live = new();
    readonly Heap detached = new();

    public OrderedStore(World world, int type, IndexDeclaration declaration, KeyReader<TKey> reader)
        : base(world, type, declaration, reader) { }

    protected override IndexStore Blank() =>
        new OrderedStore<TKey>(world, Type, Declaration, reader);

    public override void Load(IndexStore other)
    {
        var source = (OrderedStore<TKey>)other;
        entries.Load(source.entries);
        live.Load(source.live);
        detached.Load(source.detached);
    }

    public int Count(bool includeDetached) => live.Count + (includeDetached ? detached.Count : 0);

    public bool TryPeek(
        bool includeDetached,
        [MaybeNullWhen(false)] out TKey key,
        out Entity entity
    )
    {
        var best = live.Count > 0 ? live.Ids[0] : -1;
        if (includeDetached && detached.Count > 0 && (best < 0 || Before(detached.Ids[0], best)))
            best = detached.Ids[0];
        if (best < 0)
        {
            key = default;
            entity = default;
            return false;
        }
        key = entries.Items[best].Key;
        entity = entries.Owners[best];
        return true;
    }

    public bool IsDue(Entity entity, in TKey upTo, bool includeDetached)
    {
        var id = entries.Find(entity);
        if (id < 0)
            return false;
        ref readonly var entry = ref entries.Items[id];
        return (entry.Lane == KeyLane.Live || (includeDetached && entry.Lane == KeyLane.Detached))
            && Order.Compare(entry.Key, upTo) <= 0;
    }

    public ScratchBuffer<Entity> Snapshot(scoped in TKey upTo, bool includeDetached)
    {
        var capacity = Count(includeDetached);
        var scratch = world.Scratch;
        using var ids = scratch.Rent<int>(capacity);
        using var stack = scratch.Rent<int>(capacity);
        var count = Gather(live, upTo, ids.Span, stack.Span, 0);
        if (includeDetached)
            count = Gather(detached, upTo, ids.Span, stack.Span, count);
        var found = ids.Span[..count];
        found.Sort(new ByKey(this));
        var due = scratch.Rent<Entity>(count);
        for (var i = 0; i < count; i++)
            due.Span[i] = entries.Owners[found[i]];
        return due;
    }

    // A subtree whose root is past the bound holds only later keys, so the walk skips it.
    int Gather(Heap heap, scoped in TKey upTo, Span<int> ids, Span<int> stack, int count)
    {
        if (heap.Count == 0)
            return count;
        var depth = 0;
        stack[depth++] = 0;
        while (depth > 0)
        {
            var at = stack[--depth];
            var id = heap.Ids[at];
            if (Order.Compare(entries.Items[id].Key, upTo) > 0)
                continue;
            ids[count++] = id;
            var child = (2 * at) + 1;
            if (child < heap.Count)
                stack[depth++] = child;
            if (child + 1 < heap.Count)
                stack[depth++] = child + 1;
        }
        return count;
    }

    public override void Clear()
    {
        live.Count = 0;
        detached.Count = 0;
        entries.Clear();
    }

    Heap HeapOf(int id) => entries.Items[id].Lane == KeyLane.Detached ? detached : live;

    bool Before(int a, int b)
    {
        var order = Order.Compare(entries.Items[a].Key, entries.Items[b].Key);
        return order < 0 || (order == 0 && Precedes(a, b));
    }

    // Equal keys come due in write order, the order of the calls that wrote them.
    protected override void Link(int id, TKey key, KeyLane lane, long claim)
    {
        ref var pushed = ref entries.Items[id];
        pushed.Key = key;
        pushed.Lane = lane;
        pushed.Claim = claim;
        pushed.Position = -1;
        if (lane == KeyLane.Dormant)
            return;
        var heap = HeapOf(id);
        if (heap.Count == heap.Ids.Length)
            Array.Resize(ref heap.Ids, heap.Count * 2);
        Up(heap, heap.Count++, id);
    }

    protected override void Unlink(int id)
    {
        if (entries.Items[id].Lane == KeyLane.Dormant)
            return;
        var heap = HeapOf(id);
        var at = entries.Items[id].Position;
        var last = --heap.Count;
        if (at == last)
            return;
        var moved = heap.Ids[last];
        if (at > 0 && Before(moved, heap.Ids[(at - 1) >> 1]))
            Up(heap, at, moved);
        else
            Down(heap, at, moved);
    }

    void Up(Heap heap, int at, int id)
    {
        while (at > 0)
        {
            var parent = (at - 1) >> 1;
            if (!Before(id, heap.Ids[parent]))
                break;
            Place(heap, at, heap.Ids[parent]);
            at = parent;
        }
        Place(heap, at, id);
    }

    void Down(Heap heap, int at, int id)
    {
        while (true)
        {
            var child = (2 * at) + 1;
            if (child >= heap.Count)
                break;
            if (child + 1 < heap.Count && Before(heap.Ids[child + 1], heap.Ids[child]))
                child++;
            if (!Before(heap.Ids[child], id))
                break;
            Place(heap, at, heap.Ids[child]);
            at = child;
        }
        Place(heap, at, id);
    }

    void Place(Heap heap, int at, int id)
    {
        heap.Ids[at] = id;
        entries.Items[id].Position = at;
    }
}
