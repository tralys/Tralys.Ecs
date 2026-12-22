using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal enum LocationKind : byte
{
    None,
    Column,
    Tag,
    Sparse,
    Overlay,
}

internal struct ValueLocation
{
    public LocationKind Kind;
    public Archetype? Archetype;
    public int Row;
    public int Tracked;
    public SparseStorage? Sparse;
    public bool Disabled;
    public bool FlipRecorded;

    public readonly bool IsTracked =>
        (Kind == LocationKind.Column && Tracked >= 0)
        || (Kind == LocationKind.Sparse && Tracked >= 0);
}

internal enum Presence : byte
{
    Absent,
    Disabled,
    Enabled,
}

public sealed partial class World
{
    internal readonly CommandBuffer stage;
    internal readonly PendingOverlay overlay;
    internal readonly ChangeTracking changes;
    internal readonly ObserverRegistry observers;

    /// <summary>Per-consumer change cursors over this world's row stamps, and watches over its structural changes.</summary>
    public ChangeTracking Changes => changes;

    /// <summary>This world's read-only view, as a query body's <see cref="WorldReader"/> parameter sees it.</summary>
    public WorldReader Reader => new(this);

    /// <summary>This world's lifecycle observers; every event reaches them at the next playback point, in operation order.</summary>
    public ObserverRegistry Observers => observers;

    // Empty on purpose: a member that calls it is marked as changing structure.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [Effect(Effects.Structural)]
    static void Structural() { }

    /// <summary>The entity has <typeparamref name="T"/>, counting pending changes; a disabled <see cref="EnableableAttribute"/> one reads
    /// as absent, as in queries. False when the entity does not exist.</summary>
    [Effect(Effects.None)]
    public bool Has<T>(Entity entity)
        where T : struct, IComponent
    {
        ref var slot = ref allocator.Current(entity);
        return !Unsafe.IsNullRef(ref slot) && Holds(slot, entity, registry.IndexOf<T>(), false);
    }

    /// <summary>The entity stores <typeparamref name="T"/>, enabled or disabled, counting pending changes; false when it does not exist.
    /// With <see cref="TryGetStored{T}"/>, the only read that sees a disabled component.</summary>
    [Effect(Effects.None)]
    public bool HasStored<T>(Entity entity)
        where T : struct, IComponent
    {
        ref var slot = ref allocator.Current(entity);
        return !Unsafe.IsNullRef(ref slot) && Holds(slot, entity, registry.IndexOf<T>(), true);
    }

    internal bool IsPresent(Entity entity, int type) =>
        Holds(allocator.Slots[entity.Index], entity, type, false);

    internal bool IsStored(Entity entity, int type) =>
        Holds(allocator.Slots[entity.Index], entity, type, true);

    bool Holds(in EntitySlot slot, Entity entity, int type, bool disabledToo) =>
        PresenceOf(slot, entity, type) switch
        {
            Presence.Enabled => true,
            Presence.Disabled => disabledToo,
            _ => false,
        };

    Presence PresenceOf(in EntitySlot slot, Entity entity, int type) =>
        Recorded(slot, entity, type, out var presence, out _, out _)
            ? presence
            : StoredPresence(slot, entity, type);

    // A recorded flip of a stored component overlays only the bit, so its value stays in storage.
    bool Recorded(
        in EntitySlot slot,
        Entity entity,
        int type,
        out Presence presence,
        out bool inStorage,
        out int payload
    )
    {
        if (
            !slot.Pending
            || !overlay.TryGet(entity.Index, type, out var present, out var enabled, out payload)
        )
        {
            presence = Presence.Absent;
            inStorage = false;
            payload = -1;
            return false;
        }
        presence =
            !present ? Presence.Absent
            : enabled ? Presence.Enabled
            : Presence.Disabled;
        inStorage = payload == PendingOverlay.Stored;
        return true;
    }

