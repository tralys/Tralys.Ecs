using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tralys.Ecs;

public sealed partial class World
{
    /// <summary>Restores a captured subset as new entities: allocated in the image's order, so the same image on two equal worlds gives the
    /// same handles. References inside the subset are remapped and external ones resolved through <see cref="RestoreOptions.Resolver"/>;
    /// a row whose key names an unresolved entity is dropped. The restore is logged and observed like creation, with the options' reason,
    /// and each entity then logs <see cref="LogKind.Restored"/>, which lifecycle observers also see; indexes are updated, and attachments get
    /// <see cref="IWorldAttachment.OnWorldRestored"/>. An index conflict the restore causes is reported in
    /// <see cref="RestoreResult.Conflict"/> rather than thrown, so the caller keeps the mapping; the earlier holder keeps the key. An index key
    /// that throws leaves its entity out of that index and is reported in <see cref="RestoreResult.KeyFailures"/>.</summary>
    /// <exception cref="ArgumentException">The image comes from a world with another registry.</exception>
    /// <exception cref="InvalidOperationException">Under <see cref="UnresolvedPolicy.Fail"/>, an external reference did not resolve, or a
    /// restored singleton is already held; the world is left unchanged, as it is when the rebaser throws.</exception>
    /// <exception cref="TargetPolicyException">A restored <see cref="TargetPolicy.Throw"/> edge would leave a live source pointing at a dying
    /// target, such as an external one pending destroy or a restored one under a dying external parent; the world is left
    /// unchanged.</exception>
    /// <exception cref="AggregateException">More than one attachment's hook threw.</exception>
    [Effect(
        Effects.Structural
            | Effects.MovesEntities
            | Effects.Mutates
            | Effects.Settled
            | Effects.OwnerThread
            | Effects.MovesRowBlocks
    )]
    [Writes]
    public RestoreResult Restore(
        CaptureImage image,
        in RestoreOptions options = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        ArgumentNullException.ThrowIfNull(image);
        if (image.Registry != registry)
            throw new ArgumentException(
                "The image was captured from a world with another registry.",
                nameof(image)
            );
        CheckSettled(nameof(Restore));
        var restorer = new Restorer(this, image, options);
        IndexConflictException? conflict;
        List<Exception> keyFailures = [];
        BeginIndexBatch();
        try
        {
            restorer.Run();
        }
        finally
        {
            conflict = EndIndexBatch(keyFailures);
        }
        VerifyInvariants();
        RunAttachmentHooks(
            cleared: false,
            new RestoreInfo(RestoreKind.Subset, restorer.Reason, restorer.Created)
        );
        return new RestoreResult(
            image,
            restorer.Created,
            restorer.Unresolved,
            [.. restorer.Deferred],
            conflict,
            KeyFailuresOf(keyFailures)
        );
    }
}

internal sealed class Restorer
{
    readonly World world;
    readonly CaptureImage image;
    readonly RestoreOptions options;
    readonly Registry registry;
    readonly Entity[] resolved;
    readonly Array[][] pageColumns;
    readonly Array[] sparseValues;
    readonly Array[] payloads;
    readonly Array[] rowValues;
    public readonly Entity[] Created;
    public readonly LifecycleReason Reason;
    public readonly List<DeferredRef> Deferred = [];
    public int Unresolved;
    readonly Queue<ulong> buffers = new();

