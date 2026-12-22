using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

/// <summary>One key of a <see cref="ConflictPolicy.Throw"/> unique index that a second entity took while another held it.</summary>
public readonly record struct IndexConflict(
    string Index,
    object Key,
    Entity Holder,
    Entity Incoming
)
{
    /// <summary><c>Index: Incoming takes key Key, which Holder already holds.</c></summary>
    public override string ToString() =>
        $"{Index}: {Incoming} takes key {Key}, which {Holder} already holds.";
}

/// <summary>Thrown when a unique index declared with <see cref="ConflictPolicy.Throw"/> sees a second entity take a key, once the world
/// operation that made the conflict has finished and only if the key is still shared then. Every write inside a query walk is part of that
/// walk, so its conflicts are judged as the outermost walk closes, and a conflict that a waiting destroy or detach would settle is judged
/// once that applies. The index stays consistent: the entity that
/// wrote the key earlier keeps it and the later one takes it once the holder leaves it. <see cref="Index"/>, <see cref="Key"/>, <see cref="Holder"/> and
/// <see cref="Incoming"/> describe the first conflict; <see cref="Conflicts"/> lists every one the operation made.</summary>
public sealed class IndexConflictException : InvalidOperationException
{
    /// <summary>An exception for one conflict: <paramref name="incoming"/> took <paramref name="key"/> of <paramref name="index"/> from
    /// <paramref name="holder"/>.</summary>
    public IndexConflictException(string index, object key, Entity holder, Entity incoming)
        : this([new IndexConflict(index, key, holder, incoming)]) { }

    internal IndexConflictException(IReadOnlyList<IndexConflict> conflicts)
        : base(string.Join(Environment.NewLine, conflicts)) => Conflicts = conflicts;

    /// <summary>Every conflict the operation made; never empty.</summary>
    public IReadOnlyList<IndexConflict> Conflicts { get; }

    /// <summary>The first conflict's index, as the component's fully qualified name and the index's accessor suffix, such as
    /// <c>Game.Unit.ById</c>.</summary>
    public string Index => Conflicts[0].Index;

    /// <summary>The first conflict's key.</summary>
    public object Key => Conflicts[0].Key;

    /// <summary>The first conflict's earlier holder, which keeps the key.</summary>
    public Entity Holder => Conflicts[0].Holder;

    /// <summary>The first conflict's later writer of the key, which takes it once the holder leaves it.</summary>
    public Entity Incoming => Conflicts[0].Incoming;
}

internal abstract class IndexStore
{
    protected readonly World world;
    public readonly int Type;
    public readonly IndexDeclaration Declaration;

    protected IndexStore(World world, int type, IndexDeclaration declaration)
    {
        this.world = world;
        Type = type;
        Declaration = declaration;
    }

    protected abstract IndexStore Blank();

    public abstract void Load(IndexStore source);

    public IndexStore Clone()
    {
        var copy = Blank();
        copy.Load(this);
        return copy;
    }

    // A position of 0 is a write now; playback passes the position of the call a record was made at.
    public abstract void Refresh(Entity entity, long position);

    public abstract void Refresh(Entity entity, ref byte value, long position);

    // The key was written at the position even if it reads as it did, as a key changed and changed back within one playback round.
    public abstract void Claim(Entity entity, long position);

    public abstract bool KeyChanged(ref byte before, ref byte after);

    public abstract void Remove(Entity entity);

    public abstract void Clear();

    public virtual void TakeConflicts(List<IndexConflict> into) { }

    public virtual bool HasConflicts => false;
}

// Dormant holds a pending-destroy entity's entry out of every lookup, so a rescue returns it to its place.
internal enum KeyLane : sbyte
{
    Gone = -1,
    Live,
    Detached,
    Dormant,
}

internal interface IKeyedEntry<TKey>
{
    TKey Key { get; }

    KeyLane Lane { get; }

    long Claim { get; }
}