    Presence StoredPresence(in EntitySlot slot, Entity entity, int type)
    {
        if (!layout.Enableable[type])
            return StoredIn(slot, entity, type) ? Presence.Enabled : Presence.Absent;
        return slot.Archetype?.EnableSlot(type) is not (int enable and >= 0) ? Presence.Absent
            : slot.Archetype.IsEnabled(enable, slot.Row) ? Presence.Enabled
            : Presence.Disabled;
    }

    internal bool StoredIn(in EntitySlot slot, Entity entity, int type) =>
        layout.Class[type] switch
        {
            StorageClass.Column or StorageClass.SignatureTag => slot.Archetype?.Signature.Has(type)
                == true,
            StorageClass.Sparse => sparse[layout.SparseSlot[type]]?.Contains(entity.Index) == true,
            StorageClass.SparseTag => sparseTags[layout.SparseTagSlot[type]]?.Contains(entity.Index)
                == true,
            _ => false,
        };

    /// <summary>The component by <c>ref readonly</c>, pending adds included; the ref is valid until the next structural change.</summary>
    /// <exception cref="InvalidOperationException">The entity lacks <typeparamref name="T"/>, holds it disabled, or does not
    /// exist.</exception>
    [Effect(Effects.None)]
    public ref readonly T Get<T>(Entity entity)
        where T : struct, IComponent
    {
        ref var value = ref Read<T>(entity);
        if (Unsafe.IsNullRef(ref value))
            ThrowMissing<T>(entity);
        return ref value;
    }

    /// <summary>Copies the component out; false when the entity lacks it, holds it disabled, or does not exist.</summary>
    [Effect(Effects.None)]
    public bool TryGet<T>(Entity entity, out T value)
        where T : struct, IComponent
    {
        ref var found = ref Read<T>(entity);
        if (Unsafe.IsNullRef(ref found))
        {
            value = default;
            return false;
        }
        value = found;
        return true;
    }

    /// <summary>Copies the stored component out, enabled or disabled; false when the entity lacks it or does not exist.</summary>
    [Effect(Effects.None)]
    public bool TryGetStored<T>(Entity entity, out T value)
        where T : struct, IComponent
    {
        ref var found = ref LocateStored<T>(entity, registry.IndexOf<T>(), out _);
        if (Unsafe.IsNullRef(ref found))
        {
            value = default;
            return false;
        }
        value = found;
        return true;
    }

    /// <summary>The component by <c>ref readonly</c>, or an empty optional when the entity lacks it, holds it disabled, or does not
    /// exist.</summary>
    [Effect(Effects.None)]
    public Optional<T> Find<T>(Entity entity)
        where T : struct, IComponent
    {
        if (!checkBorrows)
            return new Optional<T>(ref Read<T>(entity));
        var type = registry.IndexOf<T>();
        ref var value = ref Locate<T>(entity, type, out var location);
        return new Optional<T>(ref value, BorrowCheck.Of(MovesOf<T>(in location, type)));
    }

    internal IMoveCount? MovesOf<T>(in ValueLocation location, int type)
        where T : struct =>
        location.Kind switch
        {
            LocationKind.Column => this,
            LocationKind.Sparse => location.Sparse,
            LocationKind.Overlay => stage.Payloads<T>(type),
            _ => null,
        };

    /// <summary>A scoped write of the present component: the row is stamped on dispose only if its value changed.</summary>
    /// <exception cref="InvalidOperationException">The entity lacks <typeparamref name="T"/>, holds it disabled, or does not
    /// exist.</exception>
    [Effect(Effects.Mutates)]
    [Writes]
    public ComponentEdit<T> Edit<T>(Entity entity)
        where T : struct, IMutableComponent
    {
        CheckWritable();
        ref var value = ref Locate<T>(entity, registry.IndexOf<T>(), out var location);
        if (Unsafe.IsNullRef(ref value))
            ThrowMissing<T>(entity);
        return new ComponentEdit<T>(this, ref value, location, entity);
    }

