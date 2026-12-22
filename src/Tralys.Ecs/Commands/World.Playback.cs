using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Tralys.Ecs;

/// <summary>What one playback did; read the last one from <see cref="WorldIntrospection.LastPlayback"/>.</summary>
public readonly record struct PlaybackStats(
    int Applied,
    int Folded,
    int StaleSkipped,
    int ObserverRounds,
    int Finalized
);

/// <summary>Thrown at the end of a playback that dropped buffered commands which failed validation, such as an addition that broke a
/// requirement or singleton claim; the rest of the playback completed. <see cref="Rejections"/> names each one.</summary>
public sealed class CommandRejectedException : InvalidOperationException
{
    internal CommandRejectedException(IReadOnlyList<string> rejections)
        : base(
            "Playback dropped buffered commands that failed validation:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, rejections)
        ) => Rejections = rejections;

    /// <summary>One message per dropped command, naming the command and why it failed.</summary>
    public IReadOnlyList<string> Rejections { get; }
}

public sealed partial class World
{
    internal const int MaxPlaybackRounds = 64;

    readonly List<CommandBuffer> buffersById = [];
    readonly List<CommandBuffer> submitted = [];
    readonly Stack<CommandBuffer> bufferPool = new();
    CommandRecord[] merged = new CommandRecord[64];
    CommandRecord[] batchRecords = new CommandRecord[16];
    RecordBlock[] blocks = new RecordBlock[16];
    readonly Dictionary<long, Entity> placeholders = [];
    uint rentals;
    int[] foldOf = [];
    EntityFold[] folds = new EntityFold[32];
    int foldCount;
    TypeState[] states = new TypeState[64];
    int stateCount;

    // Per index slot of a folded state, the last record whose value moved that slot's key.
    int[] claimedBy = new int[16];
    int claimCount;
    Emission[] emissions = new Emission[64];
    int emissionCount;
    ulong[]? targetWords;
    int[] applyOrder = new int[32];
    long[] applyKeys = new long[32];
    readonly List<int> sideRecords = [];

    // Moves and edges apply after the components, yet one recorded before a write decides which ancestors and sources the write raises.
    readonly HashSet<(Entity Entity, int Type)> heldRaises = [];
    bool holdsRaises;
    const int AncestorsOnly = -1;
    int[] emissionRecords = [];
    int[] destroyRecords = [];
    int[] firstClaims = [];
    bool[] fallible = [];
    Claim[] claims = new Claim[4];
    readonly List<string> rejections = [];
    readonly List<Exception> commandFailures = [];
    readonly List<Exception> observerFailures = [];
    int keyFailuresReported;
    internal PlaybackStats lastPlayback;

    // A destroy recorded in the round being applied is judged once the round has landed, and may yet be spared.
    readonly List<Entity> destroyedRoots = [];
    readonly HashSet<Entity> provisional = [];

    struct Superseded
    {
        public int Fold;
        public int Type;
        public int Buffer;
        public int Payload;
    }

    Superseded[] superseded = new Superseded[16];
    int supersededCount;

    struct RecordBlock
    {
        public CommandRecord[] Records;
        public int Start;
        public int Count;
    }

    struct EntityFold
    {
        public Entity Entity;
        public bool Created;
        public bool CreateCancelled;
        public LifecycleReason DestroyReason;
        public sbyte Partition;
        public bool PartitionTracked;
        public int PartitionEmission;

        public int FirstState;
        public int Source;
        public int Target;
    }

    internal struct TypeState
    {
        public int Type;
        public bool Before;
        public bool Present;
        public bool HasValue;
        public int Buffer;
        public int Payload;
        public bool EnableBefore;
        public bool Enable;
        public bool Tracked;

        // A tracked record flipped the enable bit; Tracked is a tracked value write, so each stamps only its own change.
        public bool FlipTracked;

        // A tracked record brought it into presence, so its stamp counts as an add; a later tracked write alone stamps a change.
        public bool AddTracked;
        public bool RemoveTracked;
        public bool Vacates;
        public bool Unchecked;

        // Present through a Set after being absent at some point in the round; with Before, the component was re-added.
        public bool Added;
        public int AddedBy;
        public int Emission;
        public int Reported;
        public int Old;
        public bool Replaced;
        public int ReplacedOld;
        public int ReplacedNew;

        // The records the log credits: the one that ended the presence the round started with, and the last that changed anything.
        public int RemovedBy;
        public int ChangedBy;
        public int Sequence;
        public int Next;
        public int Claims;
    }

    enum EmissionKind : byte
    {
        Created,
        Component,
        Detached,
        Reattached,
    }

    struct Emission
    {
        public EmissionKind Kind;
        public int Fold;
        public int Type;
        public int State;
        public LifecycleReason Reason;
        public bool Dead;
    }

    internal CommandBuffer RentBuffer(long schedulePosition, int chunkIndex)
    {
        var buffer =
            bufferPool.Count > 0 ? bufferPool.Pop() : new CommandBuffer(this, parallel: true);
        if (buffer.id == 0)
        {
            buffer.id = buffersById.Count;
            buffersById.Add(buffer);
        }
        buffer.schedulePosition = schedulePosition;
        buffer.chunkIndex = chunkIndex;
        buffer.rental = ++rentals == 0 ? ++rentals : rentals;
        return buffer;
    }

    internal void Submit(CommandBuffer buffer)
    {
        if (buffer.IsEmpty)
            ReturnBuffer(buffer);
        else
            submitted.Add(buffer);
    }

    /// <summary>Whether a non-finalising <see cref="Playback"/> has work: recorded commands to apply or observer events to deliver.</summary>
    public bool PlaybackOwed => !stage.IsEmpty || submitted.Count > 0 || observers.HasPending;

    void DiscardCommands()
    {
        context.AbandonBatches();
        ForgetStage();
        ReturnSubmitted();
    }

    void ForgetStage()
    {
        stage.Clear();
        overlay.Clear();
    }

    void ReturnSubmitted()
    {
        foreach (var buffer in submitted)
            ReturnBuffer(buffer);
        submitted.Clear();
    }

    internal void ReturnBuffer(CommandBuffer buffer)
    {
        buffer.Clear();
        bufferPool.Push(buffer);
    }

    /// <summary>Applies every deferred command and delivers queued observer events, then, unless <paramref name="finalizeDestroys"/> is
    /// false, finalises pending destroys; observer work feeds back into the same playback until quiet. An observer or an index key that
    /// throws stops nothing: the playback finishes, then throws, and an entity whose key threw is left out of that index.</summary>
    /// <exception cref="IndexConflictException">A unique index declared with <see cref="ConflictPolicy.Throw"/> saw a conflict; thrown
    /// once the playback has finished, so the world is consistent.</exception>
    /// <exception cref="CommandRejectedException">Buffered commands failed validation; they were dropped and the rest of the playback
    /// completed.</exception>
    /// <exception cref="TargetPolicyException">A recorded destroy, or a pending one being finalised, would release the target of a
    /// <see cref="TargetPolicy.Throw"/> relation whose source outlives it, or a recorded write would leave such a source pointing at a dying
    /// target; that destroy was spared, or that write dropped, and the rest of the playback completed.</exception>
    /// <exception cref="InvalidOperationException">A buffered command failed when applied, such as a parenting that would make a cycle; or
    /// a query is iterating, an observer called <see cref="Playback"/>, or an <see cref="EntityBatch"/> is open. Nothing was played back in
    /// the last three cases.</exception>
    /// <exception cref="AggregateException">More than one of the failures above, or of the observers' exceptions.</exception>
    [Effect(
        Effects.Structural
            | Effects.MovesEntities
            | Effects.Mutates
            | Effects.Settled
            | Effects.OwnerThread
            | Effects.MovesRowBlocks
    )]
    public void Playback(bool finalizeDestroys = true)
    {
        CheckWritable();
        CheckSettled(nameof(Playback), Settle.Iteration | Settle.Playback | Settle.Batch);
        PlaybackStats stats = default;
        Exception? failure = null;
        IndexConflictException? conflict;
        context.EnterPlayback();
        BeginIndexBatch();
        keyFailuresReported++;
        try
        {
            stats = Play(finalizeDestroys);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            keyFailuresReported--;
            context.ExitPlayback();
            attributed?.EndReplay();
            conflict = EndIndexBatch(commandFailures);
        }
        lastPlayback = stats;
        Close(null, failure, conflict);
    }