// An entry sits at the call that last wrote its key: a lane move keeps it there, and a write applied after a later one never lowers it.
internal abstract class KeyedIndexStore<TKey, TEntry> : IndexStore
    where TKey : notnull
    where TEntry : struct, IKeyedEntry<TKey>
{
    protected static readonly EqualityComparer<TKey> Keys = EqualityComparer<TKey>.Default;

    protected readonly KeyReader<TKey> reader;
    protected readonly IndexEntries<TEntry> entries = new();

    // Set while every entry is linked anew: a conflict met then was reported when it arose.
    protected bool relinking;

    protected KeyedIndexStore(
        World world,
        int type,
        IndexDeclaration declaration,
        KeyReader<TKey> reader
    )
        : base(world, type, declaration) => this.reader = reader;

    public sealed override void Refresh(Entity entity, long position)
    {
        if (Keyed(entity, ref Unsafe.NullRef<byte>(), out var key))
            Refresh(entity, key, position, claims: false);
        else
            Unkey(entity);
    }

    public sealed override void Refresh(Entity entity, ref byte value, long position)
    {
        if (Keyed(entity, ref value, out var key))
            Refresh(entity, key, position, claims: false);
        else
            Unkey(entity);
    }

    public sealed override void Claim(Entity entity, long position)
    {
        if (Keyed(entity, ref Unsafe.NullRef<byte>(), out var key))
            Refresh(entity, key, position, claims: true);
        else
            Unkey(entity);
    }

    bool Keyed(Entity entity, ref byte value, [MaybeNullWhen(false)] out TKey key)
    {
        try
        {
            return Unsafe.IsNullRef(ref value)
                ? reader.TryRead(world, entity, out key)
                : reader.TryReadFrom(world, entity, ref value, out key);
        }
        catch (Exception error)
        {
            world.KeyFailed(error);
            key = default;
            return false;
        }
    }

    void Unkey(Entity entity)
    {
        var id = Own(entity);
        if (id >= 0)
            Drop(id);
    }

    void Refresh(Entity entity, TKey key, long position, bool claims)
    {
        var id = Own(entity);
        var lane = world.IndexLane(entity);
        if (lane == KeyLane.Gone)
        {
            if (id >= 0)
                Drop(id);
            return;
        }
        if (id < 0)
        {
            Admit(entries.Add(entity), key, lane, ClaimAt(position));
            return;
        }
        bool rekeyed;
        try
        {
            rekeyed = !Keys.Equals(entries.Items[id].Key, key);
        }
        catch (Exception error)
        {
            world.KeyFailed(error);
            Drop(id);
            return;
        }
        ref readonly var entry = ref entries.Items[id];
        var claim = claims || rekeyed ? Math.Max(entry.Claim, ClaimAt(position)) : entry.Claim;
        if (!rekeyed && entry.Lane == lane && claim == entry.Claim)
            return;
        if (Unlinked(id))
            Admit(id, key, lane, claim);
        else
            entries.Free(id);
    }

    void Admit(int id, TKey key, KeyLane lane, long claim)
    {
        try
        {
            Link(id, key, lane, claim);
        }
        catch (Exception error)
        {
            world.KeyFailed(error);
            entries.Free(id);
        }
    }

    // Unlinking re-runs a stored key's Equals, GetHashCode or ordering; if one throws, the rest relinks without it.
    bool Unlinked(int id)
    {
        try
        {
            Unlink(id);
            return true;
        }
        catch (Exception error)
        {
            world.KeyFailed(error);
            Relink(id);
            return false;
        }
    }

    void Relink(int skipped)
    {
        UnlinkAll();
        relinking = true;
        try
        {
            for (var id = 0; id < entries.Allocated; id++)
            {
                if (id == skipped || entries.Owners[id].IsDefault)
                    continue;
                ref readonly var entry = ref entries.Items[id];
                Admit(id, entry.Key, entry.Lane, entry.Claim);
            }
        }
        finally
        {
            relinking = false;
        }
    }

    long ClaimAt(long position) => position != 0 ? position : world.IndexTick();

    // Entries sharing a claim come from one call, so the entity index orders them alike on every path.
    protected bool Precedes(int a, int b)
    {
        ref readonly var x = ref entries.Items[a];
        ref readonly var y = ref entries.Items[b];
        return x.Claim < y.Claim
            || (x.Claim == y.Claim && entries.Owners[a].Index < entries.Owners[b].Index);
    }

    // A comparison that throws counts as a move: the refresh that follows reads the key afresh and reports what throws then.
    public sealed override bool KeyChanged(ref byte before, ref byte after)
    {
        try
        {
            return reader.KeyChanged(ref before, ref after);
        }
        catch
        {
            return true;
        }
    }

    public sealed override void Remove(Entity entity)
    {
        var id = entries.Slot(entity.Index);
        if (id >= 0)
            Drop(id);
    }

    public override void Clear()
    {
        UnlinkAll();
        entries.Clear();
    }

    int Own(Entity entity)
    {
        var id = entries.Slot(entity.Index);
        if (id >= 0 && entries.Owners[id] != entity)
        {
            Drop(id);
            return -1;
        }
        return id;
    }

    void Drop(int id)
    {
        Unlinked(id);
        entries.Free(id);
    }

    // Every call on the key precedes the first change, so a throw leaves the store as it was.
    protected abstract void Link(int id, TKey key, KeyLane lane, long claim);

    protected abstract void Unlink(int id);

    // Entries keep their keys, lanes and claims.
    protected abstract void UnlinkAll();
}