    // Everything that can throw runs here, before the world changes.
    public Restorer(World world, CaptureImage image, in RestoreOptions options)
    {
        this.world = world;
        this.image = image;
        this.options = options;
        registry = world.registry;
        Reason = options.Reason == default ? LifecycleReason.Restored : options.Reason;
        Created = new Entity[image.Sources.Length];
        resolved = new Entity[image.Externals.Length];
        for (var i = 0; i < resolved.Length; i++)
        {
            if (
                options.Resolver is { } resolver
                && resolver.TryResolve(image.Externals[i], out var entity)
                && world.Exists(entity)
            )
                resolved[i] = entity;
            else if (options.Unresolved == UnresolvedPolicy.Fail)
                throw new InvalidOperationException(
                    $"External reference {image.Externals[i].Value} did not resolve; nothing was restored."
                );
        }
        CheckSingletons();
        CheckTargets();
        pageColumns = new Array[image.Pages.Length][];
        for (var p = 0; p < pageColumns.Length; p++)
        {
            var page = image.Pages[p];
            pageColumns[p] = new Array[page.Columns.Length];
            for (var c = 0; c < page.Columns.Length; c++)
                pageColumns[p][c] = Rebased(
                    page.ColumnTypes[c],
                    page.Columns[c],
                    page.Locals.Length
                );
        }
        sparseValues = [.. image.Sparse.Select(r => Rebased(r.Type, r.Values, r.Locals.Length))];
        payloads = [.. image.Relations.Select(r => Rebased(r.Type, r.Payloads, r.Sources.Length))];
        rowValues = [.. image.Rows.Select(r => Rebased(r.Type, r.Values, r.Owners.Length))];
    }

    Array Rebased(int type, Array values, int count)
    {
        var plan = CapturePlan.For(registry[type]);
        if (options.Rebaser is not { } rebaser || plan.Rebases.Length == 0)
            return values;
        var size = registry[type].Column.Size;
        var copy = (Array)values.Clone();
        for (var i = 0; i < count; i++)
        {
            ref var value = ref RowBytes.At(copy, i, size);
            foreach (var field in plan.Rebases)
                rebaser.Rebase(
                    field,
                    MemoryMarshal.CreateSpan(ref Unsafe.Add(ref value, field.Offset), field.Size)
                );
        }
        return copy;
    }

    void CheckSingletons()
    {
        foreach (var page in image.Pages)
        {
            foreach (var type in page.Types)
                CheckSingleton(type);
        }
        foreach (var record in image.Sparse)
            CheckSingleton(record.Type);
        foreach (var record in image.Tags)
            CheckSingleton(record.Type);
    }

    bool Lost(Entity encoded) =>
        !encoded.IsDefault
        && !ImageRef.TryLocal(encoded, out _)
        && resolved[ImageRef.ExternalIndex(encoded)].IsDefault;

    void CheckTargets()
    {
        var parents = new Entity[Created.Length];
        foreach (var link in image.Parents)
            parents[link.Child] = link.Parent;
        var dying = new sbyte[Created.Length];
        var path = new List<int>();
        foreach (var record in image.Relations)
        {
            if (registry.Layout.Edges[record.Type].Policy != TargetPolicy.Throw)
                continue;
            for (var k = 0; k < record.Sources.Length; k++)
            {
                var target = record.Targets[k];
                if (target.IsDefault || Lost(target))
                    continue;
                var local = ImageRef.TryLocal(target, out var at);
                var resolvedTarget = local
                    ? image.Sources[at]
                    : resolved[ImageRef.ExternalIndex(target)];
                if (
                    world.Unrelatable(
                        record.Type,
                        image.Sources[record.Sources[k]],
                        !Dying(record.Sources[k]),
                        resolvedTarget,
                        local ? !Dying(at) : world.IsLive(resolvedTarget)
                    ) is
                    { } error
                )
                    throw error;
            }
        }

        bool Dying(int local)
        {
            path.Clear();
            bool doomed;
            for (var at = local; ; )
            {
                if (dying[at] != 0)
                {
                    doomed = dying[at] > 0;
                    break;
                }
                dying[at] = -1;
                path.Add(at);
                var parent = parents[at];
                if (parent.IsDefault || Lost(parent))
                {
                    doomed = false;
                    break;
                }
                if (!ImageRef.TryLocal(parent, out at))
                {
                    doomed = !world.IsLive(resolved[ImageRef.ExternalIndex(parent)]);
                    break;
                }
            }
            foreach (var visited in path)
                dying[visited] = (sbyte)(doomed ? 1 : -1);
            return doomed;
        }
    }