    // Collected before the reference sink runs, since a playback it runs starts its own collection.
    void Close(string? closing, Exception? failure, IndexConflictException? conflict)
    {
        var errors = Collected(failure, conflict);
        if (failure is null && verifyReferences)
        {
            try
            {
                if (VerifyAfterPlayback() is { } dangling)
                    (errors ??= []).Add(dangling);
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
        if (failure is null && verifyInvariants && BrokenInvariant() is { } broken)
            (errors ??= []).Add(broken);
        if (errors is not null)
            Throw(closing, errors);
    }

    List<Exception>? Collected(Exception? failure, IndexConflictException? conflict)
    {
        if (
            failure is null
            && conflict is null
            && rejections.Count == 0
            && commandFailures.Count == 0
            && observerFailures.Count == 0
        )
            return null;
        var errors = new List<Exception>(4);
        if (failure is not null)
            errors.Add(failure);
        errors.AddRange(commandFailures);
        commandFailures.Clear();
        errors.AddRange(observerFailures);
        observerFailures.Clear();
        if (conflict is not null)
            errors.Add(conflict);
        if (rejections.Count > 0)
        {
            errors.Add(new CommandRejectedException([.. rejections]));
            rejections.Clear();
        }
        return errors;
    }

    static void Throw(string? closing, List<Exception> errors)
    {
        if (errors.Count > 1)
            throw new AggregateException(
                closing is null
                    ? "Playback failed in more than one way."
                    : $"Closing the {closing} failed in more than one way.",
                errors
            );
        ExceptionDispatchInfo.Throw(errors[0]);
    }

    PlaybackStats Play(bool finalize)
    {
        version++;
        rejections.Clear();
        commandFailures.Clear();
        observerFailures.Clear();
        int applied = 0,
            folded = 0,
            stale = 0,
            rounds = 0,
            fedBack = 0,
            finalized = 0;
        while (true)
        {
            if (fedBack == MaxPlaybackRounds)
                throw new InvalidOperationException(
                    $"Observers kept queueing work for {MaxPlaybackRounds} playback rounds."
                );
            var progress = ApplyCommands(ref applied, ref folded, ref stale);
            var destroys = pendingDestroys.Count;
            int delivered;
            using (BeginDelivery())
                delivered = observers.Deliver(observerFailures);
            if (delivered > 0)
            {
                rounds++;
                // Only rounds whose observers left work count, so a deep cascade releasing one wave per round is not a loop.
                if (PlaybackOwed || pendingDestroys.Count != destroys)
                    fedBack++;
            }
            var finalisedAny = false;
            if (finalize && !progress && delivered == 0 && stage.IsEmpty)
            {
                var count = FinalizeDestroys();
                finalisedAny = count > 0;
                finalized += count;
                // Not PlaybackOwed or pendingDestroys: the release's own events and cascade marks are not observer work.
                if (!stage.IsEmpty || submitted.Count > 0)
                    fedBack++;
            }
            if (
                !progress
                && delivered == 0
                && !finalisedAny
                && stage.IsEmpty
                && !observers.HasPending
            )
                break;
        }
        observers.ResetStores();
        return new PlaybackStats(applied, folded, stale, rounds, finalized);
    }

    bool ApplyCommands(ref int applied, ref int folded, ref int stale)
    {
        var total = stage.count;
        foreach (var buffer in submitted)
            total += buffer.count;
        if (total == 0)
            return false;
        var records = Ordered(total);
        try
        {
            ResolvePlaceholders(records);
            ApplyRecords(records, ref stale, ref folded);
        }
        finally
        {
            ForgetStage();
            ReturnSubmitted();
        }
        applied += total;
        return true;
    }

    void ApplyRecords(Span<CommandRecord> records, ref int stale, ref int folded)
    {
        // A serial record keeps the position of its call; a parallel command takes effect now, in playback order.
        var now = indexClock;
        indexClock += records.Length;
        for (var r = 0; r < records.Length; r++)
        {
            if (buffersById[records[r].Buffer].parallel)
                records[r].Position = now + r + 1;
        }
        try
        {
            FoldAndApply(records, ref stale, ref folded);
            ApplySide(records, ref stale);
            GuardRecordedDestroys();
        }
        catch
        {
            AbandonRound(records);
            throw;
        }
        finally
        {
            holdsRaises = false;
            heldRaises.Clear();
            sideRecords.Clear();
            destroyedRoots.Clear();
            provisional.Clear();
            attributed?.EndReplay();
        }
    }

    void FoldAndApply(Span<CommandRecord> records, ref int stale, ref int folded)
    {
        partitionCascades.Clear();
        Fold(records, ref stale, ref folded);
        foreach (var r in sideRecords)
            holdsRaises |= JudgesDestroys(records[r].Kind);
        Validate();
        Apply(records);
        FreeSuperseded();
        Emit(records);
        CascadePartitions();
    }

    readonly List<int> partitionCascades = [];

    // A moved entity's descendants follow it after the round's own entries, as a cascade's consequences.
    void CascadePartitions()
    {
        foreach (var e in partitionCascades)
        {
            ref readonly var emission = ref emissions[e];
            ref readonly var fold = ref folds[emission.Fold];
            using var scope = TrackingAs(PartitionTracked(fold.Entity));
            foreach (var child in hierarchy.ChildrenOf(fold.Entity))
                RefreshPartitions(child, emission.Reason);
        }
        partitionCascades.Clear();
    }

    /// <summary>Opens a batch of changes to <paramref name="entity"/> that land in one archetype move when it is disposed. Inside a query
    /// walk they wait until the walk closes; inside an observer, or while the entity already has changes waiting for playback, they wait
    /// for the next playback instead. Either way the batch is open until disposed, and playback and the other settled-only calls throw
    /// inside it.</summary>
    /// <exception cref="InvalidOperationException">The entity does not exist.</exception>
    [Effect(Effects.Structural | Effects.Mutates)]
    public EntityBatch Batch(Entity entity)
    {
        CheckWritable();
        Structural();
        ref var slot = ref Slot(entity);
        if (RecordsStructure(slot))
            return new EntityBatch(this, entity, context.OpenBatch(), waits: true);
        MarkPending(ref slot);
        return new EntityBatch(this, entity, context.OpenBatch(), waits: false);
    }

    internal void CloseBatch(Entity entity, long id, bool waits)
    {
        if (!context.CloseBatch(id) || waits)
            return;
        ref var slot = ref allocator.Current(entity);
        if (Unsafe.IsNullRef(ref slot) || !slot.Pending || context.Iterating || context.Playing)
            return;
        CheckWritable();
        var judgedWith = false;
        for (var i = 0; i < stage.count; i++)
            judgedWith |=
                stage.records[i].Entity != entity && JudgesDestroys(stage.records[i].Kind);
        var count = 0;
        for (var i = 0; i < stage.count; i++)
        {
            ref readonly var record = ref stage.records[i];
            if (record.Entity != entity)
                continue;
            // A walk's record waits for playback, so the batch's later records wait behind it.
            if (record.InWalk)
                return;
            // The full playback applies these in record order with every entity's reparents, edges and destroys, which a destroy is judged by.
            if (AppliesAsSide(record.Kind) && (record.Kind != CommandKind.Destroy || judgedWith))
                return;
            if (count == batchRecords.Length)
                Array.Resize(ref batchRecords, count * 2);
            batchRecords[count++] = record;
        }
        ApplyOutsidePlayback(batchRecords.AsSpan(0, count), entity, "batch");
    }

    // Applied after every fold of its round, in record order, beside the edges, reparents and destroys it is judged with.
    static bool AppliesAsSide(CommandKind kind) =>
        CommandKinds.IsSide(kind) || kind is CommandKind.Destroy or CommandKind.CancelDestroy;

    // A target policy never reads rows, so a waiting row write holds no destroy back.
    static bool JudgesDestroys(CommandKind kind) =>
        AppliesAsSide(kind) && kind is not (CommandKind.UpsertRow or CommandKind.RemoveRow);

    // What the walk recorded applies as a playback applies it; its events wait for the next playback, and nothing is finalised.
    void CloseWalk(bool applies, Exception? fault)
    {
        if (!applies || stage.IsEmpty)
        {
            if (fault is not null && TakeIndexFailures() is { } held)
                throw Faulted("The query body", fault, held);
            return;
        }
        version++;
        try
        {
            ApplyOutsidePlayback(stage.records.AsSpan(0, stage.count), default, "walk");
        }
        catch (Exception applying) when (fault is not null)
        {
            throw Faulted("The query body", fault, applying);
        }
    }

    void ApplyOutsidePlayback(Span<CommandRecord> records, Entity batch, string closing)
    {
        rejections.Clear();
        commandFailures.Clear();
        Exception? failure = null;
        IndexConflictException? conflict;
        BeginIndexBatch();
        keyFailuresReported++;
        try
        {
            int stale = 0,
                folded = 0;
            ApplyRecords(records, ref stale, ref folded);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            keyFailuresReported--;
            if (batch.IsDefault)
                ForgetStage();
            else
                ForgetBatch(batch);
            conflict = EndIndexBatch(commandFailures);
        }
        Close(closing, failure, conflict);
    }

    // A serial record counts at its call and a parallel command at playback, so the stage plays first, whatever run recorded it.
    Span<CommandRecord> Ordered(int total)
    {
        if (submitted.Count == 0)
            return stage.records.AsSpan(0, stage.count);
        var blockCount = 0;
        foreach (var buffer in submitted)
            AddBlocks(buffer, ref blockCount);
        if (stage.count == 0 && blockCount == 1)
            return blocks[0].Records.AsSpan(blocks[0].Start, blocks[0].Count);
        blocks
            .AsSpan(0, blockCount)
            .Sort(static (a, b) => PlaybackOrder(a.Records[a.Start], b.Records[b.Start]));
        if (merged.Length < total)
            merged = new CommandRecord[Math.Max(total, merged.Length * 2)];
        Array.Copy(stage.records, merged, stage.count);
        var at = stage.count;
        foreach (ref readonly var block in blocks.AsSpan(0, blockCount))
        {
            Array.Copy(block.Records, block.Start, merged, at, block.Count);
            at += block.Count;
        }
        return merged.AsSpan(0, total);
    }

    static int PlaybackOrder(in CommandRecord x, in CommandRecord y)
    {
        var c = x.SchedulePosition.CompareTo(y.SchedulePosition);
        if (c != 0)
            return c;
        c = x.ChunkIndex.CompareTo(y.ChunkIndex);
        if (c != 0)
            return c;
        c = x.Buffer.CompareTo(y.Buffer);
        return c != 0 ? c : x.Sequence.CompareTo(y.Sequence);
    }

    void AddBlocks(CommandBuffer buffer, ref int blockCount)
    {
        var records = buffer.records;
        var start = 0;
        for (var i = 1; i <= buffer.count; i++)
        {
            if (
                i < buffer.count
                && records[i].SchedulePosition == records[start].SchedulePosition
                && records[i].ChunkIndex == records[start].ChunkIndex
            )
                continue;
            if (blockCount == blocks.Length)
                Array.Resize(ref blocks, blockCount * 2);
            blocks[blockCount++] = new RecordBlock
            {
                Records = records,
                Start = start,
                Count = i - start,
            };
            start = i;
        }
    }

    void ResolvePlaceholders(Span<CommandRecord> records)
    {
        placeholders.Clear();
        foreach (ref var record in records)
        {
            if (record.Kind == CommandKind.Create && record.Entity.IsPlaceholder)
            {
                var created = allocator.Allocate(LifecycleState.Reserved);
                placeholders[Key(record.Entity)] = created;
                record.Entity = created;
            }
        }
        if (placeholders.Count == 0)
            return;
        foreach (ref var record in records)
        {
            for (var i = 0; i < record.Operands; i++)
            {
                ref var operand = ref record.Operand(i);
                if (operand.IsPlaceholder && placeholders.TryGetValue(Key(operand), out var real))
                    operand = real;
            }
            if (!CarriesValue(record.Kind) || record.Payload < 0)
                continue;
            var offsets = registry[record.Type].EntityRefOffsets;
            if (offsets.IsEmpty)
                continue;
            ref var value = ref buffersById[record.Buffer]
                .Payload(record.Type)
                .RowRef(record.Payload);
            foreach (var offset in offsets)
            {
                ref var reference = ref Unsafe.As<byte, Entity>(ref Unsafe.Add(ref value, offset));
                if (
                    reference.IsPlaceholder
                    && reference.PlaceholderRental == buffersById[record.Buffer].rental
                    && placeholders.TryGetValue(Key(reference), out var target)
                )
                    reference = target;
            }
        }

        static long Key(Entity placeholder) =>
            ((long)placeholder.PlaceholderRental << 32) | (uint)placeholder.PlaceholderLocal;
    }

    // A RemoveRow payload is only the key, so it names entities but owns no buffers.
    static bool CarriesValue(CommandKind kind) =>
        kind
            is CommandKind.Set
                or CommandKind.Relate
                or CommandKind.UpsertRow
                or CommandKind.RemoveRow;

    static bool OwnsValue(CommandKind kind) =>
        kind is CommandKind.Set or CommandKind.Relate or CommandKind.UpsertRow;

    void Fold(Span<CommandRecord> records, ref int stale, ref int folded)
    {
        for (var f = 0; f < foldCount; f++)
            foldOf[folds[f].Entity.Index] = 0;
        if (foldOf.Length < allocator.Capacity)
            Array.Resize(ref foldOf, Math.Max(allocator.Capacity, foldOf.Length * 2));
        foldCount = 0;
        stateCount = 0;
        claimCount = 0;
        emissionCount = 0;
        supersededCount = 0;
        for (var r = 0; r < records.Length; r++)
        {
            ref readonly var record = ref records[r];
            if (CommandKinds.IsSide(record.Kind))
            {
                sideRecords.Add(r);
                continue;
            }
            if (!allocator.IsCurrent(record.Entity))
            {
                stale++;
                DropRecordedValue(in record);
                continue;
            }
            if (AppliesAsSide(record.Kind))
            {
                sideRecords.Add(r);
                if (!CreatedInRound(record.Entity))
                    continue;
            }
            var f = FoldFor(record.Entity);
            ref var fold = ref folds[f];
            switch (record.Kind)
            {
                case CommandKind.Create:
                    fold.Created = true;
                    AddEmission(EmissionKind.Created, f, -1, default, r);
                    if (partitionsUsed)
                        fold.PartitionEmission = AddEmission(
                            EmissionKind.Detached,
                            f,
                            -1,
                            default,
                            r
                        );
                    break;
                case CommandKind.Destroy:
                    if (!fold.CreateCancelled)
                        fold.DestroyReason = record.Reason;
                    if (attributed is not null)
                        TrackDestroy(f, r);
                    fold.CreateCancelled = true;
                    break;
                case CommandKind.CancelDestroy:
                    fold.CreateCancelled = false;
                    fold.DestroyReason = default;
                    break;
                case CommandKind.Detach:
                case CommandKind.Reattach:
                {
                    var detach = record.Kind == CommandKind.Detach;
                    var detached =
                        fold.Partition >= 0
                            ? fold.Partition == 1
                            : allocator.Slots[record.Entity.Index].DetachedSelf;
                    fold.PartitionTracked |= detach != detached && !record.Untracked;
                    fold.Partition = (sbyte)(detach ? 1 : 0);
                    if (fold.PartitionEmission >= 0)
                        emissions[fold.PartitionEmission].Dead = true;
                    fold.PartitionEmission = AddEmission(
                        detach ? EmissionKind.Detached : EmissionKind.Reattached,
                        f,
                        -1,
                        record.Reason,
                        r
                    );
                    break;
                }
                case CommandKind.Set:
                {
                    ref var state = ref State(f, record.Type, r);
                    var changes =
                        !state.Present || !state.Enable || Differs(fold.Entity, state, record);
                    ClaimKeys(fold.Entity, state, record, r);
                    var tracked = !record.Untracked;
                    if (!state.Present)
                    {
                        state.Added = true;
                        state.AddedBy = r;
                        state.Unchecked = buffersById[record.Buffer].parallel;
                        state.AddTracked = tracked;
                    }
                    else if (!state.Enable)
                    {
                        state.AddTracked |= tracked;
                        state.FlipTracked |= tracked;
                    }
                    ComponentChange.Transition(
                        CommandKind.Set,
                        ref state.Present,
                        ref state.Enable
                    );
                    if (changes)
                        state.ChangedBy = r;
                    if (state.HasValue && layout.OwnsBuffers[record.Type])
                        Supersede(f, state);
                    state.HasValue = record.Payload >= 0;
                    state.Buffer = record.Buffer;
                    state.Payload = record.Payload;
                    state.Sequence = record.Sequence;
                    // A tracked write of the value already there stamps nothing, as the immediate one does.
                    state.Tracked |= (changes && tracked) || record.TrackedEdit;
                    break;
                }
                case CommandKind.Remove:
                {
                    ref var state = ref State(f, record.Type, r);
                    if (!state.Present)
                        break;
                    if (state.Added)
                    {
                        DropPayload(state);
                        folded++;
                    }
                    else
                    {
                        state.Vacates |= layout.OwnsBuffers[record.Type];
                        DropPayload(state);
                    }
                    if (state.Before && state.RemovedBy < 0)
                        state.RemovedBy = r;
                    state.RemoveTracked |= !record.Untracked;
                    // The removed value takes its stamp with it, so only later writes decide what a re-added one stamps.
                    state.Tracked = false;
                    state.FlipTracked = false;
                    state.ChangedBy = r;
                    ComponentChange.Transition(
                        CommandKind.Remove,
                        ref state.Present,
                        ref state.Enable
                    );
                    state.HasValue = false;
                    state.Added = false;
                    break;
                }
                case CommandKind.Enable:
                case CommandKind.Disable:
                {
                    ref var state = ref State(f, record.Type, r);
                    var enable = record.Kind == CommandKind.Enable;
                    if (!state.Present)
                    {
                        if (enable)
                            rejections.Add(NoneToEnable(record.Type, record.Entity));
                        break;
                    }
                    if (state.Enable == enable)
                        break;
                    state.FlipTracked |= !record.Untracked;
                    if (enable)
                    {
                        state.AddTracked |= !record.Untracked;
                        ClaimAllKeys(state, r);
                    }
                    ComponentChange.Transition(record.Kind, ref state.Present, ref state.Enable);
                    state.ChangedBy = r;
                    break;
                }
            }
        }
        KeepNamedCreates(records);
        for (var f = 0; f < foldCount; f++)
        {
            if (folds[f].CreateCancelled)
                folded++;
        }
    }

    bool CreatedInRound(Entity entity) =>
        foldOf[entity.Index] is var mark and > 0 && folds[mark - 1].Created;

    int FoldFor(Entity entity)
    {
        ref var mark = ref foldOf[entity.Index];
        if (mark > 0)
            return mark - 1;
        if (foldCount == folds.Length)
            Array.Resize(ref folds, foldCount * 2);
        ref var slot = ref allocator.Slots[entity.Index];
        folds[foldCount] = new EntityFold
        {
            Entity = entity,
            Partition = -1,
            PartitionEmission = -1,
            FirstState = -1,
            Source = slot.Archetype?.Id ?? -1,
            Target = -1,
        };
        mark = foldCount + 1;
        return foldCount++;
    }

    int FindState(int f, int type)
    {
        for (var s = folds[f].FirstState; s >= 0; s = states[s].Next)
        {
            if (states[s].Type == type)
                return s;
        }
        return -1;
    }

    ref TypeState State(int f, int type, int record)
    {
        if (FindState(f, type) is var found and >= 0)
            return ref states[found];
        ref var fold = ref folds[f];
        if (stateCount == states.Length)
            Array.Resize(ref states, stateCount * 2);
        ref var slot = ref allocator.Slots[fold.Entity.Index];
        bool before,
            enableBefore;
        if (slot.Archetype is not { } archetype)
            before = enableBefore = false;
        else if (layout.Class[type] is StorageClass.Column or StorageClass.SignatureTag)
        {
            var at = archetype.Map.IndexOf(type);
            before = at >= 0;
            enableBefore =
                before
                && (
                    archetype.Map.SlotAt(at).Enable is not (var enable and >= 0)
                    || archetype.IsEnabled(enable, slot.Row)
                );
        }
        else
            before = enableBefore = StoredIn(slot, fold.Entity, type);
        states[stateCount] = new TypeState
        {
            Type = type,
            Before = before,
            Present = before,
            Buffer = -1,
            Payload = -1,
            EnableBefore = enableBefore,
            Enable = enableBefore,
            Emission = AddEmission(EmissionKind.Component, f, type, default, record),
            Reported = overlay.ReportedOf(fold.Entity.Index, type),
            Old = -1,
            ReplacedOld = -1,
            ReplacedNew = -1,
            RemovedBy = -1,
            ChangedBy = -1,
            Next = fold.FirstState,
            Claims = ReserveClaims(type),
        };
        ref var created = ref states[stateCount];
        emissions[created.Emission].State = stateCount;
        if (before && enableBefore && observers.For(type) is { WantsRemove: true })
        {
            ref var stored = ref AsReported(
                fold.Entity,
                type,
                ref FoldedValue(fold.Entity, created)
            );
            created.Old = observers.CaptureDeparting(
                type,
                ref Unsafe.IsNullRef(ref stored) ? ref ZeroBytes.Value : ref stored
            );
        }
        fold.FirstState = stateCount;
        return ref states[stateCount++];
    }

    int ReserveClaims(int type)
    {
        if (layout.IndexBase[type] < 0)
            return -1;
        var slots = layout.IndexCount[type];
        if (claimCount + slots > claimedBy.Length)
            Array.Resize(ref claimedBy, Math.Max(claimCount + slots, claimedBy.Length * 2));
        claimedBy.AsSpan(claimCount, slots).Fill(-1);
        claimCount += slots;
        return claimCount - slots;
    }

    void ClaimKeys(Entity entity, in TypeState state, in CommandRecord record, int r)
    {
        if (state.Claims < 0)
            return;
        var first = layout.IndexBase[state.Type];
        ref var current = ref state.Present && state.Enable
            ? ref FoldedValue(entity, state)
            : ref Unsafe.NullRef<byte>();
        ref var incoming = ref record.Payload >= 0
            ? ref buffersById[record.Buffer].Payload(record.Type).RowRef(record.Payload)
            : ref Unsafe.NullRef<byte>();
        for (var slot = first; slot < first + layout.IndexCount[state.Type]; slot++)
        {
            if (
                Unsafe.IsNullRef(ref current)
                || Unsafe.IsNullRef(ref incoming)
                || KeyMoved(slot, ref current, ref incoming)
            )
                claimedBy[state.Claims + slot - first] = r;
        }
    }

    void ClaimAllKeys(in TypeState state, int r)
    {
        if (state.Claims < 0)
            return;
        claimedBy.AsSpan(state.Claims, layout.IndexCount[state.Type]).Fill(r);
    }

    unsafe bool Differs(Entity entity, in TypeState state, in CommandRecord record)
    {
        if (record.Payload < 0)
            return false;
        ref var current = ref FoldedValue(entity, state);
        return Unsafe.IsNullRef(ref current)
            || !registry[record.Type]
                .Ops.ValuesEqual(
                    ref current,
                    ref buffersById[record.Buffer].Payload(record.Type).RowRef(record.Payload)
                );
    }

    ref byte FoldedValue(Entity entity, in TypeState state) =>
        ref state.HasValue
            ? ref buffersById[state.Buffer].Payload(state.Type).RowRef(state.Payload)
            : ref StoredValue(entity, state.Type);

    ref byte StoredValue(Entity entity, int type)
    {
        ref var slot = ref allocator.Slots[entity.Index];
        switch (layout.Class[type])
        {
            case StorageClass.Column:
            {
                var archetype = slot.Placed;
                var column = archetype.ColumnSlot(type);
                return ref column >= 0
                    ? ref archetype.RowRef(column, slot.Row)
                    : ref Unsafe.NullRef<byte>();
            }
            case StorageClass.Sparse:
            {
                var storage = StoredSparse(type);
                return ref storage.RowRef(storage.SlotOf(entity.Index));
            }
        }
        return ref Unsafe.NullRef<byte>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int AddEmission(EmissionKind kind, int fold, int type, LifecycleReason reason, int record)
    {
        if (emissionCount == emissions.Length)
            Array.Resize(ref emissions, emissionCount * 2);
        emissions[emissionCount] = new Emission
        {
            Kind = kind,
            Fold = fold,
            Type = type,
            Reason = reason,
        };
        if (attributed is not null)
            TrackEmission(record);
        return emissionCount++;
    }

    void Validate()
    {
        var pending = false;
        for (var s = 0; s < stateCount && !pending; s++)
            pending = IsUnchecked(states[s]);
        if (!pending)
            return;
        RejectUnmetRequirements();
        if (layout.SingletonCount > 0)
            SettleClaims();
    }

    void SettleClaims()
    {
        var count = 0;
        for (var f = 0; f < foldCount; f++)
        {
            if (folds[f].CreateCancelled)
                continue;
            for (var s = folds[f].FirstState; s >= 0; s = states[s].Next)
            {
                if (layout.SingletonSlot[states[s].Type] < 0 || !IsUnchecked(states[s]))
                    continue;
                if (count == claims.Length)
                    Array.Resize(ref claims, count * 2);
                claims[count++] = new Claim
                {
                    Record = states[s].AddedBy,
                    Fold = f,
                    State = s,
                };
            }
        }
        if (count == 0)
            return;
        claims.AsSpan(0, count).Sort(static (a, b) => a.Record.CompareTo(b.Record));
        var held = false;
        foreach (ref readonly var claim in claims.AsSpan(0, count))
        {
            ref var state = ref states[claim.State];
            var entity = folds[claim.Fold].Entity;
            var holder = SingletonRival(entity, layout.SingletonSlot[state.Type]);
            if (holder.IsDefault || ReleasedInRound(holder, state.Type))
                continue;
            Reject(ref state, SingletonConflict(state.Type, holder, entity.ToString()));
            held = true;
        }
        if (held)
            RejectUnmetRequirements();
        while (RejectRivals(count))
            RejectUnmetRequirements();
    }

    // A first claim turns its rivals away once no requirement can take it back; when every one still could, record order alone decides.
    bool RejectRivals(int count)
    {
        if (firstClaims.Length < layout.SingletonCount)
            firstClaims = new int[layout.SingletonCount];
        firstClaims.AsSpan(0, layout.SingletonCount).Fill(-1);
        var lost = false;
        for (var i = 0; i < count; i++)
        {
            ref var claim = ref claims[i];
            claim.Lost = false;
            if (!IsUnchecked(states[claim.State]))
                continue;
            ref var first = ref firstClaims[layout.SingletonSlot[states[claim.State].Type]];
            if (first < 0)
                first = i;
            else
                claim.Lost = lost = true;
        }
        if (!lost)
            return false;
        MarkFallible(count);
        var settled = false;
        for (var i = 0; i < count; i++)
        {
            if (claims[i].Lost && !fallible[claims[FirstRival(i)].State])
            {
                RejectRival(i);
                settled = true;
            }
        }
        for (var i = 0; i < count && !settled; i++)
        {
            if (claims[i].Lost)
                RejectRival(i);
        }
        return true;
    }

    int FirstRival(int claim) =>
        firstClaims[layout.SingletonSlot[states[claims[claim].State].Type]];

    void RejectRival(int claim)
    {
        ref var state = ref states[claims[claim].State];
        var holder = folds[claims[FirstRival(claim)].Fold].Entity;
        Reject(
            ref state,
            SingletonConflict(state.Type, holder, folds[claims[claim].Fold].Entity.ToString())
        );
    }

    void MarkFallible(int count)
    {
        if (fallible.Length < stateCount)
            fallible = new bool[Math.Max(stateCount, fallible.Length * 2)];
        else
            Array.Clear(fallible, 0, stateCount);
        for (var i = 0; i < count; i++)
            fallible[claims[i].State] = claims[i].Lost;
        bool spread;
        do
        {
            spread = false;
            for (var i = 0; i < count; i++)
            {
                if (!claims[i].Lost)
                    continue;
                var f = claims[i].Fold;
                for (var s = folds[f].FirstState; s >= 0; s = states[s].Next)
                {
                    if (
                        fallible[s]
                        || !IsUnchecked(states[s])
                        || !RequiresFallible(f, states[s].Type)
                    )
                        continue;
                    fallible[s] = spread = true;
                }
            }
        } while (spread);
    }

    bool RequiresFallible(int f, int type)
    {
        foreach (var required in registry[type].Requires)
        {
            if (FindState(f, required) is var s and >= 0 && fallible[s])
                return true;
        }
        return false;
    }

    struct Claim
    {
        public int Record;
        public int Fold;
        public int State;
        public bool Lost;
    }

    void RejectUnmetRequirements()
    {
        bool rejected;
        do
        {
            rejected = false;
            for (var f = 0; f < foldCount; f++)
            {
                if (folds[f].CreateCancelled)
                    continue;
                for (var s = folds[f].FirstState; s >= 0; s = states[s].Next)
                {
                    ref var state = ref states[s];
                    if (!IsUnchecked(state) || UnmetRequirement(f, state.Type) is not { } missing)
                        continue;
                    Reject(ref state, missing);
                    rejected = true;
                }
            }
        } while (rejected);
    }

    string? UnmetRequirement(int f, int type)
    {
        var descriptor = registry[type];
        foreach (var required in descriptor.Requires)
        {
            if (!FoldHas(f, required))
                return MissingRequirement(descriptor, required, folds[f].Entity);
        }
        return null;
    }

    static bool IsUnchecked(in TypeState state) => state.Unchecked && state.Present && state.Added;

    void Reject(ref TypeState state, string reason)
    {
        DropPayload(state);
        state.Added = false;
        state.Present = false;
        state.HasValue = false;
        state.Unchecked = false;
        rejections.Add(reason);
    }

    void Supersede(int fold, in TypeState state)
    {
        if (supersededCount == superseded.Length)
            Array.Resize(ref superseded, supersededCount * 2);
        superseded[supersededCount++] = new Superseded
        {
            Fold = fold,
            Type = state.Type,
            Buffer = state.Buffer,
            Payload = state.Payload,
        };
    }

    // Not at fold time: the final value may hold a superseded handle again.
    void FreeSuperseded()
    {
        for (var i = 0; i < supersededCount; i++)
        {
            ref readonly var old = ref superseded[i];
            ref var outgoing = ref buffersById[old.Buffer].Payload(old.Type).RowRef(old.Payload);
            var final = FindState(old.Fold, old.Type);
            if (final >= 0 && states[final].Present && states[final].HasValue)
                FreeReplacedBuffers(
                    old.Type,
                    ref outgoing,
                    ref buffersById[states[final].Buffer]
                        .Payload(old.Type)
                        .RowRef(states[final].Payload)
                );
            else
                FreeBuffers(old.Type, ref outgoing);
        }
        supersededCount = 0;
    }

    void DropPayload(in TypeState state)
    {
        if (state.HasValue && layout.OwnsBuffers[state.Type])
            FreeBuffers(
                state.Type,
                ref buffersById[state.Buffer].Payload(state.Type).RowRef(state.Payload)
            );
    }

    bool FoldHas(int f, int type)
    {
        if (FindState(f, type) is var s and >= 0)
            return states[s].Present;
        var entity = folds[f].Entity;
        return StoredIn(allocator.Slots[entity.Index], entity, type);
    }

    bool ReleasedInRound(Entity holder, int type)
    {
        var mark = foldOf[holder.Index];
        if (mark == 0 || folds[mark - 1].Entity != holder)
            return false;
        if (folds[mark - 1].CreateCancelled)
            return true;
        return FindState(mark - 1, type) is var s and >= 0 && !states[s].Present;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void TrackEmission(int record)
    {
        if (emissionRecords.Length <= emissionCount)
            Array.Resize(ref emissionRecords, Math.Max(32, emissionCount * 2));
        emissionRecords[emissionCount] = record;
    }

    // A cancelled create skips finalisation and the policies it applies, so any other record naming the entity keeps the create.
    void KeepNamedCreates(Span<CommandRecord> records)
    {
        foreach (var r in sideRecords)
        {
            ref var record = ref records[r];
            if (!CommandKinds.IsSide(record.Kind))
                continue;
            for (var i = 0; i < record.Operands; i++)
            {
                var named = record.Operand(i);
                if (!named.IsDefault && allocator.IsCurrent(named) && CreatedInRound(named))
                    folds[foldOf[named.Index] - 1].CreateCancelled = false;
            }
        }
    }

    void AbandonRound(Span<CommandRecord> records)
    {
        foreach (ref readonly var record in records)
        {
            SettleEnds(in record);
            if (
                allocator.IsCurrent(record.Entity)
                && allocator.Slots[record.Entity.Index].State == LifecycleState.Reserved
            )
                Release(record.Entity, default, LogKind.Destroyed);
        }
        foreach (ref readonly var record in records)
        {
            if (!allocator.IsCurrent(record.Entity))
                continue;
            if (record.Kind is CommandKind.Set or CommandKind.Remove)
                HoldAsStored(record.Entity, record.Type);
            RefreshAllIndexes(record.Entity);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void TrackDestroy(int fold, int record)
    {
        if (destroyRecords.Length <= fold)
            Array.Resize(ref destroyRecords, Math.Max(32, fold * 2));
        destroyRecords[fold] = record;
    }

    void Apply(Span<CommandRecord> records)
    {
        var log = attributed;
        if (applyOrder.Length < foldCount)
        {
            applyOrder = new int[Math.Max(foldCount, applyOrder.Length * 2)];
            applyKeys = new long[applyOrder.Length];
        }
        for (var f = 0; f < foldCount; f++)
        {
            ref var fold = ref folds[f];
            if (!fold.CreateCancelled)
                fold.Target = TargetOf(ref fold).Id;
            applyOrder[f] = f;
            applyKeys[f] = ((long)fold.Source << 32) | (uint)fold.Target;
        }
        applyKeys.AsSpan(0, foldCount).Sort(applyOrder.AsSpan(0, foldCount));

        for (var i = 0; i < foldCount; i++)
        {
            var f = applyOrder[i];
            ref var fold = ref folds[f];
            var entity = fold.Entity;
            ref var slot = ref allocator.Slots[entity.Index];
            if (fold.CreateCancelled)
            {
                for (var s = fold.FirstState; s >= 0; s = states[s].Next)
                {
                    if (states[s].Present)
                        DropPayload(states[s]);
                }
                if (log is not null)
                    log.BeginReplay(TagOf(records[destroyRecords[f]]));
                Release(entity, fold.DestroyReason, LogKind.Destroyed);
                log?.EndReplay();
                continue;
            }
            var target = archetypes[fold.Target];
            var wasDetached = slot.Archetype is { Detached: true };
            // Freed here, not while folding, so a round that stops first leaves the value whole.
            for (var s = fold.FirstState; s >= 0; s = states[s].Next)
            {
                if (states[s].Vacates)
                    Vacating(states[s].Type, ref StoredValue(entity, states[s].Type));
            }
            if (fold.Created)
            {
                slot.State = LifecycleState.Alive;
                Place(entity, ref slot, target);
            }
            else if (fold.Source != fold.Target)
            {
                using var scope = TrackingAs(TracksInheritedTag(in fold));
                MoveTo(entity, ref slot, target);
            }
            if (fold.Partition >= 0)
                slot.DetachedSelf = fold.Partition == 1;
            if (fold.PartitionEmission >= 0)
            {
                var moved = slot.Detached != wasDetached;
                ref var emission = ref emissions[fold.PartitionEmission];
                emission.Dead = !moved;
                emission.Kind = slot.Detached ? EmissionKind.Detached : EmissionKind.Reattached;
                if (moved && PartitionTracked(entity))
                    RaiseTracked(entity);
                if (moved && hierarchy.HasChildren(entity))
                    partitionCascades.Add(fold.PartitionEmission);
            }

            for (var s = fold.FirstState; s >= 0; s = states[s].Next)
            {
                ref var state = ref states[s];
                ApplyState(
                    entity,
                    ref slot,
                    ref state,
                    ref state.HasValue
                        ? ref buffersById[state.Buffer].Payload(state.Type).RowRef(state.Payload)
                        : ref Unsafe.NullRef<byte>()
                );
            }

            ClearPending(ref slot);
        }
        if (!hasIndexes)
            return;
        for (var f = 0; f < foldCount; f++)
        {
            if (!folds[f].CreateCancelled)
                JoinFoldIndexes(records, in folds[f]);
        }
    }

    // Joined once the slot is no longer pending, so the index reads stored values rather than the overlay.
    void JoinFoldIndexes(Span<CommandRecord> records, in EntityFold fold)
    {
        for (var s = fold.FirstState; s >= 0; s = states[s].Next)
        {
            ref readonly var state = ref states[s];
            if (state.Claims < 0)
                continue;
            var first = layout.IndexBase[state.Type];
            for (var slot = first; slot < first + layout.IndexCount[state.Type]; slot++)
            {
                var by = claimedBy[state.Claims + slot - first];
                if (by >= 0)
                    ClaimIndex(fold.Entity, slot, records[by].Position);
                else
                    RefreshIndex(fold.Entity, slot);
            }
        }
        if (
            fold.Created
            || fold.Partition >= 0
            || (fold.PartitionEmission >= 0 && !emissions[fold.PartitionEmission].Dead)
        )
            RefreshAllIndexes(fold.Entity);
    }

    Archetype TargetOf(ref EntityFold fold)
    {
        var source = fold.Source >= 0 ? archetypes[fold.Source] : root;
        var detached =
            fold.Partition >= 0 || fold.Created ? FinalDetached(fold.Entity) : source.Detached;
        var moved = -1;
        var moves = 0;
        for (var s = fold.FirstState; s >= 0; s = states[s].Next)
        {
            if (MovesArchetype(in states[s]))
            {
                moved = s;
                moves++;
            }
        }
        if (moves == 0)
            return Partitioned(source, detached);
        if (moves == 1 && detached == source.Detached)
            return states[moved].Present
                ? WithType(source, states[moved].Type)
                : WithoutType(source, states[moved].Type);

        var words = targetWords ??= new ulong[root.Signature.Words.Length];
        source.Signature.Words.CopyTo(words, 0);
        for (var s = fold.FirstState; s >= 0; s = states[s].Next)
        {
            ref readonly var state = ref states[s];
            if (!MovesArchetype(in state))
                continue;
            if (state.Present)
                words[state.Type >> 6] |= 1UL << state.Type;
            else
                words[state.Type >> 6] &= ~(1UL << state.Type);
        }
        return ArchetypeFor(words, detached);
    }

    // From the round's final flags, so a fold lands where it ends up whichever of its ancestors' folds applies first.
    bool FinalDetached(Entity entity)
    {
        for (var node = entity; !node.IsDefault; node = hierarchy.ParentOf(node))
        {
            var mark = foldOf[node.Index];
            var self =
                mark > 0 && folds[mark - 1].Entity == node && folds[mark - 1].Partition >= 0
                    ? folds[mark - 1].Partition == 1
                    : allocator.Slots[node.Index].DetachedSelf;
            if (self)
                return true;
        }
        return false;
    }

    // An entity moves with an ancestor too, so a tracked flag anywhere above it counts.
    bool PartitionTracked(Entity entity)
    {
        for (var node = entity; !node.IsDefault; node = hierarchy.ParentOf(node))
        {
            if (foldOf[node.Index] is var mark and > 0 && folds[mark - 1].PartitionTracked)
                return true;
        }
        return false;
    }

    bool TracksInheritedTag(in EntityFold fold)
    {
        for (var s = fold.FirstState; s >= 0; s = states[s].Next)
        {
            ref readonly var state = ref states[s];
            if (
                (state.AddTracked || state.RemoveTracked || state.FlipTracked)
                && Archetype.IsInheritedTag(layout.InheritedSlot[state.Type])
            )
                return true;
        }
        return false;
    }

    bool MovesArchetype(in TypeState state) =>
        state.Present != state.Before
        && layout.Class[state.Type] is StorageClass.Column or StorageClass.SignatureTag;

    // Both routes apply a component's net change here; the caller moves the archetype and reports.
    ref byte ApplyState(Entity entity, ref EntitySlot slot, ref TypeState state, ref byte incoming)
    {
        var type = state.Type;
        if (state.Before && state.RemoveTracked)
            PropagateRemoval(entity, type);
        if (!state.Present)
        {
            ReleaseSingleton(entity, type);
            switch (layout.Class[type])
            {
                case StorageClass.Sparse:
                    if (SparseFor(type).Remove(entity.Index))
                        slot.SparseCount--;
                    break;
                case StorageClass.SparseTag:
                    SetSparseTag(entity, ref slot, type, false);
                    break;
            }
            return ref Unsafe.NullRef<byte>();
        }
        if (state.Added)
            HoldSingleton(entity, type);
        switch (layout.Class[type])
        {
            case StorageClass.Sparse when !state.Before:
            {
                if (Unsafe.IsNullRef(ref incoming))
                    return ref Unsafe.NullRef<byte>();
                var storage = SparseFor(type);
                var at = storage.AddFrom(entity, ref incoming);
                slot.SparseCount++;
                StampSparse(in state, true, storage, at);
                return ref storage.RowRef(at);
            }
            case StorageClass.SparseTag:
                SetSparseTag(entity, ref slot, type, true);
                return ref Unsafe.NullRef<byte>();
        }
        return ref ApplyValue(entity, ref slot, ref state, ref incoming);
    }

    void SetSparseTag(Entity entity, ref EntitySlot slot, int type, bool present)
    {
        if (
            (sparseTags[layout.SparseTagSlot[type]] ??= new SparseTagStorage(type)).Set(
                entity.Index,
                present
            )
        )
            slot.SparseCount = (ushort)(slot.SparseCount + (present ? 1 : -1));
    }

    // A stored component's value write and enable flip, which move nothing.
    ref byte ApplyValue(Entity entity, ref EntitySlot slot, ref TypeState state, ref byte incoming)
    {
        var type = state.Type;
        if (layout.Class[type] == StorageClass.Sparse)
        {
            var storage = StoredSparse(type);
            var at = storage.SlotOf(entity.Index);
            ref var current = ref storage.RowRef(at);
            if (state.Before && state.Added)
                storage.ClearStamps(at);
            var overwritten =
                !Unsafe.IsNullRef(ref incoming) && Overwrites(ref state, ref current, ref incoming);
            StampSparse(in state, overwritten, storage, at);
            return ref current;
        }
        var archetype = slot.Placed;
        var row = slot.Row;
        ref readonly var typeSlot = ref archetype.Map.SlotAt(archetype.Map.IndexOf(type));
        ref var cell = ref typeSlot.Column >= 0
            ? ref archetype.RowRef(typeSlot.Column, row)
            : ref Unsafe.NullRef<byte>();
        var written = state.Added;
        if (state.Before && state.Added && typeSlot.Tracked >= 0)
            archetype.ClearStamps(typeSlot.Tracked, row);
        if (
            !Unsafe.IsNullRef(ref cell)
            && !Unsafe.IsNullRef(ref incoming)
            && Overwrites(ref state, ref cell, ref incoming)
        )
            written = true;
        if (state.Reported >= 0 && layout.ReplaceOnly[type])
            ReportReplaced(ref state, ref cell);
        var enable = typeSlot.Enable;
        var flips = enable >= 0 && archetype.IsEnabled(enable, row) != state.Enable;
        if (flips)
            archetype.SetEnabled(enable, row, state.Enable);
        StampColumn(in state, written, flips, archetype, typeSlot.Tracked, row);
        if (
            flips
            && Archetype.IsInheritedTag(layout.InheritedSlot[type])
            && hierarchy.HasChildren(entity)
        )
        {
            using var scope = TrackingAs(state.FlipTracked || state.AddTracked);
            RefreshChildren(entity);
        }
        return ref cell;
    }

    unsafe void ReportReplaced(ref TypeState state, ref byte now)
    {
        ref var reported = ref stage.Payload(state.Type).RowRef(state.Reported);
        state.Replaced = !registry[state.Type].Ops.ValuesEqual(ref reported, ref now);
        (state.ReplacedOld, state.ReplacedNew) = state.Replaced
            ? observers.CaptureReplace(state.Type, ref reported, ref now)
            : (-1, -1);
    }

    bool Overwrites(ref TypeState state, ref byte cell, ref byte incoming) =>
        registry[state.Type].Column.Overwrite(this, ref state, ref cell, ref incoming);

    internal bool OverwriteFolded<T>(ref TypeState state, ref T current, in T incoming)
        where T : struct
    {
        if (state.Added)
        {
            current = incoming;
            return true;
        }
        var slot = new PlaybackSlot<T>(this, ref state, ref current);
        var before = current;
        current = incoming;
        return WriteScope.Release(ref slot, 0, in before);
    }

    static TypeState Adding(int type, bool tracked) =>
        new()
        {
            Type = type,
            Present = true,
            Enable = true,
            Added = true,
            Tracked = tracked,
            AddTracked = tracked,
            Reported = -1,
            ReplacedOld = -1,
            ReplacedNew = -1,
        };

    static TypeState Kept(int type, bool enabledBefore, bool enabled, bool tracked) =>
        new()
        {
            Type = type,
            Before = true,
            EnableBefore = enabledBefore,
            Present = true,
            Enable = enabled,
            FlipTracked = tracked,
            AddTracked = tracked,
            Reported = -1,
            ReplacedOld = -1,
            ReplacedNew = -1,
        };

    static TypeState Removing(int type, bool enabledBefore, bool tracked) =>
        new()
        {
            Type = type,
            Before = true,
            EnableBefore = enabledBefore,
            RemoveTracked = tracked,
            Reported = -1,
            ReplacedOld = -1,
            ReplacedNew = -1,
        };

    static bool StampsAdded(in TypeState state) =>
        state.AddTracked && ChangeOf(in state).StampAdded;

    static ComponentChange ChangeOf(in TypeState state) =>
        ComponentChange.Of(
            state.Before,
            state.EnableBefore,
            state.Present,
            state.Enable,
            readded: state.Before && state.Added,
            replaced: state.Replaced
        );

    // A recorded destroy is judged once its round has landed; sparing one revives its Throw edges, so every pending root is judged again.
    void GuardRecordedDestroys()
    {
        provisional.Clear();
        if (SpareViolatingRoots(destroyedRoots, destroyedRoots.Count))
            SpareViolatingRoots(pendingDestroys, pendingDestroys.Count);
    }

    void ApplySide(Span<CommandRecord> records, ref int stale)
    {
        var log = attributed;
        holdsRaises = false;
        var raised = 0;
        foreach (var r in sideRecords)
        {
            RaiseHeld(records, ref raised, r);
            ref readonly var record = ref records[r];
            var entityGone = !allocator.IsCurrent(record.Entity);
            if (entityGone && CancelledCreate(record.Entity))
                continue;
            using var at = ApplyingAt(record.Position);
            using var scope = TrackingAs(!record.Untracked);
            Replay(log, records, r);
            if (entityGone || (!record.Other.IsDefault && !allocator.IsCurrent(record.Other)))
            {
                if (!OntoReleased(in record, entityGone))
                    stale++;
                DropRecordedValue(in record);
            }
            else if (record.Kind == CommandKind.Retarget && !allocator.IsCurrent(record.OldTarget))
                RetargetOffReleased(in record);
            else
                ApplyRecorded(in record);
            SettleEnds(in record);
        }
        RaiseHeld(records, ref raised, records.Length);
        // A tag or detach reaches entities no record names, so they raise where they were and where they end up.
        foreach (var (entity, type) in heldRaises)
        {
            if (type == AncestorsOnly && allocator.IsCurrent(entity))
                hierarchy.RaiseAncestors(entity, version);
        }
        log?.EndReplay();
    }

    void RaiseHeld(Span<CommandRecord> records, ref int from, int to)
    {
        if (heldRaises.Count == 0)
            return;
        for (; from < to; from++)
        {
            ref readonly var record = ref records[from];
            if (
                !AppliesAsSide(record.Kind)
                && record.Type != AncestorsOnly
                && (!record.Untracked || record.TrackedEdit)
                && allocator.IsCurrent(record.Entity)
                && heldRaises.Contains((record.Entity, record.Type))
            )
                Propagate(record.Entity, record.Type, version);
        }
    }

    bool CancelledCreate(Entity released) =>
        released.Index < (uint)foldOf.Length
        && foldOf[released.Index] is var mark and > 0
        && folds[mark - 1].Entity == released
        && folds[mark - 1].CreateCancelled;

    // A write onto a destroyed entity gets that entity's policy, as if it had landed before the release; an extracted one has none.
    bool OntoReleased(in CommandRecord record, bool entityGone)
    {
        var (gone, left) = entityGone
            ? (record.Entity, record.Other)
            : (record.Other, record.Entity);
        if (record.Kind == CommandKind.SetParent && !entityGone)
        {
            if (record.Extracted)
                ApplyRecorded(record with { Other = default, Payload = -1 });
            else
                DestroyRecorded(left, LifecycleReason.Cascade);
            return true;
        }
        if (
            record.Kind is not (CommandKind.Relate or CommandKind.Retarget)
            || (entityGone && !layout.Edges[record.Type].Symmetric)
            || !allocator.IsCurrent(left)
        )
            return false;
        if (
            !record.Extracted
            && Unrelatable(record.Type, left, IsLive(left), gone, false) is { } error
        )
        {
            commandFailures.Add(error);
            return true;
        }
        var store = RelationsOf(record.Type);
        var steps = EdgeRules.WithoutLinksTo(StepsOf(in record), gone);
        var applied = store.Apply(in steps, ref Unsafe.NullRef<byte>(), default);
        if (record.Extracted || store.Policy != TargetPolicy.DestroySource)
            return applied;
        DestroyRecorded(left, LifecycleReason.Cascade);
        return true;
    }

    // An edge recorded off a target released since lands where the retarget pointed, carrying the payload it had when recorded.
    void RetargetOffReleased(in CommandRecord record)
    {
        if (record.Payload < 0)
            commandFailures.Add(
                new InvalidOperationException(
                    $"{record.Entity} has no {registry[record.Type].Name} edge to {record.OldTarget} to retarget."
                )
            );
        else if (layout.OwnsBuffers[record.Type])
        {
            commandFailures.Add(
                new InvalidOperationException(
                    $"{record.Entity}'s {registry[record.Type].Name} edge to {record.OldTarget} was released, and the buffers its payload held with it, so it cannot move to {record.Other}."
                )
            );
            DropRecordedValue(in record);
        }
        else
            ApplyRecorded(record with { Kind = CommandKind.Relate, OldTarget = default });
    }

    void DestroyRecorded(Entity entity, LifecycleReason reason)
    {
        ref var slot = ref allocator.Slots[entity.Index];
        if (!OwnsDestroy(slot))
            MarkDestroyed(entity, ref slot, reason, recorded: true);
    }

    void ApplyRecorded(in CommandRecord record)
    {
        try
        {
            ApplySideRecord(in record);
        }
        catch (Exception error)
        {
            // Every store checks before it takes a recorded value, so a failed one still owns its buffers.
            DropRecordedValue(in record);
            commandFailures.Add(error);
        }
    }

    internal void DropRecordedValues(CommandBuffer buffer)
    {
        foreach (ref readonly var record in buffer.records.AsSpan(0, buffer.count))
        {
            if (buffer.refusedHandles.Count > 0 && OwnsValue(record.Kind) && record.Payload >= 0)
                ForgetRefused(
                    record.Type,
                    ref buffer.Payload(record.Type).RowRef(record.Payload),
                    buffer
                );
            DropRecordedValue(in record);
        }
    }

    // The recorded value may be the stored one written back, whose buffers stay with the store.
    void DropRecordedValue(in CommandRecord record)
    {
        if (!OwnsValue(record.Kind) || record.Payload < 0 || !layout.OwnsBuffers[record.Type])
            return;
        ref var dropped = ref buffersById[record.Buffer]
            .Payload(record.Type)
            .RowRef(record.Payload);
        ref var stored = ref StoredBeside(in record, ref dropped);
        if (Unsafe.IsNullRef(ref stored))
            FreeBuffers(record.Type, ref dropped);
        else
            FreeReplacedBuffers(record.Type, ref dropped, ref stored);
    }

    ref byte StoredBeside(in CommandRecord record, ref byte dropped)
    {
        var (entity, type) = (record.Entity, record.Type);
        if (!allocator.IsCurrent(entity))
            return ref Unsafe.NullRef<byte>();
        switch (record.Kind)
        {
            case CommandKind.Set when StoredIn(allocator.Slots[entity.Index], entity, type):
                return ref StoredValue(entity, type);
            case CommandKind.Relate:
                return ref RelationsOf(type).FindPayload(entity, record.Other);
            case CommandKind.UpsertRow:
                var rows = RowsOf(type);
                for (var i = rows.SlotCount(entity) - 1; i >= 0; i--)
                {
                    ref var row = ref rows.SlotRef(entity, i);
                    if (!Unsafe.IsNullRef(ref row) && SharesBuffer(type, ref row, ref dropped))
                        return ref row;
                }
                break;
        }
        return ref Unsafe.NullRef<byte>();
    }

    EdgeSteps StepsOf(in CommandRecord record) =>
        layout
            .Edges[record.Type]
            .Normalize(
                CommandKinds.EdgeWriteOf(record.Kind),
                record.Entity,
                record.Other,
                record.OldTarget
            );

    void ApplySideRecord(in CommandRecord record)
    {
        switch (record.Kind)
        {
            case CommandKind.Relate:
                CheckRelatable(record.Type, record.Entity, record.Other);
                RelationsOf(record.Type)
                    .Apply(
                        StepsOf(in record),
                        ref buffersById[record.Buffer].Payload(record.Type).RowRef(record.Payload),
                        default
                    );
                break;
            case CommandKind.Unrelate:
            case CommandKind.ClearTargets:
            case CommandKind.ClearSources:
                RelationsOf(record.Type)
                    .Apply(StepsOf(in record), ref Unsafe.NullRef<byte>(), default);
                break;
            case CommandKind.SetParent:
                Reparent(record.Entity, record.Other, record.Payload, default);
                break;
            case CommandKind.Destroy:
                DestroyRecorded(record.Entity, record.Reason);
                break;
            case CommandKind.CancelDestroy:
                ApplyCancel(record.Entity, ref allocator.Slots[record.Entity.Index]);
                break;
            case CommandKind.Retarget:
                CheckRelatable(record.Type, record.Entity, record.Other);
                RelationsOf(record.Type)
                    .Retarget(StepsOf(in record), record.Entity, record.OldTarget);
                break;
            case CommandKind.UpsertRow:
                RowsOf(record.Type)
                    .ApplyUpsert(
                        record.Entity,
                        ref buffersById[record.Buffer].Payload(record.Type).RowRef(record.Payload),
                        default
                    );
                break;
            case CommandKind.RemoveRow:
                RowsOf(record.Type)
                    .ApplyRemove(
                        record.Entity,
                        ref buffersById[record.Buffer].Payload(record.Type).RowRef(record.Payload)
                    );
                break;
        }
    }

    void Emit(Span<CommandRecord> records)
    {
        var log = attributed;
        for (var i = 0; i < emissionCount; i++)
        {
            ref readonly var emission = ref emissions[i];
            ref readonly var fold = ref folds[emission.Fold];
            if (emission.Dead || fold.CreateCancelled)
                continue;
            if (log is not null)
                log.BeginReplay(TagOf(records[emissionRecords[i]]));
            var entity = fold.Entity;
            switch (emission.Kind)
            {
                case EmissionKind.Created:
                    changes.Append(LogKind.Created, entity, -1, default);
                    break;
                case EmissionKind.Component:
                {
                    ref readonly var state = ref states[emission.State];
                    var change = ChangeOf(in state);
                    if (change.LogRemoved)
                    {
                        Replay(log, records, state.RemovedBy);
                        changes.Append(LogKind.Removed, entity, state.Type, default);
                    }
                    Replay(log, records, state.ChangedBy);
                    LogAfterRemoval(change, entity, state.Type, default);
                    Hear(
                        change,
                        entity,
                        state.Type,
                        default,
                        state.Old,
                        state.ReplacedOld,
                        state.ReplacedNew,
                        ref change.HearAdd && observers.For(state.Type) is { WantsAdd: true }
                            ? ref StoredValue(entity, state.Type)
                            : ref Unsafe.NullRef<byte>()
                    );
                    break;
                }
                case EmissionKind.Detached:
                case EmissionKind.Reattached:
                    var lifecycle =
                        emission.Kind == EmissionKind.Detached
                            ? LogKind.Detached
                            : LogKind.Reattached;
                    EmitLifecycle(entity, lifecycle, emission.Reason);
                    break;
            }
        }
        log?.EndReplay();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void Replay(AttributedLog? log, Span<CommandRecord> records, int record)
    {
        if (log is not null && record >= 0)
            log.BeginReplay(TagOf(records[record]));
    }

    WriteTag TagOf(in CommandRecord record) => buffersById[record.Buffer].tags[record.Sequence];
}
