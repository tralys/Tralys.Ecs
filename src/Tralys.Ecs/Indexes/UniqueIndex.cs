using System.Runtime.InteropServices;

namespace Tralys.Ecs;

/// <summary>Key → the one entity holding it. Pending-destroy entities are never found; detached ones only through
/// <see cref="IncludeDetached"/>, which prefers a live holder.</summary>
public readonly ref struct UniqueIndex<TKey>
    where TKey : notnull
{
    readonly UniqueStore<TKey>? store;
    readonly bool includeDetached;

    internal UniqueIndex(UniqueStore<TKey>? store, bool includeDetached)
    {
        this.store = store;
        this.includeDetached = includeDetached;
    }

    /// <summary>The entity holding <paramref name="key"/>; false when none does.</summary>
    public bool TryGet(in TKey key, out Entity entity)
    {
        if (store is not null)
            return store.TryGet(key, includeDetached, out entity);
        entity = default;
        return false;
    }

    /// <summary>The entity holding <paramref name="key"/>.</summary>
    /// <exception cref="KeyNotFoundException">No entity holds <paramref name="key"/>.</exception>
    public Entity Get(in TKey key) =>
        TryGet(key, out var entity)
            ? entity
            : throw new KeyNotFoundException($"No entity holds the key {key}.");

    /// <summary>Some entity holds <paramref name="key"/>.</summary>
    public bool Contains(in TKey key) => TryGet(key, out _);

    /// <summary>The same index, also finding detached entities.</summary>
    public UniqueIndex<TKey> IncludeDetached() => new(store, true);
}

