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
        where TSlot : IReleaseSlot<T>, allows ref struct => Before(slot.Compares, in slot.At(row));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Before<T>(bool compares, scoped in T value)
        where T : struct => compares ? value : default;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Owes<T>(
        bool compares,
        bool stale,
        scoped in T before,
        scoped in T value,
        out bool changed
    )
        where T : struct
    {
        changed = compares && !Same(in before, in value);
        return changed || (compares && stale);
    }

    // A row with no value owes nothing; one whose type an index refresh reached while the body ran is reindexed whatever its value.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Owes<T>(
        bool compares,
        scoped in TermWrite<T> write,
        scoped in T value,
        int refreshes
    )
        where T : struct =>
        compares
        && !Unsafe.IsNullRef(in value)
        && (!Same(in write.Before, in value) || write.Refreshes != refreshes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Same<T>(scoped in T before, scoped in T value)
        where T : struct =>
        ComponentOpsOf<T>.Equals(
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value))
        );

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Release<T, TSlot>(scoped ref TSlot slot, int row, scoped in T before)
        where T : struct
        where TSlot : IReleaseSlot<T>, allows ref struct
    {
        if (!Owes(slot.Compares, slot.Stale, in before, in slot.At(row), out var changed))
            return false;
        if (changed)
        {
            slot.ReleaseBuffers(row, in before);
            slot.Stamp(row);
            slot.Notify(row, in before);
        }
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

internal readonly ref struct ComponentSlot<T> : IReleaseSlot<T>
    where T : struct
{
    readonly World world;
    readonly ref T value;
    readonly ValueLocation location;
    readonly Entity entity;
    readonly int type;
    readonly CommandBuffer? buffer;
    readonly bool stamped;
    readonly bool indexed;
    readonly bool owns;
    readonly bool replaceOnly;
    readonly int refreshes;

    public ComponentSlot(
        World world,
        Entity entity,
        int type,
        ref T value,
        scoped in ValueLocation location,
        CommandBuffer? buffer = null,
        int refreshes = -1
    )
    {
        this.world = world;
        this.value = ref value;
        this.location = location;
        this.entity = entity;
        this.type = type;
        this.buffer = buffer;
        stamped =
            location.Kind == LocationKind.Overlay
                ? world.registry[type].IsStamped
                : location.IsTracked;
        indexed = world.hasIndexes && world.layout.IndexBase[type] >= 0;
        owns = world.layout.OwnsBuffers[type];
        replaceOnly = world.layout.ReplaceOnly[type] && location.Kind != LocationKind.Overlay;
        this.refreshes = refreshes;
    }

    public ref T Value => ref value;

    public Entity Entity => entity;

    public ComponentSlot<T> Relocated()
    {
        ref var current = ref world.Locate<T>(entity, type, out var at);
        return new ComponentSlot<T>(world, entity, type, ref current, in at, buffer, refreshes);
    }

    public bool Indexed => indexed;

    public bool Compares => stamped || indexed || owns || replaceOnly;

    bool IReleaseSlot<T>.Compares => Compares;

    bool IReleaseSlot<T>.Stale => world.RefreshedSince(type, refreshes);

    ref T IReleaseSlot<T>.At(int row) => ref value;

    void IReleaseSlot<T>.ReleaseBuffers(int row, in T before)
    {
        if (!owns)
            return;
        if (buffer is null)
            world.ReleaseBuffers(type, in before, in value);
        else if (world.BuffersRefused(type, in before, in value) is { } refused)
        {
            value = before;
            world.NoteRefused(type, in before, buffer);
            throw refused;
        }
    }

    // A partitioned run took its tracking scope when the chunk opened; a serial write reads the scope open at release.
    void IReleaseSlot<T>.Stamp(int row)
    {
        if (
            !stamped
            || !ComponentChange.Stamps(true, false, buffer is not null || world.Tracking, false)
        )
            return;
        switch (location.Kind)
        {
            case LocationKind.Overlay when buffer is not null:
                if (world.Tracking)
                    buffer.RecordTrackedEdit(entity, type);
                break;
            case LocationKind.Overlay:
                world.EditedRecorded(entity, type);
                break;
            case LocationKind.Column when location.Archetype is { } archetype:
                archetype.Stamp(location.Tracked, location.Row, world.version);
                break;
            case LocationKind.Sparse when location.Sparse is { } storage:
                storage.Stamp(location.Row, world.version);
                break;
        }
    }

    void IReleaseSlot<T>.Notify(int row, in T before)
    {
        if (!replaceOnly)
            return;
        var change = ComponentChange.Of(
            true,
            !location.Disabled,
            true,
            !location.Disabled,
            replaced: true
        );
        var (old, replacement) = change.HearReplace
            ? world.observers.CaptureReplace(
                type,
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
                ref Unsafe.As<T, byte>(ref value)
            )
            : (-1, -1);
        world.Report(
            change,
            entity,
            type,
            default,
            -1,
            old,
            replacement,
            ref Unsafe.NullRef<byte>()
        );
    }

    void IReleaseSlot<T>.Reindex(int row, in T before)
    {
        if (!indexed)
            return;
        if (world.RefreshedSince(type, refreshes))
            world.RefreshIndexes(entity, type);
        else
            world.IndexWritten(entity, type, buffer, in before, in value);
    }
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

    bool IReleaseSlot<T>.Compares => true;

    bool IReleaseSlot<T>.Stale => false;

    ref T IReleaseSlot<T>.At(int row) => ref value;

    void IReleaseSlot<T>.ReleaseBuffers(int row, in T before)
    {
        if (world.layout.OwnsBuffers[state.Type])
            world.ReleaseBuffers(state.Type, in before, in value);
    }

    void IReleaseSlot<T>.Stamp(int row) { }

    void IReleaseSlot<T>.Notify(int row, in T before)
    {
        if (!world.layout.ReplaceOnly[state.Type])
            return;
        state.Replaced = true;
        (state.ReplacedOld, state.ReplacedNew) = world.observers.CaptureReplace(
            state.Type,
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
            ref Unsafe.As<T, byte>(ref value)
        );
    }

    void IReleaseSlot<T>.Reindex(int row, in T before) { }
}