    /// <summary>An edit of the component, or one without a value when the entity lacks it, holds it disabled, or does not exist.</summary>
    [Effect(Effects.Mutates)]
    [Writes]
    public ComponentEdit<T> FindEdit<T>(Entity entity)
        where T : struct, IMutableComponent
    {
        CheckWritable();
        ref var value = ref Locate<T>(entity, registry.IndexOf<T>(), out var location);
        return Unsafe.IsNullRef(ref value)
            ? default
            : new ComponentEdit<T>(this, ref value, location, entity);
    }

    /// <summary>An edit of the component, which is first set to <paramref name="initial"/>, and so enabled, when the entity lacks it or
    /// holds it disabled.</summary>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public ComponentEdit<T> EditOrAdd<T>(
        Entity entity,
        in T initial = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IMutableComponent
    {
        if (!Has<T>(entity))
            Set(entity, initial, file: file, line: line);
        return Edit<T>(entity);
    }

    /// <summary>Adds or overwrites, enabling a disabled one; an overwrite stamps only if the value differs. An add or enable waits inside a
    /// query walk, until the walk closes, and inside an observer, until the next playback; reads see it at once.</summary>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public void Set<T>(
        Entity entity,
        in T value,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IComponent
    {
        At(file, line);
        Write(entity, registry.IndexOf<T>(), value);
        ThrowIndexFailures();
    }