    void CheckSingleton(int type)
    {
        var slot = world.layout.SingletonSlot[type];
        if (slot >= 0 && !world.SingletonRival(default, slot).IsDefault)
            throw new InvalidOperationException(
                $"{registry[type].Name} is a singleton this world already holds; nothing was restored."
            );
    }

    public void Run()
    {
        AllocateBuffers();
        for (var local = 0; local < Created.Length; local++)
            Created[local] = world.allocator.Allocate(LifecycleState.Alive);
        for (var p = 0; p < image.Pages.Length; p++)
            RestorePage(image.Pages[p], pageColumns[p]);
        for (var i = 0; i < image.Sparse.Length; i++)
            RestoreSparse(image.Sparse[i], sparseValues[i]);
        foreach (var record in image.Tags)
            RestoreTags(record);
        foreach (var link in image.Parents)
        {
            var child = Created[link.Child];
            var parent = Decode(link.Parent, child, -1, -1, -1);
            if (!parent.IsDefault)
                world.Reparent(child, parent, -1, Reason);
        }
        if (world.partitionsUsed)
        {
            foreach (var entity in Created)
            {
                if (world.hierarchy.ParentOf(entity).IsDefault)
                    world.RefreshPartitions(entity, Reason);
            }
        }
        for (var i = 0; i < image.Relations.Length; i++)
            RestoreRelations(image.Relations[i], payloads[i]);
        for (var i = 0; i < image.Rows.Length; i++)
            RestoreRows(image.Rows[i], rowValues[i]);
        foreach (var entity in Created)
        {
            world.RefreshAllIndexes(entity);
            world.EmitLifecycle(entity, LogKind.Restored, Reason);
        }
    }

    void RestorePage(CapturePage page, Array[] columns)
    {
        // Every row lands attached; once parent links are back, the partition pass detaches each as a detach would.
        var target = world.ArchetypeFor(world.root.Signature.WithAll(page.Types, false));
        world.partitionsUsed |= page.Detached;
        for (var r = 0; r < page.Locals.Length; r++)
        {
            var entity = Created[page.Locals[r]];
            ref var slot = ref world.allocator.Slots[entity.Index];
            world.Place(entity, ref slot, target);
            world.changes.Append(LogKind.Created, entity, -1, Reason);
            slot.DetachedSelf = page.Detached && page.DetachedSelf[r];
            var row = slot.Row;
            for (var c = 0; c < page.ColumnTypes.Length; c++)
            {
                var column = target.ColumnSlot(page.ColumnTypes[c]);
                var ops = target.ColumnOps[column];
                if (ops.Managed)
                    ops.CopyManaged(columns[c], r, target.Columns[column], row);
                else
                    RowBytes.Copy(columns[c], r, target.Columns[column], row, ops.Size);
                Patch(page.ColumnTypes[c], ref target.RowRef(column, row), entity, -1);
            }
            for (var e = 0; e < page.EnableTypes.Length; e++)
                target.SetEnabled(
                    target.EnableSlot(page.EnableTypes[e]),
                    row,
                    page.Enabled[(r * page.EnableTypes.Length) + e]
                );
            world.Spawned(entity, target, row, page.Types, Reason);
        }
    }

    void RestoreSparse(SparseRecord record, Array values)
    {
        var ops = registry[record.Type].Column;
        var scratch = ops.Create(1);
        for (var k = 0; k < record.Locals.Length; k++)
        {
            var entity = Created[record.Locals[k]];
            ref var value = ref Staged(ops, values, k, scratch);
            Patch(record.Type, ref value, entity, -1);
            world.AddStored(
                entity,
                ref world.allocator.Slots[entity.Index],
                record.Type,
                ref value,
                Reason
            );
        }
    }

    void RestoreTags(TagRecord record)
    {
        foreach (var local in record.Locals)
        {
            var entity = Created[local];
            world.AddStored(
                entity,
                ref world.allocator.Slots[entity.Index],
                record.Type,
                ref Unsafe.NullRef<byte>(),
                Reason
            );
        }
    }

