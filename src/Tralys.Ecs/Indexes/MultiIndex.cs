using System.Runtime.InteropServices;

namespace Tralys.Ecs;

/// <summary>Key → every entity holding it. Pending-destroy entities are never listed; detached ones only through
/// <see cref="IncludeDetached"/>.</summary>
public readonly ref struct MultiIndex<TKey>
    where TKey : notnull
{
    readonly MultiStore<TKey>? store;
    readonly bool includeDetached;

    internal MultiIndex(MultiStore<TKey>? store, bool includeDetached)
    {
        this.store = store;
        this.includeDetached = includeDetached;
    }

    /// <summary>The entities holding <paramref name="key"/>. The list throws once the key gains or loses a holder, which enabling or
    /// disabling the indexed component also does, though one read while the key had none may stay empty.</summary>
    public EntityList Get(scoped in TKey key) =>
        store is null ? default : store.Get(key, includeDetached);

    /// <summary>How many entities hold <paramref name="key"/>.</summary>
    public int Count(scoped in TKey key) => Get(key).Count;

    /// <summary>The same index, also listing detached entities.</summary>
    public MultiIndex<TKey> IncludeDetached() => new(store, true);
}

internal sealed class MultiStore<TKey> : KeyedIndexStore<TKey, MultiStore<TKey>.Entry>
    where TKey : notnull
{
    internal struct Entry : IKeyedEntry<TKey>
    {
        public TKey Key;
        public KeyLane Lane;
        public long Claim;
        public int Position;

        readonly TKey IKeyedEntry<TKey>.Key => Key;

        readonly KeyLane IKeyedEntry<TKey>.Lane => Lane;

        readonly long IKeyedEntry<TKey>.Claim => Claim;
    }

    // Both lanes live as long as the key does, so a list over both sees a holder joining either.
    struct Lanes
    {
        public int Live;
        public int Detached;
    }

    readonly Dictionary<TKey, Lanes> lanes = [];
    readonly ListArena<Entity> lists = new();

    public MultiStore(World world, int type, IndexDeclaration declaration, KeyReader<TKey> reader)
        : base(world, type, declaration, reader) { }

    protected override IndexStore Blank() => new MultiStore<TKey>(world, Type, Declaration, reader);

    public override void Load(IndexStore other)
    {
        var source = (MultiStore<TKey>)other;
        Copies.Load(lanes, source.lanes);
        lists.Load(source.lists);
        entries.Load(source.entries);
    }

    public EntityList Get(scoped in TKey key, bool includeDetached) =>
        lanes.TryGetValue(key, out var held)
            ? new EntityList(lists, held.Live, includeDetached ? held.Detached : -1)
            : default;

    public override void Clear()
    {
        lanes.Clear();
        lists.Clear();
        entries.Clear();
    }

    protected override void Link(int id, TKey key, KeyLane lane, long claim)
    {
        ref var entry = ref entries.Items[id];
        entry.Key = key;
        entry.Lane = lane;
        entry.Claim = claim;
        entry.Position = -1;
        if (lane == KeyLane.Dormant)
            return;
        ref var held = ref CollectionsMarshal.GetValueRefOrAddDefault(
            lanes,
            entry.Key,
            out var exists
        );
        if (!exists)
            held = new Lanes { Live = lists.New(), Detached = lists.New() };
        var list = entry.Lane == KeyLane.Detached ? held.Detached : held.Live;
        entry.Position = lists.Count(list);
        lists.Add(list, entries.Owners[id]);
    }

    protected override void Unlink(int id)
    {
        ref readonly var entry = ref entries.Items[id];
        if (entry.Lane == KeyLane.Dormant)
            return;
        var held = lanes[entry.Key];
        var list = entry.Lane == KeyLane.Detached ? held.Detached : held.Live;
        var last = lists.Count(list) - 1;
        if (entry.Position != last)
        {
            var moved = lists.At(list, last);
            lists.At(list, entry.Position) = moved;
            entries.Items[entries.Slot(moved.Index)].Position = entry.Position;
        }
        lists.RemoveAt(list, last);
        if (lists.Count(held.Live) == 0 && lists.Count(held.Detached) == 0)
        {
            lists.Free(held.Live);
            lists.Free(held.Detached);
            lanes.Remove(entry.Key);
        }
    }
}