    /// <summary>Adds or overwrites the component <paramref name="type"/> from <paramref name="value"/>, its bytes in the component's
    /// layout, as <see cref="Set{T}"/> does: a tag takes an empty span, and an add inside a query walk or an observer waits.</summary>
    /// <exception cref="ArgumentException"><paramref name="type"/> is not in this world's registry or holds managed references, or
    /// <paramref name="value"/> is not <see cref="ComponentDescriptor.Size"/> bytes long.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="type"/> is a relation or rows type, or the write fails as
    /// <see cref="Set{T}"/> would.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public void Set(
        Entity entity,
        ComponentDescriptor type,
        ReadOnlySpan<byte> value,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        var index = ComponentIndex(type);
        if (type.IsManaged)
            throw new ArgumentException(
                $"{type.Name} holds managed references, so it has no byte layout; set it through Set<T>.",
                nameof(type)
            );
        if (value.Length != type.Size)
            throw new ArgumentException(
                $"{type.Name} takes {type.Size} bytes, not {value.Length}.",
                nameof(value)
            );
        type.Column.Write(this, entity, index, value);
        ThrowIndexFailures();
    }

    int ComponentIndex(ComponentDescriptor type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!registry.Contains(type.Index))
            throw new ArgumentException(
                $"{type.Name} is not in this world's registry; pass its assembly's module to Registry.Build.",
                nameof(type)
            );
        CheckComponent(type.Index);
        return type.Index;
    }

    /// <summary>Writes the whole value of a <typeparamref name="T"/> the entity already has, replace-only and indexed components
    /// included. An overwrite stamps only if the value differs.</summary>
    /// <exception cref="InvalidOperationException">The entity has no <typeparamref name="T"/>, or holds it disabled.</exception>
    [Effect(Effects.Mutates)]
    [Writes]
    public void Replace<T>(
        Entity entity,
        in T value,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IComponent
    {
        At(file, line);
        CheckWritable();
        Slot(entity);
        var type = registry.IndexOf<T>();
        ref var current = ref LocateStored<T>(entity, type, out var location);
        if (Unsafe.IsNullRef(ref current) || location.Disabled)
            ThrowNotReplaceable<T>(entity, !Unsafe.IsNullRef(ref current));
        Overwrite(entity, type, ref current, location, value);
        ThrowIndexFailures();
    }

    internal void Write<T>(Entity entity, int type, in T value)
        where T : struct
    {
        CheckWritable();
        ref var slot = ref Slot(entity);
        ref var current = ref Prepare<T>(entity, type, ref slot, out var location, out var kind);
        switch (kind)
        {
            case WriteKind.Record:
                RecordSet(entity, type, value);
                return;
            case WriteKind.Add:
                AddNew(entity, ref slot, type, value);
                return;
        }
        Overwrite(entity, type, ref current, location, value);
        if (kind == WriteKind.Enable)
            Toggle(entity, ref slot, type, true);
    }

    // A batch never moves its entity before it closes, so everything but an overwrite records.
    internal void WriteBatched<T>(Entity entity, in T value, string file, int line)
        where T : struct, IComponent
    {
        At(file, line);
        CheckWritable();
        ref var slot = ref Slot(entity);
        var type = registry.IndexOf<T>();
        ref var current = ref Prepare<T>(entity, type, ref slot, out var location, out var kind);
        if (kind is WriteKind.Add or WriteKind.Record)
            RecordSet(entity, type, value);
        else
            Overwrite(entity, type, ref current, location, value);
        if (kind == WriteKind.Enable)
            RecordFlip(entity, type, true);
        ThrowIndexFailures();
    }

    enum WriteKind : byte
    {
        Overwrite,
        Enable,
        Add,
        Record,
    }

    ref T Prepare<T>(
        Entity entity,
        int type,
        ref EntitySlot slot,
        out ValueLocation location,
        out WriteKind kind
    )
        where T : struct
    {
        ref var current = ref LocateStored<T>(entity, type, out location);
        if (Unsafe.IsNullRef(ref current))
        {
            Structural();
            CheckComponent(type);
            CheckRequires(entity, registry[type]);
            ClaimSingleton(entity, type);
            kind = RecordsStructure(slot) ? WriteKind.Record : WriteKind.Add;
            return ref current;
        }
        if (location.Disabled)
            Structural();
        kind = location.Disabled ? WriteKind.Enable : WriteKind.Overwrite;
        return ref current;
    }

    void Overwrite<T>(Entity entity, int type, ref T current, in ValueLocation location, in T value)
        where T : struct
    {
        if (location.Kind == LocationKind.Tag)
            return;
        var written = location;
        // Playback reports the write with the waiting flip, as one net change from the value kept here.
        if (location.FlipRecorded)
        {
            written.Disabled = true;
            if (overlay.ReportedOf(entity.Index, type) < 0)
                overlay.KeepReported(entity.Index, type, stage.Payloads<T>(type).Add(current));
        }
        var slot = new ComponentSlot<T>(this, entity, type, ref current, in written);
        var before = WriteScope.Before<T, ComponentSlot<T>>(ref slot, 0);
        current = value;
        WriteScope.Release(ref slot, 0, in before);
    }

    /// <summary>Adds the tag, or enables it when disabled; no-op when present. Inside a query walk either waits until the walk closes, and
    /// inside an observer until the next playback; reads see it at once.</summary>
    /// <exception cref="InvalidOperationException">The entity does not exist, lacks a component the tag requires, or the tag is a singleton
    /// another entity holds, enabled or disabled.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public void Add<T>(
        Entity entity,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, ITag => Set(entity, default(T), file: file, line: line);

    /// <summary><see cref="Set{T}"/> when <paramref name="value"/> has a value, otherwise <see cref="Remove{T}"/>.</summary>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public void SetOrRemove<T>(
        Entity entity,
        in T? value,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IComponent
    {
        if (value.HasValue)
            Set(entity, value.GetValueOrDefault(), file: file, line: line);
        else
            Remove<T>(entity, file: file, line: line);
    }

    void AddNew<T>(Entity entity, ref EntitySlot slot, int type, in T value)
        where T : struct
    {
        if (layout.Class[type] is StorageClass.Column or StorageClass.SignatureTag)
            MoveTo(entity, ref slot, WithType(slot.Placed, type));
        AddStored(entity, ref slot, type, ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)));
        RefreshIndexes(entity, type);
    }

    // The entity's archetype already holds a column or signature tag; a sparse type is added to its storage here.
    internal void AddStored(
        Entity entity,
        ref EntitySlot slot,
        int type,
        ref byte value,
        LifecycleReason reason = default
    )
    {
        var state = Adding(type, Tracking);
        ref var stored = ref ApplyState(entity, ref slot, ref state, ref value);
        Report(ChangeOf(in state), entity, type, reason, -1, -1, -1, ref stored);
    }

    // The value rides with the recorded presence change, so playback reports the two as one net change.
    void RecordSet<T>(Entity entity, int type, in T value)
        where T : struct
    {
        StageSet(entity, type, value);
        RefreshIndexes(entity, type);
    }

    internal void CheckComponent(int type)
    {
        if (layout.Class[type] == StorageClass.None)
            throw new InvalidOperationException(
                $"{registry[type].Name} is a relation or rows type, not a component; use Relate or its rows accessor."
            );
    }

    internal void AddSparse<T>(Entity entity, int type, in T value)
        where T : struct =>
        AddStored(
            entity,
            ref allocator.Slots[entity.Index],
            type,
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value))
        );

    /// <summary>Removes the stored component, enabled or disabled; false when the entity stores none or does not exist. Inside a query walk
    /// the removal waits until the walk closes, and inside an observer until the next playback; reads see it at once.</summary>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public bool Remove<T>(
        Entity entity,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IComponent
    {
        At(file, line);
        CheckWritable();
        Structural();
        var removed = RemoveComponent(entity, registry.IndexOf<T>());
        ThrowIndexFailures();
        return removed;
    }

    /// <summary>Removes the stored component <paramref name="type"/>, enabled or disabled, as <see cref="Remove{T}"/> does, and returns
    /// false when the entity stores none or does not exist; inside a query walk or an observer the removal waits.</summary>
    /// <exception cref="ArgumentException"><paramref name="type"/> is not in this world's registry.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="type"/> is a relation or rows type.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public bool Remove(
        Entity entity,
        ComponentDescriptor type,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        CheckWritable();
        Structural();
        var index = ComponentIndex(type);
        var removed = RemoveComponent(entity, index);
        ThrowIndexFailures();
        return removed;
    }

    bool RemoveComponent(Entity entity, int type)
    {
        if (!allocator.IsCurrent(entity) || !IsStored(entity, type))
            return false;
        ref var slot = ref allocator.Slots[entity.Index];
        if (RecordsStructure(slot))
            RecordRemove(entity, type);
        else
            RemoveStored(entity, ref slot, type);
        return true;
    }

    internal bool RemoveBatched<T>(Entity entity, string file, int line)
        where T : struct, IComponent
    {
        At(file, line);
        CheckWritable();
        Structural();
        var type = registry.IndexOf<T>();
        if (!allocator.IsCurrent(entity) || !IsStored(entity, type))
            return false;
        RecordRemove(entity, type);
        ThrowIndexFailures();
        return true;
    }

    void RecordRemove(Entity entity, int type)
    {
        Record(CommandKind.Remove, entity, type);
        ReleaseSingleton(entity, type);
        RefreshIndexes(entity, type);
    }

    void PropagateRemoval(Entity entity, int type)
    {
        if (layout.PropagatesToAncestors[type] || layout.PropagatesToSources[type])
            Propagate(entity, type, version);
    }

    void RemoveStored(Entity entity, ref EntitySlot slot, int type)
    {
        var column = layout.Class[type] is StorageClass.Column or StorageClass.SignatureTag;
        var enabled =
            !column
            || slot.Placed.EnableSlot(type) is not (var enable and >= 0)
            || slot.Placed.IsEnabled(enable, slot.Row);
        var state = Removing(type, enabled, Tracking);
        var change = ChangeOf(in state);
        ref var departing = ref StoredValue(entity, type);
        Vacating(type, ref departing);
        var departed = Departed(change, type, ref departing);
        Report(change, entity, type, default, departed, -1, -1, ref Unsafe.NullRef<byte>());
        if (column)
            MoveTo(entity, ref slot, WithoutType(slot.Placed, type));
        ApplyState(entity, ref slot, ref state, ref Unsafe.NullRef<byte>());
        RefreshIndexes(entity, type);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool WatchesRemoval(int type) =>
        layout.OwnsBuffers[type]
        || (observers.AnyRemove && observers.For(type) is { WantsRemove: true });

    void Vacating(int type, ref byte value)
    {
        if (layout.OwnsBuffers[type] && !Unsafe.IsNullRef(ref value))
            FreeBuffers(type, ref value);
    }

    internal void Departing(
        Entity entity,
        int type,
        ref byte value,
        LifecycleReason reason,
        bool present = true
    )
    {
        Vacating(type, ref value);
        var change = ComponentChange.Destroyed(present);
        var departed = Departed(change, type, ref AsReported(entity, type, ref value));
        Hear(change, entity, type, reason, departed, -1, -1, ref Unsafe.NullRef<byte>());
    }

    /// <summary>Enables or disables the entity's stored <typeparamref name="T"/>, stamping it if the state changes; disabling one the
    /// entity lacks does nothing. Inside a query walk the flip waits until the walk closes, and inside an observer, or while the entity has
    /// changes waiting for playback, until the next playback; reads see it at once.</summary>
    /// <exception cref="InvalidOperationException">Enabling a <typeparamref name="T"/> the entity lacks (add it with <see cref="Set{T}"/>
    /// or <see cref="Add{T}"/>), re-enabling one breaks a unique index, or the entity does not exist.</exception>
    [Effect(Effects.Structural | Effects.Mutates)]
    [Writes]
    public void SetEnabled<T>(
        Entity entity,
        bool enabled,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IEnableable
    {
        At(file, line);
        CheckWritable();
        Structural();
        ref var slot = ref Slot(entity);
        var type = registry.IndexOf<T>();
        if (!Toggle(entity, ref slot, type, enabled) && enabled)
            throw new InvalidOperationException(NoneToEnable(type, entity));
        ThrowIndexFailures();
    }

    bool Toggle(Entity entity, ref EntitySlot slot, int type, bool enabled)
    {
        switch (PresenceOf(slot, entity, type))
        {
            case Presence.Absent:
                return false;
            case Presence.Enabled when enabled:
            case Presence.Disabled when !enabled:
                return true;
        }
        if (RecordsStructure(slot))
            RecordFlip(entity, type, enabled);
        else
            Flip(entity, ref slot, type, enabled);
        return true;
    }

    ref byte AsReported(Entity entity, int type, ref byte stored) =>
        ref overlay.ReportedOf(entity.Index, type) is var kept and >= 0
            ? ref stage.Payload(type).RowRef(kept)
            : ref stored;

    void RecordFlip(Entity entity, int type, bool enabled)
    {
        Record(enabled ? CommandKind.Enable : CommandKind.Disable, entity, type);
        RefreshIndexes(entity, type);
    }

    void Flip(Entity entity, ref EntitySlot slot, int type, bool enabled)
    {
        var state = Kept(type, !enabled, enabled, Tracking);
        var change = ChangeOf(in state);
        ref var value = ref ApplyValue(entity, ref slot, ref state, ref Unsafe.NullRef<byte>());
        Report(change, entity, type, default, Departed(change, type, ref value), -1, -1, ref value);
        RefreshIndexes(entity, type);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ref T Read<T>(Entity entity)
        where T : struct
    {
        ref var slot = ref allocator.Current(entity);
        if (!Unsafe.IsNullRef(ref slot) && !slot.Pending && slot.Archetype is { } archetype)
        {
            var at = archetype.Map.IndexOf(ComponentType<T>.Index);
            if (at >= 0 && archetype.Map.SlotAt(at) is { Column: >= 0 } typeSlot)
                return ref typeSlot.Enable < 0 || archetype.IsEnabled(typeSlot.Enable, slot.Row)
                    ? ref archetype.Values<T>(typeSlot.Column)[slot.Row]
                    : ref Unsafe.NullRef<T>();
        }
        ref var found = ref FindSlow<T>(entity, registry.IndexOf<T>(), out var location);
        return ref location.Disabled ? ref Unsafe.NullRef<T>() : ref found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T Locate<T>(Entity entity, int type, out ValueLocation location)
        where T : struct
    {
        ref var value = ref LocateStored<T>(entity, type, out location);
        return ref location.Disabled ? ref Unsafe.NullRef<T>() : ref value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T LocateStored<T>(Entity entity, int type, out ValueLocation location)
        where T : struct
    {
        ref var slot = ref allocator.Current(entity);
        if (!Unsafe.IsNullRef(ref slot) && !slot.Pending && slot.Archetype is { } archetype)
        {
            var at = archetype.Map.IndexOf(type);
            if (at >= 0 && archetype.Map.SlotAt(at) is { Column: >= 0 } typeSlot)
            {
                location = new ValueLocation
                {
                    Kind = LocationKind.Column,
                    Archetype = archetype,
                    Row = slot.Row,
                    Tracked = typeSlot.Tracked,
                    Disabled =
                        typeSlot.Enable >= 0 && !archetype.IsEnabled(typeSlot.Enable, slot.Row),
                };
                return ref archetype.Values<T>(typeSlot.Column)[slot.Row];
            }
        }
        return ref FindSlow<T>(entity, type, out location);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal ref T FindSlow<T>(Entity entity, int type, out ValueLocation location)
        where T : struct
    {
        location = default;
        ref var slot = ref allocator.Current(entity);
        if (Unsafe.IsNullRef(ref slot))
            return ref Unsafe.NullRef<T>();
        if (!Recorded(slot, entity, type, out var presence, out var inStorage, out var payload))
            return ref Probe<T>(entity, in slot, type, null, ref location);
        if (presence == Presence.Absent)
            return ref Unsafe.NullRef<T>();
        var enabled = presence == Presence.Enabled;
        if (inStorage)
            return ref Probe<T>(entity, in slot, type, enabled, ref location);
        location.Disabled = !enabled;
        if (payload < 0)
        {
            location.Kind = LocationKind.Tag;
            return ref TagValue<T>.Value;
        }
        location.Kind = LocationKind.Overlay;
        return ref stage.Payloads<T>(type)[payload];
    }

    // Storage only, the overlay already consulted: a recorded flip arrives as overlaidEnabled.
    ref T Probe<T>(
        Entity entity,
        scoped in EntitySlot slot,
        int type,
        bool? overlaidEnabled,
        scoped ref ValueLocation location
    )
        where T : struct
    {
        switch (layout.Class[type])
        {
            case StorageClass.Column:
            {
                if (slot.Archetype is not { } archetype)
                    return ref Unsafe.NullRef<T>();
                var at = archetype.IndexOf(type);
                if (at < 0)
                    return ref Unsafe.NullRef<T>();
                ref readonly var typeSlot = ref archetype.SlotAt(at);
                location.Kind = LocationKind.Column;
                location.Archetype = archetype;
                location.Row = slot.Row;
                location.Tracked = typeSlot.Tracked;
                location.FlipRecorded = overlaidEnabled is not null;
                location.Disabled = overlaidEnabled is { } columnEnabled
                    ? !columnEnabled
                    : typeSlot.Enable >= 0 && !archetype.IsEnabled(typeSlot.Enable, slot.Row);
                return ref archetype.Values<T>(typeSlot.Column)[slot.Row];
            }
            case StorageClass.SignatureTag:
            {
                if (
                    slot.Archetype is not { } archetype
                    || archetype.IndexOf(type) is not (var at and >= 0)
                )
                    return ref Unsafe.NullRef<T>();
                ref readonly var tagSlot = ref archetype.SlotAt(at);
                location.Kind = LocationKind.Tag;
                location.Archetype = archetype;
                location.Row = slot.Row;
                location.Tracked = tagSlot.Tracked;
                location.FlipRecorded = overlaidEnabled is not null;
                location.Disabled = overlaidEnabled is { } tagEnabled
                    ? !tagEnabled
                    : tagSlot.Enable >= 0 && !archetype.IsEnabled(tagSlot.Enable, slot.Row);
                return ref TagValue<T>.Value;
            }
            case StorageClass.Sparse:
            {
                if (
                    sparse[layout.SparseSlot[type]] is not { } storage
                    || storage.SlotOf(entity.Index) is not (var at and >= 0)
                )
                    return ref Unsafe.NullRef<T>();
                location.Kind = LocationKind.Sparse;
                location.Sparse = storage;
                location.Row = at;
                location.Tracked = storage.Stamped ? 0 : -1;
                return ref Unsafe.As<SparseStorage<T>>(storage).Values[at];
            }
            case StorageClass.SparseTag:
                if (sparseTags[layout.SparseTagSlot[type]]?.Contains(entity.Index) != true)
                    return ref Unsafe.NullRef<T>();
                location.Kind = LocationKind.Tag;
                return ref TagValue<T>.Value;
        }
        return ref Unsafe.NullRef<T>();
    }

    internal ulong StampOf<T>(Entity entity, bool added)
        where T : struct
    {
        var type = registry.IndexOf<T>();
        Debug.Assert(registry[type].IsTracked);
        ref var slot = ref allocator.Current(entity);
        if (Unsafe.IsNullRef(ref slot) || PresenceOf(slot, entity, type) != Presence.Enabled)
            return 0;
        ValueLocation location = default;
        Probe<T>(entity, in slot, type, null, ref location);
        return location.Kind switch
        {
            LocationKind.Column
            or LocationKind.Tag when location.Archetype is not null && location.Tracked >= 0 =>
                added
                    ? location.Archetype.AddedAt(location.Tracked, location.Row)
                    : location.Archetype.ChangedAt(location.Tracked, location.Row),
            LocationKind.Sparse when location.Sparse is { } storage && location.Tracked >= 0 =>
                added ? storage.Added[location.Row] : storage.Changed[location.Row],
            _ => 0,
        };
    }

    void CheckRequires(Entity entity, ComponentDescriptor descriptor)
    {
        foreach (var required in descriptor.Requires)
        {
            if (!IsStored(entity, required))
                throw new InvalidOperationException(
                    MissingRequirement(descriptor, required, entity)
                );
        }
    }

    string MissingRequirement(ComponentDescriptor descriptor, int required, Entity entity) =>
        $"{descriptor.Name} requires {registry[required].Name}, which {entity} lacks.";

    SparseStorage StoredSparse(int type) => sparse[layout.SparseSlot[type]] ?? ThrowNoSparse(type);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    SparseStorage ThrowNoSparse(int type) =>
        throw new InvalidOperationException(
            $"{registry[type].Name} has no sparse storage, yet an entity stores it."
        );

    internal unsafe SparseStorage SparseFor(int type)
    {
        ref var storage = ref sparse[layout.SparseSlot[type]];
        if (storage is not null)
            return storage;
        storage = registry[type].Ops.CreateSparse(type);
        if (!registry[type].IsStamped)
            storage.DropStamps();
        if (layout.PropagatesToAncestors[type] || layout.PropagatesToSources[type])
            storage.propagator = this;
        return storage;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void ThrowMissing<T>(Entity entity)
    {
        if (!allocator.IsCurrent(entity))
            ThrowNotAlive(entity);
        throw new InvalidOperationException($"{entity} has no {typeof(T).Name}.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ThrowNotReplaceable<T>(Entity entity, bool disabled) =>
        throw new InvalidOperationException(
            disabled
                ? $"{entity}'s {typeof(T).Name} is disabled, so it reads as absent and cannot be replaced; Set writes and enables it."
                : $"{entity} has no {typeof(T).Name} to replace; Replace never adds a component, so add it with Set."
        );

    internal string NoneToEnable(int type, Entity entity) =>
        $"{entity} has no {registry[type].Name} to enable; add it with Set or Add, which also enable a disabled one.";
}

internal static class ZeroBytes
{
    public static byte Value;
}