internal abstract class KeyReader<TKey>
    where TKey : notnull
{
    public abstract bool TryRead(World world, Entity entity, [MaybeNullWhen(false)] out TKey key);

    public abstract bool TryReadFrom(World world, Entity entity, ref byte value, out TKey key);

    public abstract bool KeyChanged(ref byte before, ref byte after);
}

internal sealed class KeyReader<TComponent, TKey, TKeyer>(bool perParent) : KeyReader<TKey>
    where TComponent : struct
    where TKey : notnull
    where TKeyer : IIndexKey<TComponent, TKey>
{
    public override bool TryRead(World world, Entity entity, [MaybeNullWhen(false)] out TKey key)
    {
        ref var value = ref world.Locate<TComponent>(
            entity,
            ComponentType<TComponent>.Index,
            out _
        );
        if (Unsafe.IsNullRef(ref value))
        {
            key = default;
            return false;
        }
        return TryReadFrom(world, entity, ref Unsafe.As<TComponent, byte>(ref value), out key);
    }

    public override bool TryReadFrom(World world, Entity entity, ref byte value, out TKey key) =>
        TKeyer.TryOf(
            in Unsafe.As<byte, TComponent>(ref value),
            perParent ? world.hierarchy.ParentOf(entity) : default,
            out key
        );

    public override bool KeyChanged(ref byte before, ref byte after)
    {
        var had = TKeyer.TryOf(in Unsafe.As<byte, TComponent>(ref before), default, out var was);
        var has = TKeyer.TryOf(in Unsafe.As<byte, TComponent>(ref after), default, out var now);
        return had != has || (had && !EqualityComparer<TKey>.Default.Equals(was, now));
    }
}

internal sealed class IndexEntries<T>
    where T : struct
{
    EntityMap map = new();
    public T[] Items = new T[16];
    public Entity[] Owners = new Entity[16];
    int count;
    int[] free = new int[16];
    int freeCount;

    // Items and Owners grow together, so they keep one length.
    public void Load(IndexEntries<T> source)
    {
        map.Load(source.map);
        if (Items.Length < source.count)
        {
            Items = new T[source.Items.Length];
            Owners = new Entity[source.Items.Length];
        }
        Copies.Load(ref Items, source.Items, source.count);
        Copies.Load(ref Owners, source.Owners, source.count);
        count = source.count;
        Copies.Load(ref free, source.free, source.freeCount);
        freeCount = source.freeCount;
    }

    // Every id handed out so far; a freed one has no owner.
    public int Allocated => count;

    public int Slot(uint index) => map.Get(index);

    public int Find(Entity entity)
    {
        var id = map.Get(entity.Index);
        return id >= 0 && Owners[id] == entity ? id : -1;
    }

    public int Add(Entity entity)
    {
        int id;
        if (freeCount > 0)
            id = free[--freeCount];
        else
        {
            id = count++;
            if (id == Items.Length)
            {
                Array.Resize(ref Items, id * 2);
                Array.Resize(ref Owners, id * 2);
            }
        }
        Items[id] = default;
        Owners[id] = entity;
        map.Set(entity.Index, id);
        return id;
    }

    public void Free(int id)
    {
        map.Remove(Owners[id].Index);
        Owners[id] = default;
        Items[id] = default;
        if (freeCount == free.Length)
            Array.Resize(ref free, freeCount * 2);
        free[freeCount++] = id;
    }

    public void Clear()
    {
        map.Clear();
        Array.Clear(Items, 0, count);
        Array.Clear(Owners, 0, count);
        count = 0;
        freeCount = 0;
    }
}
