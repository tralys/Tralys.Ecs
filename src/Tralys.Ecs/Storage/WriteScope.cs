using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal interface IReleaseSlot<T>
    where T : struct
{
    bool Compares { get; }

    bool Stale { get; }

    ref T At(int row);

    void ReleaseBuffers(int row, in T before);

    void Stamp(int row);

    void Notify(int row, in T before);

    void Reindex(int row, in T before);
}

internal static class WriteScope
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Before<T, TSlot>(scoped ref TSlot slot, int row)
        where T : struct
        where TSlot : IReleaseSlot<T>, allows ref struct => slot.Compares ? slot.At(row) : default;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Release<T, TSlot>(scoped ref TSlot slot, int row, scoped in T before)
        where T : struct
        where TSlot : IReleaseSlot<T>, allows ref struct
    {
        if (!slot.Compares)
            return false;
        var changed = !ComponentOpsOf<T>.Equals(
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
            ref Unsafe.As<T, byte>(ref slot.At(row))
        );
        if (changed)
        {
            slot.ReleaseBuffers(row, in before);
            slot.Stamp(row);
            slot.Notify(row, in before);
        }
        if (changed || slot.Stale)
            slot.Reindex(row, in before);
        return changed;
    }

    public static void Refuse<T, TSlot>(scoped ref TSlot slot, int row, scoped in T before)
        where T : struct
        where TSlot : IReleaseSlot<T>, allows ref struct
    {
        if (slot.Compares)
            slot.At(row) = before;
    }
}

internal readonly ref struct StoredSlot<T> : IReleaseSlot<T>
    where T : struct
{
    readonly World world;
    readonly ref T value;
    readonly ValueLocation location;
    readonly Entity entity;
    readonly int type;
    readonly bool indexed;
    readonly bool owns;
    readonly bool replaceOnly;
    readonly int refreshes;

    public StoredSlot(
        World world,
        Entity entity,
        int type,
        ref T value,
        scoped in ValueLocation location,
        bool watchesRefreshes = false
    )
    {
        this.world = world;
        this.value = ref value;
        this.location = location;
        this.entity = entity;
        this.type = type;
        indexed = world.hasIndexes && world.layout.IndexBase[type] >= 0;
        owns = world.layout.OwnsBuffers[type];
        replaceOnly = world.layout.ReplaceOnly[type] && location.Kind != LocationKind.Overlay;
        refreshes = watchesRefreshes && indexed ? world.indexRefreshes : -1;
    }

    public bool Compares =>
        location.Kind == LocationKind.Overlay
        || location.IsTracked
        || indexed
        || owns
        || replaceOnly;

    public bool Stale => refreshes >= 0 && world.indexRefreshes != refreshes;

    public bool Indexed => indexed;

    public ref T At(int row) => ref value;

    public void ReleaseBuffers(int row, in T before)
    {
        if (owns)
            world.ReleaseBuffers(type, in before, in value, parallel: false);
    }

    public void Stamp(int row)
    {
        if (location.Kind == LocationKind.Overlay)
            world.EditedRecorded(entity, type);
        else
            world.Stamp(location);
    }

    public void Notify(int row, in T before)
    {
        if (replaceOnly)
            world.ReportReplaced(
                entity,
                type,
                !location.Disabled,
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
                ref Unsafe.As<T, byte>(ref value)
            );
    }

    public void Reindex(int row, in T before)
    {
        if (!indexed)
            return;
        if (Stale)
            world.RefreshIndexes(entity, type);
        else
            world.RefreshChangedIndexes(entity, type, in before, in value);
    }
}

// Lives in a recorded change, which stamps it when it applies.
internal readonly ref struct RecordedSlot<T> : IReleaseSlot<T>
    where T : struct
{
    readonly ref T value;
    readonly World? serial;
    readonly World? indexes;
    readonly World? buffers;
    readonly CommandBuffer? buffer;
    readonly Entity entity;
    readonly int type;

    public RecordedSlot(
        ref T value,
        Entity entity,
        int type,
        World? serial,
        World? indexes,
        World? buffers,
        CommandBuffer? buffer
    )
    {
        this.value = ref value;
        this.entity = entity;
        this.type = type;
        this.serial = serial;
        this.indexes = indexes;
        this.buffers = buffers;
        this.buffer = buffer;
    }

    public bool Compares => serial is not null || indexes is not null || buffers is not null;

    public bool Stale => false;

    public ref T At(int row) => ref value;

    public void ReleaseBuffers(int row, in T before) =>
        buffers?.ReleaseBuffers(type, in before, in value, buffer is not null);

    public void Stamp(int row) => serial?.EditedRecorded(entity, type);

    public void Notify(int row, in T before) { }

    public void Reindex(int row, in T before) =>
        indexes?.IndexWritten(entity, type, buffer, in before, in value);
}

internal readonly ref struct SparseSlot<T> : IReleaseSlot<T>
    where T : struct
{
    readonly SparseStorage<T> storage;
    readonly bool tracks;
    readonly ulong version;
    readonly World? indexes;
    readonly World? buffers;
    readonly CommandBuffer? buffer;

    public SparseSlot(
        SparseStorage<T> storage,
        bool tracks,
        ulong version,
        World? indexes,
        World? buffers,
        CommandBuffer? buffer
    )
    {
        this.storage = storage;
        this.tracks = tracks;
        this.version = version;
        this.indexes = indexes;
        this.buffers = buffers;
        this.buffer = buffer;
    }

    public bool Compares => tracks || indexes is not null || buffers is not null;

    public bool Stale => false;

    public ref T At(int row) => ref storage.Values[row];

    public void ReleaseBuffers(int row, in T before) =>
        buffers?.ReleaseBuffers(
            storage.Type,
            in before,
            in storage.Values[row],
            buffer is not null
        );

    public void Stamp(int row)
    {
        if (tracks)
            storage.Stamp(row, version);
    }

    public void Notify(int row, in T before) { }

    public void Reindex(int row, in T before) =>
        indexes?.IndexWritten(
            storage.Owners[row],
            storage.Type,
            buffer,
            in before,
            in storage.Values[row]
        );
}

// Playback stamps once the enable flip is known and refreshes indexes per fold, so this slot leaves both to it.
internal readonly ref struct PlaybackSlot<T> : IReleaseSlot<T>
    where T : struct
{
    readonly World world;
    readonly ref World.TypeState state;
    readonly ref T value;

    public PlaybackSlot(World world, ref World.TypeState state, ref T value)
    {
        this.world = world;
        this.state = ref state;
        this.value = ref value;
    }

    public bool Compares => true;

    public bool Stale => false;

    public ref T At(int row) => ref value;

    public void ReleaseBuffers(int row, in T before)
    {
        if (world.layout.OwnsBuffers[state.Type])
            world.ReleaseBuffers(state.Type, in before, in value, parallel: false);
    }

    public void Stamp(int row) { }

    public void Notify(int row, in T before)
    {
        if (world.layout.ReplaceOnly[state.Type])
            world.Replaced(
                ref state,
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
                ref Unsafe.As<T, byte>(ref value)
            );
    }

    public void Reindex(int row, in T before) { }
}