internal sealed class UniqueStore<TKey> : KeyedIndexStore<TKey, UniqueStore<TKey>.Entry>
    where TKey : notnull
{
    internal struct Entry : IKeyedEntry<TKey>
    {
        public TKey Key;
        public KeyLane Lane;
        public long Claim;
        public int Prev;
        public int Next;

        readonly TKey IKeyedEntry<TKey>.Key => Key;

        readonly KeyLane IKeyedEntry<TKey>.Lane => Lane;

        readonly long IKeyedEntry<TKey>.Claim => Claim;
    }

    struct Head
    {
        public int First;
        public int Last;
        public Entity Holder;
    }

    struct Conflict
    {
        public TKey Key;
        public KeyLane Lane;
        public Entity Incoming;
    }

    readonly bool latestWins;
    readonly bool throws;
    readonly Dictionary<TKey, Head> live = [];
    Dictionary<TKey, Head>? detached;
    Conflict[] conflicts = [];
    int conflictCount;

    public UniqueStore(World world, int type, IndexDeclaration declaration, KeyReader<TKey> reader)
        : base(world, type, declaration, reader)
    {
        latestWins = declaration.OnConflict == ConflictPolicy.ReplaceExisting;
        throws = declaration.OnConflict == ConflictPolicy.Throw;
    }

    protected override IndexStore Blank() =>
        new UniqueStore<TKey>(world, Type, Declaration, reader);

    public override void Load(IndexStore other)
    {
        var source = (UniqueStore<TKey>)other;
        Copies.Load(live, source.live);
        Copies.Load(ref detached, source.detached);
        entries.Load(source.entries);
        Copies.Load(ref conflicts, source.conflicts, source.conflictCount);
        conflictCount = source.conflictCount;
    }

    public bool TryGet(in TKey key, bool includeDetached, out Entity entity)
    {
        if (
            live.TryGetValue(key, out var head)
            || (includeDetached && detached is not null && detached.TryGetValue(key, out head))
        )
        {
            entity = head.Holder;
            return true;
        }
        entity = default;
        return false;
    }

    public override void Clear()
    {
        base.Clear();
        Array.Clear(conflicts, 0, conflictCount);
        conflictCount = 0;
    }

    protected override void UnlinkAll()
    {
        live.Clear();
        detached?.Clear();
    }

    public override bool HasConflicts => conflictCount > 0;

    public override void TakeConflicts(List<IndexConflict> into)
    {
        var name = $"{world.registry[Type].Name}.{Declaration.Name}";
        var start = into.Count;
        var kept = 0;
        for (var i = 0; i < conflictCount; i++)
        {
            ref readonly var conflict = ref conflicts[i];
            var id = entries.Find(conflict.Incoming);
            if (id < 0)
                continue;
            ref readonly var entry = ref entries.Items[id];
            if (entry.Lane != conflict.Lane || !Keys.Equals(entry.Key, conflict.Key))
                continue;
            var holder = Heads(entry.Lane)[entry.Key].Holder;
            if (holder == conflict.Incoming)
                continue;
            if (world.ConflictWaits(holder, conflict.Incoming, entry.Lane))
            {
                conflicts[kept++] = conflict;
                continue;
            }
            var found = new IndexConflict(name, conflict.Key, holder, conflict.Incoming);
            if (!into.Skip(start).Contains(found))
                into.Add(found);
        }
        Array.Clear(conflicts, kept, conflictCount - kept);
        conflictCount = kept;
    }

    Dictionary<TKey, Head> Heads(KeyLane lane) => lane == KeyLane.Detached ? detached ??= [] : live;

    // A chain stays in write order, so its holder is the latest or earliest write whatever order a playback applied them in.
    protected override void Link(int id, TKey key, KeyLane lane, long claim)
    {
        var items = entries.Items;
        ref var entry = ref items[id];
        entry.Key = key;
        entry.Lane = lane;
        entry.Claim = claim;
        entry.Prev = entry.Next = -1;
        if (lane == KeyLane.Dormant)
            return;
        var owner = entries.Owners[id];
        ref var head = ref CollectionsMarshal.GetValueRefOrAddDefault(
            Heads(entry.Lane),
            entry.Key,
            out var exists
        );
        if (!exists)
        {
            head = new Head
            {
                First = id,
                Last = id,
                Holder = owner,
            };
            return;
        }
        var after = head.Last;
        while (after >= 0 && Precedes(id, after))
            after = items[after].Prev;
        entry.Prev = after;
        entry.Next = after >= 0 ? items[after].Next : head.First;
        if (entry.Next >= 0)
            items[entry.Next].Prev = id;
        else
            head.Last = id;
        if (after >= 0)
            items[after].Next = id;
        else
            head.First = id;
        head.Holder = entries.Owners[latestWins ? head.Last : head.First];
        if (throws && !relinking)
            Contest(
                entry.Key,
                entry.Lane,
                head.Holder == owner ? entries.Owners[entry.Next] : owner
            );
    }

    protected override void Unlink(int id)
    {
        var items = entries.Items;
        ref readonly var entry = ref items[id];
        if (entry.Lane == KeyLane.Dormant)
            return;
        var lane = Heads(entry.Lane);
        if (entry.Prev < 0 && entry.Next < 0)
        {
            lane.Remove(entry.Key);
            return;
        }
        ref var head = ref CollectionsMarshal.GetValueRefOrNullRef(lane, entry.Key);
        if (entry.Prev >= 0)
            items[entry.Prev].Next = entry.Next;
        else
            head.First = entry.Next;
        if (entry.Next >= 0)
            items[entry.Next].Prev = entry.Prev;
        else
            head.Last = entry.Prev;
        if (head.Holder == entries.Owners[id])
            head.Holder = entries.Owners[latestWins ? head.Last : head.First];
    }

    void Contest(in TKey key, KeyLane lane, Entity incoming)
    {
        if (conflictCount == conflicts.Length)
            Array.Resize(ref conflicts, Math.Max(4, conflictCount * 2));
        conflicts[conflictCount++] = new Conflict
        {
            Key = key,
            Lane = lane,
            Incoming = incoming,
        };
        if (conflictCount == 1)
            world.Contested(this);
    }
}