    void RestoreRelations(RelationRecord record, Array values)
    {
        var store = world.RelationsOf(record.Type);
        var ops = registry[record.Type].Column;
        var payload = ops.Create(1);
        var edge = 0;
        for (var k = 0; k < record.Sources.Length; k++)
        {
            edge = k > 0 && record.Sources[k] == record.Sources[k - 1] ? edge + 1 : 0;
            var source = Created[record.Sources[k]];
            var target = Decode(record.Targets[k], source, record.Type, edge, -1);
            if (target.IsDefault)
                continue;
            ref var value = ref Staged(ops, values, k, payload);
            Patch(record.Type, ref value, source, edge);
            world.CheckRelatable(record.Type, source, target);
            store.Apply(Links(record, k, source, target), ref value, Reason);
        }
    }

    // The image holds an edge between two of its entities from both ends when the relation is symmetric, each in its own source's order.
    EdgeSteps Links(RelationRecord record, int edge, Entity source, Entity target)
    {
        var rules = world.layout.Edges[record.Type];
        if (!rules.Symmetric || rules.Exclusive || !ImageRef.TryLocal(record.Targets[edge], out _))
            return rules.Normalize(EdgeWrite.Relate, source, target, default);
        var link = new EdgeSteps();
        link.Add(EdgeStepKind.Link, source, target);
        return link;
    }

    void RestoreRows(RowRecord record, Array values)
    {
        var store = world.RowsOf(record.Type);
        var ops = registry[record.Type].Column;
        var row = ops.Create(1);
        var position = 0;
        for (var k = 0; k < record.Owners.Length; k++)
        {
            position = k > 0 && record.Owners[k] == record.Owners[k - 1] ? position + 1 : 0;
            var owner = Created[record.Owners[k]];
            ref var value = ref Staged(ops, values, k, row);
            if (Patch(record.Type, ref value, owner, position))
                store.ApplyUpsert(owner, ref value, Reason);
        }
    }

    // In the order the values are patched in, so nothing past this point allocates.
    void AllocateBuffers()
    {
        for (var p = 0; p < image.Pages.Length; p++)
        {
            var page = image.Pages[p];
            for (var r = 0; r < page.Locals.Length; r++)
            {
                for (var c = 0; c < page.ColumnTypes.Length; c++)
                    Allocate(page.ColumnTypes[c], pageColumns[p][c], r);
            }
        }
        for (var i = 0; i < image.Sparse.Length; i++)
        {
            for (var k = 0; k < image.Sparse[i].Locals.Length; k++)
                Allocate(image.Sparse[i].Type, sparseValues[i], k);
        }
        for (var i = 0; i < image.Relations.Length; i++)
        {
            var record = image.Relations[i];
            var ends =
                world.layout.Edges[record.Type].Symmetric && world.layout.OwnsBuffers[record.Type]
                    ? new Dictionary<(int Source, int Target), ulong[]>()
                    : null;
            for (var k = 0; k < record.Sources.Length; k++)
            {
                if (record.Targets[k].IsDefault || Lost(record.Targets[k]))
                    continue;
                if (ends is null || !ImageRef.TryLocal(record.Targets[k], out var target))
                {
                    Allocate(record.Type, payloads[i], k);
                    continue;
                }
                ends.TryGetValue((target, record.Sources[k]), out var other);
                ends[(record.Sources[k], target)] = Allocate(record.Type, payloads[i], k, other);
            }
        }
        for (var i = 0; i < image.Rows.Length; i++)
        {
            var record = image.Rows[i];
            for (var k = 0; k < record.Owners.Length; k++)
            {
                if (Keyed(record.Type, rowValues[i], k))
                    Allocate(record.Type, rowValues[i], k);
            }
        }
    }

    bool Keyed(int type, Array values, int row)
    {
        var plan = CapturePlan.For(registry[type]);
        ref var value = ref RowBytes.At(values, row, registry[type].Column.Size);
        foreach (var offset in plan.KeyRefs)
        {
            if (Lost(ImageRef.At(ref value, offset)))
                return false;
        }
        return true;
    }

    // Both ends of a symmetric edge hold one buffer, so the second takes the handles the first allocated.
    ulong[] Allocate(int type, Array values, int row, ulong[]? shared = null)
    {
        var descriptor = registry[type];
        var plan = CapturePlan.For(descriptor);
        if (plan.Buffers.Length == 0)
            return [];
        var handles = new ulong[plan.Buffers.Length];
        ref var value = ref RowBytes.At(values, row, descriptor.Column.Size);
        for (var i = 0; i < plan.Buffers.Length; i++)
        {
            var buffer = ImageRef.BufferAt(ref value, plan.Buffers[i]);
            if (buffer < 0)
                continue;
            handles[i] = shared?[i] ?? 0;
            if (handles[i] == 0)
                descriptor
                    .BufferOps[plan.BufferOps[i]]
                    .Allocate(
                        world,
                        image.Buffers[buffer],
                        ref Unsafe.As<ulong, byte>(ref handles[i])
                    );
            buffers.Enqueue(handles[i]);
        }
        return handles;
    }

    static ref byte Staged(ColumnOps ops, Array from, int index, Array into)
    {
        if (ops.Managed)
            ops.CopyManaged(from, index, into, 0);
        else
            RowBytes.Copy(from, index, into, 0, ops.Size);
        return ref RowBytes.At(into, 0, ops.Size);
    }

    // Runs on the world's copy; the image must keep its encoded form.
    bool Patch(int type, ref byte value, Entity owner, int row)
    {
        var descriptor = registry[type];
        var plan = CapturePlan.For(descriptor);
        if (plan.PassesThrough)
            return true;
        var keyed = true;
        foreach (var offset in plan.KeyRefs)
        {
            ref var key = ref ImageRef.At(ref value, offset);
            var encoded = key;
            key = Decode(encoded, owner, type, row, offset);
            keyed &= !key.IsDefault || encoded.IsDefault;
        }
        // A row its key cannot place is not restored, so its other references are neither resolved nor deferred.
        if (!keyed)
            return false;
        for (var i = 0; i < plan.Refs.Length; i++)
        {
            var offset = plan.Refs[i];
            if (Array.IndexOf(plan.KeyRefs, offset) >= 0)
                continue;
            ImageRef.Rewrite(
                ref value,
                offset,
                plan.RefHasValues[i],
                Decode(ImageRef.At(ref value, offset), owner, type, row, offset)
            );
        }
        for (var i = 0; i < plan.Buffers.Length; i++)
        {
            var offset = plan.Buffers[i];
            var buffer = ImageRef.BufferAt(ref value, offset);
            if (buffer < 0)
            {
                ImageRef.ClearBuffer(ref value, offset);
                continue;
            }
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref value, offset), buffers.Dequeue());
            if (!plan.EntityBuffers[i])
                continue;
            var held = BufferHandle<Entity>.HeldBy(world, ref Unsafe.Add(ref value, offset));
            var encoded = ImageRef.Entities(image.Buffers[buffer]);
            for (var e = 0; e < held.Length; e++)
                held[e] = Decode(encoded[e], owner, type, row, offset, e);
        }
        return true;
    }

    Entity Decode(Entity encoded, Entity owner, int type, int row, int offset, int element = -1)
    {
        if (encoded.IsDefault)
            return default;
        if (ImageRef.TryLocal(encoded, out var local))
            return Created[local];
        var index = ImageRef.ExternalIndex(encoded);
        if (!resolved[index].IsDefault)
            return resolved[index];
        Unresolved++;
        if (options.Unresolved == UnresolvedPolicy.Defer)
            Deferred.Add(
                new DeferredRef(owner, type, row, offset, element, image.Externals[index])
            );
        return default;
    }
}
