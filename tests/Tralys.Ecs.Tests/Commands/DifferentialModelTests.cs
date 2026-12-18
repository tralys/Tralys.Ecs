using System.Diagnostics;
using System.Text;
using Tralys.Analyzers;

namespace Tralys.Ecs.Tests;

public sealed partial class DifferentialModelTests
{
    static readonly int Sequences = Environment.GetEnvironmentVariable(
        "TRALYS_ORACLE_SEQUENCES"
    ) switch
    {
        null or "" => 1000,
        var text when int.TryParse(text, out var count) && count > 0 => count,
        var text => throw new InvalidOperationException(
            $"TRALYS_ORACLE_SEQUENCES must be a positive count, not '{text}'."
        ),
    };
    const int Seeded = 6;
    const int Length = 14;

    // The relations and rows the first draws pick from; later cases draw from their own stream, so older sequences stay as they were.
    const int Relations = 6;
    const int TallyRows = 1;

    enum Op
    {
        Create,
        Destroy,
        CancelDestroy,
        SetHealth,
        RemoveHealth,
        SetBurning,
        EnableBurning,
        DisableBurning,
        Detach,
        Reattach,
        SetParent,
        ClearParent,
        Relate,
        Unrelate,
        Retarget,
        ClearTargets,
        ClearSources,
        SetRow,
        RemoveRow,
        SetDialog,
        RemoveDialog,
        SetIdentity,
        SetClock,
        RemoveClock,
        SetPosition,
        RemovePosition,
        SetAnchored,
        SetBadge,
        RemoveBadge,
        EditHealth,
        ReplaceHealth,
        EditBadge,
        ReplaceBadge,
        EditKit,
        EditRowKey,
        SetOtherRow,
        RemoveOtherRow,
    }

    enum EdgeOp
    {
        Relate,
        Unrelate,
        Retarget,
        ClearTargets,
        ClearSources,
    }

    record struct Step(Op Op, int A, int B, int C, int Relation, int Value, bool Untracked);

    interface IWriter
    {
        World World { get; }
        List<char>? Results { get; }
        Entity Create();
        void Destroy(Entity entity);
        bool? CancelDestroy(Entity entity);
        void Set<T>(Entity entity, in T value)
            where T : struct, IComponent;
        bool? Remove<T>(Entity entity)
            where T : struct, IComponent;
        void SetEnabled<T>(Entity entity, bool enabled)
            where T : struct, IEnableable;
        void Replace<T>(Entity entity, in T value)
            where T : struct, IComponent;
        void Edit<T>(Entity entity, in T value)
            where T : struct, IMutableComponent;
        void Detach(Entity entity);
        void Reattach(Entity entity);
        void SetParent(Entity child, Entity parent);
        void ClearParent(Entity child);
        bool? Edge<R>(EdgeOp op, Entity source, Entity target, Entity newTarget, in R payload)
            where R : struct, IRelation;
        void SetRow<TRow>(Entity entity, in TRow row)
            where TRow : struct, IRow<int>;
        bool? RemoveRow<TRow>(Entity entity, int key)
            where TRow : struct, IRow<int>;
        void EditKit(Entity entity);
        void EditRowKey(Entity entity, int slot);
    }

    sealed class WorldWriter(World world) : IWriter
    {
        public World World => world;

        public List<char>? Results { get; } = [];

        public Entity Create() => world.Create();

        public void Destroy(Entity entity) => world.Destroy(entity);

        public bool? CancelDestroy(Entity entity) => world.CancelDestroy(entity);

        public void Set<T>(Entity entity, in T value)
            where T : struct, IComponent => world.Set(entity, value);

        public bool? Remove<T>(Entity entity)
            where T : struct, IComponent => world.Remove<T>(entity);

        public void SetEnabled<T>(Entity entity, bool enabled)
            where T : struct, IEnableable => world.SetEnabled<T>(entity, enabled);

        public void Replace<T>(Entity entity, in T value)
            where T : struct, IComponent => world.Replace(entity, value);

        public void Edit<T>(Entity entity, in T value)
            where T : struct, IMutableComponent
        {
            using var edit = world.Edit<T>(entity);
            edit.Value = value;
        }

        public void Detach(Entity entity) => world.Detach(entity);

        public void Reattach(Entity entity) => world.Reattach(entity);

        public void SetParent(Entity child, Entity parent) => world.SetParent(child, parent);

        public void ClearParent(Entity child) => world.ClearParent(child);

        public bool? Edge<R>(
            EdgeOp op,
            Entity source,
            Entity target,
            Entity newTarget,
            in R payload
        )
            where R : struct, IRelation
        {
            switch (op)
            {
                case EdgeOp.Relate:
                    world.Relate(source, target, payload);
                    break;
                case EdgeOp.Unrelate:
                    return world.Unrelate<R>(source, target);
                case EdgeOp.Retarget:
                    world.Retarget<R>(source, target, newTarget);
                    break;
                case EdgeOp.ClearTargets:
                    world.ClearTargets<R>(source);
                    break;
                case EdgeOp.ClearSources:
                    world.ClearSources<R>(source);
                    break;
            }
            return null;
        }

        public void SetRow<TRow>(Entity entity, in TRow row)
            where TRow : struct, IRow<int> => world.Rows<int, TRow>(entity).Set(row);

        public bool? RemoveRow<TRow>(Entity entity, int key)
            where TRow : struct, IRow<int> => world.Rows<int, TRow>(entity).Remove(key);

        public void EditKit(Entity entity)
        {
            using var edit = world.Edit<Kit>(entity);
            edit.Value.Items = world.Buffers<ushort>().Allocate(1);
        }

        public void EditRowKey(Entity entity, int slot)
        {
            using var edit = world.TallyRows(entity).Edit(slot);
            edit.Value.Slot = slot ^ 1;
        }
    }

    sealed class CommandWriter(CommandBuffer buffer) : IWriter
    {
        public World World => buffer.world;

        public List<char>? Results => null;

        public Entity Create() => buffer.Commands.Create();

        public void Destroy(Entity entity) => buffer.Commands.Destroy(entity);

        public bool? CancelDestroy(Entity entity)
        {
            buffer.Commands.CancelDestroy(entity);
            return null;
        }

        public void Set<T>(Entity entity, in T value)
            where T : struct, IComponent => buffer.Commands.Set(entity, value);

        public bool? Remove<T>(Entity entity)
            where T : struct, IComponent
        {
            buffer.Commands.Remove<T>(entity);
            return null;
        }

        public void SetEnabled<T>(Entity entity, bool enabled)
            where T : struct, IEnableable => buffer.Commands.SetEnabled<T>(entity, enabled);

        // A parallel body reads presence as the world stood before its run, then writes through Set.
        public void Replace<T>(Entity entity, in T value)
            where T : struct, IComponent
        {
            if (entity.IsPlaceholder || !buffer.world.Reader.Has<T>(entity))
                throw new InvalidOperationException($"{entity} has no {typeof(T).Name}.");
            buffer.Commands.Set(entity, value);
        }

        public void Edit<T>(Entity entity, in T value)
            where T : struct, IMutableComponent => Replace(entity, value);

        public void Detach(Entity entity) => buffer.Commands.Detach(entity);

        public void Reattach(Entity entity) => buffer.Commands.Reattach(entity);

        public void SetParent(Entity child, Entity parent) =>
            buffer.Commands.SetParent(child, parent);

        public void ClearParent(Entity child) => buffer.Commands.ClearParent(child);

        public bool? Edge<R>(
            EdgeOp op,
            Entity source,
            Entity target,
            Entity newTarget,
            in R payload
        )
            where R : struct, IRelation
        {
            switch (op)
            {
                case EdgeOp.Relate:
                    buffer.Commands.Relate(source, target, payload);
                    break;
                case EdgeOp.Unrelate:
                    buffer.Commands.Unrelate<R>(source, target);
                    break;
                case EdgeOp.Retarget:
                    buffer.Commands.Retarget<R>(source, target, newTarget);
                    break;
                case EdgeOp.ClearTargets:
                    buffer.Commands.ClearTargets<R>(source);
                    break;
                case EdgeOp.ClearSources:
                    buffer.Commands.ClearSources<R>(source);
                    break;
            }
            return null;
        }

        public void SetRow<TRow>(Entity entity, in TRow row)
            where TRow : struct, IRow<int> => buffer.Commands.Rows<int, TRow>(entity).Set(row);

        public bool? RemoveRow<TRow>(Entity entity, int key)
            where TRow : struct, IRow<int>
        {
            buffer.Commands.Rows<int, TRow>(entity).Remove(key);
            return null;
        }

        public void EditKit(Entity entity)
        {
            if (entity.IsPlaceholder || !buffer.world.Reader.TryGet<Kit>(entity, out var kit))
                throw new InvalidOperationException($"{entity} has no Kit.");
            buffer.Commands.Set(
                entity,
                kit with
                {
                    Items = buffer.world.Buffers<ushort>().Allocate(1),
                }
            );
        }

        // Commands write whole rows, so a key edit has no recorded form; it is refused at the call as the world refuses it.
        public void EditRowKey(Entity entity, int slot) =>
            throw new InvalidOperationException("An edit cannot change its row's key.");
    }

    interface IRelationCase
    {
        int Type { get; }
        bool? Edge(IWriter writer, EdgeOp op, Entity a, Entity b, Entity c, int value);
        List<Entity> Targets(World world, Entity source);
        string Payload(World world, Entity source, Entity target);
    }

    sealed class RelationCase<R>(Func<int, R>? payload = null) : IRelationCase
        where R : struct, IRelation
    {
        public int Type => TestWorlds.Registry.Get<R>().Index;

        public bool? Edge(IWriter writer, EdgeOp op, Entity a, Entity b, Entity c, int value) =>
            writer.Edge(op, a, b, c, payload is null ? default : payload(value));

        public List<Entity> Targets(World world, Entity source) => Collect<R>(world, source);

        public string Payload(World world, Entity source, Entity target) =>
            payload is not null && world.TryGetRelation<R>(source, target, out var value)
                ? "=" + value
                : "";
    }

    interface IRowCase
    {
        int Type { get; }
        void Set(IWriter writer, Entity entity, int key, int value);
        bool? Remove(IWriter writer, Entity entity, int key);
        IEnumerable<string> Rows(World world, Entity entity);
        IEnumerable<string> Owners(World world, Func<Entity, string> id);
    }

    sealed class RowCase<TRow>(
        Func<int, int, TRow> make,
        Func<TRow, string> show,
        bool indexed = false
    ) : IRowCase
        where TRow : struct, IRow<int>
    {
        public int Type => TestWorlds.Registry.Get<TRow>().Index;

        public void Set(IWriter writer, Entity entity, int key, int value) =>
            writer.SetRow(entity, make(key, value));

        public bool? Remove(IWriter writer, Entity entity, int key) =>
            writer.RemoveRow<TRow>(entity, key);

        public IEnumerable<string> Rows(World world, Entity entity)
        {
            var rows = new List<string>();
            foreach (var row in world.Rows<int, TRow>(entity))
                rows.Add($" {typeof(TRow).Name}{show(row)}");
            return rows;
        }

        public IEnumerable<string> Owners(World world, Func<Entity, string> id)
        {
            if (!indexed)
                yield break;
            for (var key = 0; key < 2; key++)
            {
                var owners = new List<string>();
                foreach (var owner in world.RowOwners<int, TRow>(key))
                    owners.Add(id(owner));
                owners.Sort(StringComparer.Ordinal);
                yield return $" {typeof(TRow).Name}{key}<{string.Join(",", owners)}";
            }
        }
    }

    static readonly IRelationCase[] RelationCases =
    [
        new RelationCase<Follows>(),
        new RelationCase<Escorts>(),
        new RelationCase<CrewOf>(),
        new RelationCase<AlliedWith>(),
        new RelationCase<Bonded>(),
        new RelationCase<Sworn>(),
        new RelationCase<OwnedBy>(),
        new RelationCase<Owes>(v => new Owes { Amount = v }),
        new RelationCase<Pact>(v => new Pact { Weight = v }),
        new RelationCase<Guides>(),
    ];

    interface IComponentCase
    {
        int Type { get; }
        string Key { get; }
        string? Value(World world, Entity entity);
        (string Value, bool Enabled)? Stored(World world, Entity entity);
        void Changed(ChangeSample sample, Action<Entity, bool> note);
    }

    sealed class ComponentCase<T>(string key, Func<T, object> value) : IComponentCase
        where T : struct, IComponent, ITracked
    {
        public int Type => ComponentType<T>.Index;

        public string Key => key;

        public string? Value(World world, Entity entity) =>
            world.TryGet<T>(entity, out var stored) ? value(stored).ToString() : null;

        public (string Value, bool Enabled)? Stored(World world, Entity entity) =>
            world.TryGetStored<T>(entity, out var stored)
                ? (value(stored).ToString() ?? "", world.Has<T>(entity))
                : null;

        public void Changed(ChangeSample sample, Action<Entity, bool> note)
        {
            foreach (var row in sample.Changed<T>())
                note(row.Entity, row.Added);
        }
    }

    static readonly IComponentCase[] ComponentCases =
    [
        new ComponentCase<Health>("hp", v => v.Value),
        new ComponentCase<Burning>("burn", v => v.Ticks),
        new ComponentCase<Dialog>("dialog", v => v.Page),
        new ComponentCase<Position>("pos", v => v.X),
        new ComponentCase<Badge>("badge", v => v.Number),
    ];

    static readonly IRowCase[] RowCases =
    [
        new RowCase<Tally>((k, v) => new Tally { Slot = k, Count = v }, r => $"{r.Slot}={r.Count}"),
        new RowCase<Seat>((k, _) => new Seat { Slot = k }, r => $"{r.Slot}"),
        new RowCase<Membership>(
            (k, _) => new Membership { Guild = k },
            r => $"{r.Guild}",
            indexed: true
        ),
        new RowCase<Effect>(
            (k, v) => new Effect { Kind = k, Stacks = v },
            r => $"{r.Kind}={r.Stacks}"
        ),
        new RowCase<Leg>((k, _) => new Leg { Slot = k }, r => $"{r.Slot}"),
    ];

    static bool? Edge(
        IWriter writer,
        int relation,
        EdgeOp op,
        Entity a,
        Entity b,
        Entity c,
        int value = 1
    ) => RelationCases[relation].Edge(writer, op, a, b, c, value);

    // A presence-mask key out of range is refused at the call by every path.
    static int RowKey(IRowCase rows, in Step step) =>
        rows is RowCase<Seat> && step.C == 0 ? 64 : step.Value & 1;

    static bool? Apply(IWriter writer, in Step step, List<Entity> handles)
    {
        var a = handles[step.A];
        switch (step.Op)
        {
            case Op.Create:
                handles.Add(writer.Create());
                return null;
            case Op.Destroy:
                writer.Destroy(a);
                return null;
            case Op.CancelDestroy:
                return writer.CancelDestroy(a);
            case Op.SetHealth:
                writer.Set(a, new Health { Value = step.Value });
                return null;
            case Op.RemoveHealth:
                return writer.Remove<Health>(a);
            case Op.SetBurning:
                writer.Set(a, new Burning { Ticks = step.Value });
                return null;
            case Op.EnableBurning:
                writer.SetEnabled<Burning>(a, true);
                return null;
            case Op.DisableBurning:
                writer.SetEnabled<Burning>(a, false);
                return null;
            case Op.Detach:
                writer.Detach(a);
                return null;
            case Op.Reattach:
                writer.Reattach(a);
                return null;
            case Op.SetParent:
                writer.SetParent(a, handles[step.B]);
                return null;
            case Op.ClearParent:
                writer.ClearParent(a);
                return null;
            case Op.Relate:
                return Edge(
                    writer,
                    step.Relation,
                    EdgeOp.Relate,
                    a,
                    handles[step.B],
                    default,
                    step.Value
                );
            case Op.Unrelate:
                return Edge(writer, step.Relation, EdgeOp.Unrelate, a, handles[step.B], default);
            case Op.Retarget:
                return Edge(
                    writer,
                    step.Relation,
                    EdgeOp.Retarget,
                    a,
                    handles[step.B],
                    handles[step.C]
                );
            case Op.ClearTargets:
                return Edge(writer, step.Relation, EdgeOp.ClearTargets, a, default, default);
            case Op.ClearSources:
                return Edge(writer, step.Relation, EdgeOp.ClearSources, a, default, default);
            case Op.SetRow:
                RowCases[0].Set(writer, a, step.Value & 1, step.Value);
                return null;
            case Op.RemoveRow:
                return RowCases[0].Remove(writer, a, step.Value & 1);
            case Op.SetOtherRow:
            {
                var rows = RowCases[TallyRows + step.Relation % (RowCases.Length - TallyRows)];
                rows.Set(writer, a, RowKey(rows, step), step.Value);
                return null;
            }
            case Op.RemoveOtherRow:
                return RowCases[TallyRows + step.Relation % (RowCases.Length - TallyRows)]
                    .Remove(writer, a, step.Value & 1);
            case Op.SetDialog:
                writer.Set(a, new Dialog { Page = step.Value });
                return null;
            case Op.RemoveDialog:
                return writer.Remove<Dialog>(a);
            case Op.SetIdentity:
                writer.Set(a, new Identity { Id = step.Value });
                return null;
            case Op.SetClock:
                writer.Set(a, new Clock { Tick = step.Value });
                return null;
            case Op.RemoveClock:
                return writer.Remove<Clock>(a);
            case Op.SetPosition:
                writer.Set(a, new Position { X = step.Value });
                return null;
            case Op.RemovePosition:
                return writer.Remove<Position>(a);
            case Op.SetAnchored:
                writer.Set(a, new Anchored { Length = step.Value });
                return null;
            case Op.SetBadge:
                writer.Set(a, new Badge { Number = step.Value });
                return null;
            case Op.RemoveBadge:
                return writer.Remove<Badge>(a);
            case Op.EditHealth:
                writer.Edit(a, new Health { Value = step.Value });
                return null;
            case Op.ReplaceHealth:
                writer.Replace(a, new Health { Value = step.Value });
                return null;
            case Op.EditBadge:
                writer.Edit(a, new Badge { Number = step.Value });
                return null;
            case Op.ReplaceBadge:
                writer.Replace(a, new Badge { Number = step.Value });
                return null;
            case Op.EditKit:
                writer.EditKit(a);
                return null;
            case Op.EditRowKey:
                writer.EditRowKey(a, step.Value & 1);
                return null;
        }
        throw new UnreachableException($"{step.Op} has no case.");
    }

    static bool? Run(IWriter writer, in Step step, List<Entity> handles)
    {
        if (!step.Untracked)
            return Apply(writer, step, handles);
        using var untracked = writer.World.Untracked();
        return Apply(writer, step, handles);
    }

    static bool Broken(Exception error) =>
        error is BrokenInvariantException
        || (error is AggregateException aggregate && aggregate.InnerExceptions.Any(Broken));

    [ColdPath]
    static bool Rejected(Exception error) =>
        error is InvalidOperationException or ArgumentException or AggregateException
        && !Broken(error);

    [ColdPath]
    static bool Policed(Exception error) =>
        error is TargetPolicyException
        || (error is AggregateException aggregate && aggregate.InnerExceptions.Any(Policed));

    sealed class Injected() : Exception("A scripted body failed on purpose.");

    static bool Carries(Exception? error) =>
        error is Injected
        || (error is AggregateException aggregate && aggregate.InnerExceptions.Any(Carries));

    // A recorded destroy is judged once its batch lands, so after a step a target policy turned away the paths may part.
    static bool Attempt(IWriter writer, in Step step, List<Entity> handles)
    {
        try
        {
            var result = Run(writer, step, handles);
            writer.Results?.Add(
                result switch
                {
                    true => 'T',
                    false => 'F',
                    null => '.',
                }
            );
            return false;
        }
        catch (Exception error) when (Rejected(error))
        {
            if (step.Op == Op.Create)
                throw;
            writer.Results?.Add('!');
            return Policed(error);
        }
    }

    static bool Attempt(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception error) when (Rejected(error))
        {
            return Policed(error);
        }
    }

    static (List<Entity> Handles, Entity Trigger) Setup(World world, int seed)
    {
        var random = new Random(seed);
        var writer = new WorldWriter(world);
        var handles = new List<Entity>();
        for (var i = 0; i < Seeded; i++)
            handles.Add(world.Create());
        for (var i = 1; i < Seeded; i++)
        {
            if (random.Next(3) == 0)
                world.SetParent(handles[i], handles[random.Next(i)]);
        }
        foreach (var entity in handles)
        {
            if (random.Next(2) == 0)
                world.Set(entity, new Health { Value = random.Next(1, 4) });
            if (random.Next(3) == 0)
            {
                world.Set(entity, new Burning { Ticks = 1 });
                if (random.Next(2) == 0)
                    world.SetEnabled<Burning>(entity, false);
            }
            if (random.Next(3) == 0)
                world.TallyRows(entity).Set(new Tally { Slot = random.Next(2), Count = 1 });
            if (random.Next(3) == 0)
                world.Set(entity, new Position { X = 1 });
            if (random.Next(4) == 0)
                world.Set(entity, new Dialog { Page = random.Next(1, 4) });
            if (random.Next(4) == 0)
                world.Set(entity, new Badge { Number = random.Next(1, 4) });
            if (random.Next(4) == 0)
                world.Set(entity, new Identity { Id = random.Next(1, 4) });
            if (random.Next(5) == 0)
                world.Detach(entity);
        }
        if (random.Next(2) == 0)
            world.Set(handles[random.Next(Seeded)], new Clock { Tick = 1 });
        var cases = new Random(seed * 29);
        for (var k = 0; k < 3; k++)
        {
            var a = cases.Next(Seeded);
            var b = (a + 1 + cases.Next(Seeded - 1)) % Seeded;
            var relation = Relations + cases.Next(RelationCases.Length - Relations);
            Attempt(() =>
                Edge(
                    writer,
                    relation,
                    EdgeOp.Relate,
                    handles[a],
                    handles[b],
                    default,
                    cases.Next(1, 4)
                )
            );
            var rows = RowCases[TallyRows + cases.Next(RowCases.Length - TallyRows)];
            Attempt(() => rows.Set(writer, handles[a], cases.Next(2), 1));
        }
        var kits = new Random(seed * 17);
        foreach (var entity in handles)
        {
            if (kits.Next(2) == 0)
                world.Set(
                    entity,
                    new Kit { Name = "kit", Items = world.Buffers<ushort>().Allocate(1) }
                );
        }
        for (var k = 0; k < 5; k++)
        {
            var a = random.Next(Seeded);
            var b = (a + 1 + random.Next(Seeded - 1)) % Seeded;
            var relation = random.Next(Relations);
            Attempt(() => Edge(writer, relation, EdgeOp.Relate, handles[a], handles[b], default));
        }
        for (var k = 0; k < 2; k++)
        {
            var doomed = handles[random.Next(Seeded)];
            if (random.Next(2) == 0)
                Attempt(() => world.Destroy(doomed));
        }
        return (handles, world.Create());
    }

    // Later ops and pair reuse draw from their own stream, so the sequences the older ops make stay as they were.
    // Drawn from their own stream, so adding one leaves every earlier sequence as it was; any other op is drawn from the first.
    static readonly Op[] LateOps = [Op.EditKit, Op.EditRowKey, Op.SetOtherRow, Op.RemoveOtherRow];
    static readonly Op[] EarlyOps = [.. Enum.GetValues<Op>().Except(LateOps)];

    static Step Next(
        Random random,
        Random later,
        World world,
        List<Entity> handles,
        Step? previous = null
    )
    {
        var count = handles.Count;
        var op = EarlyOps[random.Next(EarlyOps.Length)];
        if (later.Next(6) == 0)
            op = LateOps[later.Next(LateOps.Length)];
        var a = random.Next(count);
        var b = (a + 1 + random.Next(count - 1)) % count;
        var c = random.Next(count);
        var relation = random.Next(Relations);
        if (later.Next(4) == 0)
            relation = Relations + later.Next(RelationCases.Length - Relations);
        if (previous is { } last && later.Next(3) == 0 && last.A != last.B)
            (a, b, relation) = (last.B, last.A, last.Relation);
        if (op == Op.Retarget && random.Next(4) != 0)
        {
            var targets = TargetsOf(world, relation, handles[a]);
            if (targets.Count > 0)
                b = handles.IndexOf(targets[random.Next(targets.Count)]);
            if (b < 0)
                b = (a + 1) % count;
        }
        return new Step(op, a, b, c, relation, random.Next(1, 4), random.Next(6) == 0);
    }

    static List<Entity> TargetsOf(World world, int relation, Entity source) =>
        RelationCases[relation].Targets(world, source);

    static List<Entity> Collect<R>(World world, Entity source)
        where R : struct, IRelation
    {
        var targets = new List<Entity>();
        foreach (var target in world.Targets<R>(source))
            targets.Add(target);
        return targets;
    }

    sealed class Runner(Step[] steps, int count, List<Entity> handles, IWriter writer, bool throws)
        : IAddObserver<Scratchpad>
    {
        public bool Policed;

        public void OnAdd(in ObserverContext context, Entity entity, in Scratchpad value)
        {
            for (var i = 0; i < count; i++)
                Policed |= Attempt(writer, steps[i], handles);
            if (throws)
                throw new Injected();
        }
    }

    sealed class Finaliser(
        Entity trigger,
        Step[] steps,
        int count,
        List<Entity> handles,
        IWriter writer,
        bool throws
    ) : IDestroyObserver
    {
        public bool Policed;

        public void OnDestroy(in ObserverContext context, Entity entity)
        {
            if (entity != trigger)
                return;
            for (var i = 0; i < count; i++)
                Policed |= Attempt(writer, steps[i], handles);
            if (throws)
                throw new Injected();
        }
    }

    struct Scripted(Step[] steps, int count, List<Entity> handles, WorldWriter writer, Flag policed)
        : IChunkKernel
    {
        public readonly void Execute(ref ChunkView chunk)
        {
            foreach (var _ in chunk.Rows)
            {
                for (var i = 0; i < count; i++)
                    policed.Set |= Attempt(writer, steps[i], handles);
                throw new Injected();
            }
        }
    }

    sealed record Outcome(
        string Fingerprint,
        string Stamps,
        HashSet<string> Owed,
        string? Results,
        CaptureImage Capture,
        Dictionary<int, List<bool>> Partitions,
        bool[] Start,
        bool?[] Detached,
        string? Replay,
        bool Policed,
        bool Leftover,
        Exception? First,
        string? Broken
    )
    {
        public bool Lost { get; init; }
    }

    static Exception? Play(World world)
    {
        try
        {
            world.Playback();
            return null;
        }
        catch (Exception error) when (!Broken(error))
        {
            return error;
        }
    }

    sealed class Watch(World world, List<Entity> handles, LogTail tail)
    {
        public readonly LogTail Tail = tail;
        public readonly Dictionary<string, (string Value, bool Enabled)> Start = Stored(
            world,
            handles
        );
        public readonly CursorId Cursor = world.Changes.Register("oracle");
        readonly HashSet<string> written = [];
        readonly HashSet<string> flipped = [];
        Dictionary<string, (string Value, bool Enabled)>? settled;

        public bool Attempt(IWriter writer, in Step step, List<Entity> handles)
        {
            var before = Stored(writer.World, handles);
            var policed = DifferentialModelTests.Attempt(writer, step, handles);
            var after = settled = Stored(writer.World, handles);
            foreach (var key in before.Keys.Where(key => !after.ContainsKey(key)))
            {
                written.Remove(key);
                flipped.Remove(key);
            }
            if (step.Untracked)
                return policed;
            foreach (var (key, now) in after)
            {
                var had = before.TryGetValue(key, out var was);
                if (!had || was.Value != now.Value)
                    written.Add(key);
                if (had && was.Enabled != now.Enabled)
                    flipped.Add(key);
            }
            return policed;
        }

        // A net change over the steps that a tracked step of its kind made, and that nothing after the steps rewrote.
        public HashSet<string> Owed(World world, List<Entity> visible)
        {
            var owed = new HashSet<string>();
            if (settled is null)
                return owed;
            foreach (var (key, end) in Stored(world, visible))
            {
                if (!end.Enabled || !settled.TryGetValue(key, out var after) || after != end)
                    continue;
                var had = Start.TryGetValue(key, out var start);
                if (
                    (written.Contains(key) && (!had || start.Value != end.Value))
                    || (flipped.Contains(key) && had && !start.Enabled)
                )
                    owed.Add(key);
            }
            return owed;
        }
    }

    static Dictionary<string, (string Value, bool Enabled)> Stored(
        World world,
        List<Entity> handles
    )
    {
        var values = new Dictionary<string, (string, bool)>();
        for (var i = 0; i < handles.Count; i++)
        {
            var entity = handles[i];
            if (!world.Exists(entity))
                continue;
            foreach (var component in ComponentCases)
            {
                if (component.Stored(world, entity) is { } value)
                    values[component.Key + i] = value;
            }
        }
        return values;
    }

    static Outcome Finish(
        World world,
        List<Entity> handles,
        Watch watch,
        bool[] start,
        IWriter? writer,
        Func<bool> policed
    )
    {
        var first = Play(world);
        var leftover =
            world.PlaybackOwed
            || handles.Any(e => world.StateOf(e) == LifecycleState.PendingDestroy);
        var replay = Play(world)?.GetType().Name;
        var ids = new Dictionary<Entity, int>();
        for (var i = 0; i < handles.Count; i++)
            ids[handles[i]] = i;
        var partitions = new Dictionary<int, List<bool>>();
        foreach (var entry in watch.Tail.Read())
        {
            if (
                entry.Kind is not (LogKind.Detached or LogKind.Reattached)
                || !ids.TryGetValue(entry.Entity, out var id)
            )
                continue;
            if (!partitions.TryGetValue(id, out var seen))
                partitions[id] = seen = [];
            seen.Add(entry.Kind == LogKind.Detached);
        }
        var alive = handles.Where(e => world.StateOf(e) == LifecycleState.Alive).ToArray();
        var visible = handles.Select(e => alive.Contains(e) && !world.IsDetached(e) ? e : default);
        return new Outcome(
            Fingerprint(world, handles, ids),
            Stamps(world, watch.Cursor, ids),
            watch.Owed(world, [.. visible]),
            writer?.Results is { } results ? new string([.. results]) : null,
            world.Capture(alive),
            partitions,
            start,
            [.. handles.Select(e => world.Exists(e) ? world.IsDetached(e) : (bool?)null)],
            replay,
            policed() || (first is not null && Policed(first)),
            leftover,
            first,
            IndexDisagrees(world) ?? BuffersLeak(world)
        );
    }

    static string? IndexDisagrees(World world)
    {
        var stored = new Dictionary<int, List<Entity>>();
        foreach (var chunk in world.Query(QueryDesc.Builder().Read<Badge>().Build()))
        {
            var badges = chunk.Read<Badge>();
            foreach (var row in chunk.Rows)
            {
                var entity = chunk.Entities[row];
                if (world.StateOf(entity) != LifecycleState.Alive || world.IsDetached(entity))
                    continue;
                if (!stored.TryGetValue(badges[row].Number, out var holders))
                    stored[badges[row].Number] = holders = [];
                holders.Add(entity);
            }
        }
        foreach (var (number, holders) in stored)
        {
            if (!world.BadgeByNumber().TryGet(number, out var indexed))
                return $"badge {number} is stored by {string.Join(",", holders)} but not indexed";
            if (!holders.Contains(indexed))
                return $"badge {number} is indexed to {indexed}, which stores another";
        }
        for (var number = 1; number < 4; number++)
        {
            if (!stored.ContainsKey(number) && world.BadgeByNumber().TryGet(number, out var stale))
                return $"badge {number} is indexed to {stale}, which no longer stores it";
        }
        return null;
    }

    static string? BuffersLeak(World world)
    {
        var held = new HashSet<BufferHandle<ushort>>();
        foreach (
            var chunk in world.Query(
                QueryDesc.Builder().Read<Kit>().IncludePendingDestroy().IncludeDetached().Build()
            )
        )
        {
            var kits = chunk.Read<Kit>();
            foreach (var row in chunk.Rows)
                if (!kits[row].Items.IsNull)
                    held.Add(kits[row].Items);
        }
        var live = world.Buffers<ushort>().LiveCount;
        return live == held.Count ? null : $"{live} kit buffers are live, {held.Count} are held";
    }

    static string Stamps(World world, CursorId cursor, Dictionary<Entity, int> ids)
    {
        var stamps = new List<string>();
        void Note(string type, Entity entity, bool added)
        {
            if (ids.TryGetValue(entity, out var id))
                stamps.Add(added ? $"{type}{id}+" : $"{type}{id}");
        }
        var sample = world.Changes.Sample(cursor);
        foreach (var component in ComponentCases)
            component.Changed(sample, (entity, added) => Note(component.Key, entity, added));
        stamps.Sort(StringComparer.Ordinal);
        return string.Join(" ", stamps);
    }

    static string Fingerprint(World world, List<Entity> handles, Dictionary<Entity, int> ids)
    {
        string Id(Entity entity) =>
            entity.IsDefault ? "-"
            : ids.TryGetValue(entity, out var id) ? id.ToString()
            : "?";
        var text = new StringBuilder();
        for (var i = 0; i < handles.Count; i++)
        {
            var entity = handles[i];
            text.Append(i).Append(": ").Append(world.StateOf(entity));
            if (world.Exists(entity))
            {
                if (world.TryGet<Health>(entity, out var health))
                    text.Append(" hp").Append(health.Value);
                if (world.TryGetStored<Burning>(entity, out var burning))
                    text.Append(" burn")
                        .Append(burning.Ticks)
                        .Append(world.Has<Burning>(entity) ? '+' : '-');
                if (world.TryGet<Dialog>(entity, out var dialog))
                    text.Append(" dialog").Append(dialog.Page);
                if (world.TryGet<Identity>(entity, out var identity))
                    text.Append(" id").Append(identity.Id);
                if (world.Has<Clock>(entity))
                    text.Append(" clock");
                if (world.TryGet<Position>(entity, out var position))
                    text.Append(" pos").Append(position.X);
                if (world.TryGet<Anchored>(entity, out var anchored))
                    text.Append(" anchored").Append(anchored.Length);
                if (world.TryGet<Badge>(entity, out var badge))
                    text.Append(" badge").Append(badge.Number);
                if (world.IsDetached(entity))
                    text.Append(" detached");
                text.Append(" parent ").Append(Id(world.Parent(entity)));
                var children = new List<string>();
                foreach (var child in world.Children(entity))
                    children.Add(" child " + Id(child));
                text.AppendJoin("", children);
                for (var relation = 0; relation < RelationCases.Length; relation++)
                    text.AppendJoin(
                        "",
                        TargetsOf(world, relation, entity)
                            .Select(t =>
                                $" r{relation}>{Id(t)}{RelationCases[relation].Payload(world, entity, t)}"
                            )
                    );
                foreach (var rows in RowCases)
                    text.AppendJoin("", rows.Rows(world, entity));
            }
            text.AppendLine();
        }
        foreach (var rows in RowCases)
            text.AppendJoin("", rows.Owners(world, Id));
        text.AppendLine();
        text.Append("badges");
        for (var number = 1; number < 4; number++)
            text.Append(' ')
                .Append(world.BadgeByNumber().TryGet(number, out var holder) ? Id(holder) : "none");
        text.AppendLine();
        return text.ToString();
    }

    static Outcome Immediate(
        int seed,
        Random random,
        out Step[] steps,
        out List<Entity> created,
        Step[]? pinned = null
    )
    {
        using var world = TestWorlds.Logged();
        var (handles, _) = Setup(world, seed);
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var drawn = new List<Step>();
        var policed = false;
        var later = new Random(seed * 19);
        for (var i = 0; i < (pinned?.Length ?? Length); i++)
        {
            var step =
                pinned?[i]
                ?? Next(random, later, world, handles, drawn.Count > 0 ? drawn[^1] : null);
            drawn.Add(step);
            policed |= watch.Attempt(writer, step, handles);
        }
        steps = [.. drawn];
        created = handles;
        return Finish(world, handles, watch, start, writer, () => policed);
    }

    static Outcome Replayed(int seed, Step[] steps, int count, bool settled)
    {
        using var world = TestWorlds.Logged();
        var (handles, _) = Setup(world, seed);
        if (settled)
            Play(world);
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var policed = false;
        for (var i = 0; i < count; i++)
            policed |= watch.Attempt(writer, steps[i], handles);
        return Finish(world, handles, watch, start, writer, () => policed);
    }

    static Outcome Recorded(int seed, Step[] steps, List<Entity> real, HashSet<CommandKind> kinds)
    {
        using var world = TestWorlds.Logged();
        var (handles, _) = Setup(world, seed);
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var buffer = world.RentBuffer(world.runSequence, 0);
        var writer = new CommandWriter(buffer);
        foreach (var step in steps)
            Attempt(writer, step, handles);
        for (var i = 0; i < buffer.count; i++)
            kinds.Add(buffer.records[i].Kind);
        world.Submit(buffer);
        return Finish(world, real, watch, start, writer, () => false);
    }

    sealed class Flag
    {
        public bool Set;
    }

    static void InBatches(World world, List<Entity> handles, int next, Action script)
    {
        if (next == handles.Count)
        {
            script();
            return;
        }
        using (world.Batch(handles[next]))
            InBatches(world, handles, next + 1, script);
    }

    static void Batched(
        World world,
        Step[] steps,
        int from,
        List<Entity> handles,
        WorldWriter writer,
        Flag policed
    )
    {
        for (var i = from; i < steps.Length; i++)
        {
            policed.Set |= Attempt(writer, steps[i], handles);
            if (steps[i].Op != Op.Create)
                continue;
            using (world.Batch(handles[^1]))
                Batched(world, steps, i + 1, handles, writer, policed);
            return;
        }
    }

    static Outcome Batched(int seed, Step[] steps)
    {
        using var world = TestWorlds.Logged();
        var (handles, _) = Setup(world, seed);
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var policed = new Flag();
        var refused = Attempt(() =>
            InBatches(world, handles, 0, () => Batched(world, steps, 0, handles, writer, policed))
        );
        return Finish(world, handles, watch, start, writer, () => policed.Set || refused);
    }

    static readonly QueryDesc Scratched = QueryDesc.Builder().Read<Scratchpad>().Build();

    static Outcome Walked(int seed, Step[] steps)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        world.Set(trigger, new Scratchpad());
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var policed = new Flag();
        var refused = Attempt(() =>
        {
            foreach (var chunk in world.Query(Scratched))
            foreach (var _ in chunk.Rows)
            foreach (var step in steps)
                policed.Set |= Attempt(writer, step, handles);
        });
        return Finish(world, handles, watch, start, writer, () => policed.Set || refused);
    }

    static Outcome WalkedThrowing(int seed, Step[] steps, int count)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        world.Set(trigger, new Scratchpad());
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var policed = new Flag();
        var writer = new WorldWriter(world);
        var kernel = new Scripted(steps, count, handles, writer, policed);
        Exception? thrown = null;
        try
        {
            world.Query(Scratched).Run(ref kernel);
        }
        catch (Exception error)
        {
            thrown = error;
        }
        var outcome = Finish(
            world,
            handles,
            watch,
            start,
            writer,
            () => policed.Set || (thrown is not null && Policed(thrown))
        );
        return outcome with { Lost = !Carries(thrown) };
    }

    sealed class Thrower(
        Step[] steps,
        int count,
        List<Entity> handles,
        WorldWriter writer,
        Flag policed
    )
    {
        public void Run()
        {
            for (var i = 0; i < count; i++)
                policed.Set |= Attempt(writer, steps[i], handles);
        }
    }

    [Query]
    static void Rebadge(ref Badge badge, in Scratchpad pad, [Arg] Thrower thrower)
    {
        thrower.Run();
        badge.Number += 10;
        throw new Injected();
    }

    [Query(Parallel = true)]
    static void Renumber(Entity entity, ref Badge badge, in Scratchpad pad, [Arg] Entity boom)
    {
        badge.Number = badge.Number % 3 + 10;
        if (entity == boom)
            throw new Injected();
    }

    static Outcome QueryThrowing(int seed, Step[] steps, int count)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        world.Set(trigger, new Scratchpad());
        world.Set(trigger, new Badge { Number = 10 });
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var policed = new Flag();
        var writer = new WorldWriter(world);
        Exception? thrown = null;
        try
        {
            RunRebadge(world, new Thrower(steps, count, handles, writer, policed));
        }
        catch (Exception error)
        {
            thrown = error;
        }
        var outcome = Finish(
            world,
            handles,
            watch,
            start,
            writer,
            () => policed.Set || (thrown is not null && Policed(thrown))
        );
        return outcome with { Lost = !Carries(thrown) };
    }

    static Outcome ParallelThrowing(int seed, Step[] steps, int count)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        world.Set(trigger, new Scratchpad());
        world.Set(trigger, new Badge { Number = 10 });
        var apart = world.Create();
        world.Set(apart, new Scratchpad());
        world.Set(apart, new Badge { Number = 11 });
        world.Set(apart, new Position { X = 1 });
        var beside = world.Create();
        world.Set(beside, new Scratchpad());
        world.Set(beside, new Badge { Number = 12 });
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var policed = false;
        for (var i = 0; i < count; i++)
            policed |= Attempt(writer, steps[i], handles);
        Exception? thrown = null;
        try
        {
            RunRenumber(world, trigger);
        }
        catch (Exception error)
        {
            thrown = error;
        }
        var outcome = Finish(world, handles, watch, start, writer, () => policed);
        return outcome with { Lost = !Carries(thrown) };
    }

    static Outcome Observed(int seed, Step[] steps, int count, bool throws)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var runner = new Runner(steps, count, handles, writer, throws);
        world.Observers.OnAdd(runner);
        world.Set(trigger, new Scratchpad());
        var outcome = Finish(world, handles, watch, start, writer, () => runner.Policed);
        return outcome with { Lost = throws && !Carries(outcome.First) };
    }

    static Outcome Finalised(int seed, Step[] steps, int count, bool throws)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        Play(world);
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var writer = new WorldWriter(world);
        var finaliser = new Finaliser(trigger, steps, count, handles, writer, throws);
        world.Observers.OnDestroy(finaliser);
        world.Destroy(trigger);
        var outcome = Finish(world, handles, watch, start, writer, () => finaliser.Policed);
        return outcome with { Lost = throws && !Carries(outcome.First) };
    }

    static Op[] PrefixOps { get; } =
    [
        .. Enum.GetValues<Op>()
            .Where(op =>
                op
                    is not (
                        Op.Create
                        or Op.SetParent
                        or Op.ClearParent
                        or Op.CancelDestroy
                        or Op.EditKit
                        or Op.EditRowKey
                    )
            ),
    ];

    static Outcome AfterParallel(int seed, Step[] steps, bool walk)
    {
        using var world = TestWorlds.Logged();
        var (handles, trigger) = Setup(world, seed);
        world.Set(trigger, new Scratchpad());
        var watch = new Watch(world, handles, new LogTail(world));
        bool[] start = [.. handles.Select(world.IsDetached)];
        var buffer = world.RentBuffer(world.runSequence, 0);
        var commands = new CommandWriter(buffer);
        var random = new Random(seed * 13);
        var later = new Random(seed * 23);
        for (var i = 0; i < 4; i++)
        {
            var step = Next(random, later, world, handles) with
            {
                Op = PrefixOps[random.Next(PrefixOps.Length)],
            };
            Attempt(commands, step, handles);
        }
        world.Submit(buffer);
        world.runSequence++;
        var writer = new WorldWriter(world);
        var policed = new Flag();
        var refused = false;
        if (walk)
            refused = Attempt(() =>
            {
                foreach (var chunk in world.Query(Scratched))
                foreach (var _ in chunk.Rows)
                foreach (var step in steps)
                    policed.Set |= Attempt(writer, step, handles);
            });
        else
            foreach (var step in steps)
                policed.Set |= watch.Attempt(writer, step, handles);
        return Finish(world, handles, watch, start, writer, () => policed.Set || refused);
    }

    // A playback applies a batch's partition flags before its reparents, so only a batch without reparents logs each move once.
    static bool Reparents(Step step) =>
        step.Op is Op.SetParent or Op.ClearParent or Op.CancelDestroy;

    // A playback stamps each component's net change over its batch, so it may stamp less than the writes one by one did, and mark an add
    // they saw as a change, but never stamp what they left alone, nor miss a net change a tracked write of its kind made.
    static string? Unstamped(Outcome expected, Outcome actual)
    {
        static HashSet<string> Keys(string stamps) =>
            [
                .. stamps
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.TrimEnd('+')),
            ];
        var stamped = Keys(actual.Stamps);
        var reference = Keys(expected.Stamps);
        if (stamped.Except(reference).FirstOrDefault() is { } extra)
            return $"{extra} is stamped";
        if (expected.Owed.Except(stamped).FirstOrDefault() is { } missed)
            return $"{missed} is not stamped";
        return null;
    }

    static string? Compare(
        string path,
        bool equal,
        bool strict,
        bool netted,
        Outcome expected,
        Outcome actual
    )
    {
        if (actual.Lost)
            return $"{path}: the body's own exception did not surface";
        if (actual.Leftover)
            return $"{path}: a finalising playback left work owed";
        if (actual.Broken is { } broken)
            return $"{path}: {broken}";
        if (actual.Replay is { } replay)
            return $"{path}: a second finalising playback threw {replay}";
        if (!equal || expected.Policed || actual.Policed)
            return Consistent(path, false, expected, actual);
        if (actual.Fingerprint != expected.Fingerprint)
            return $"{path} ends in another state:\n{actual.Fingerprint}expected:\n{expected.Fingerprint}";
        if (strict && Unstamped(expected, actual) is { } stamp)
            return $"{path} stamps [{actual.Stamps}] ({stamp}), the immediate writes [{expected.Stamps}]";
        if (Answers(actual.Results, expected.Results) is { } step)
            return $"{path} returns {actual.Results} at step {step}, the immediate writes {expected.Results}";
        var differences = CaptureImage.Compare(expected.Capture, actual.Capture).ToList();
        if (differences.Count > 0)
            return $"{path} captures differently: {string.Join("; ", differences.Take(4))}";
        return Consistent(path, netted, expected, actual);
    }

    // A tolerance excuses a difference the strict comparison would report; one that never does is dead weight that only widens the oracle.
    enum Tolerance
    {
        JudgedAsBatch,
        ReadsAhead,
        CreatedAndDestroyed,
    }

    // Shortest sequences that once broke a path, which the draw reaches only far past Sequences; a negative run is one of these.
    static readonly (int Seed, Step[] Steps)[] Pinned =
    [
        (8987, [new(Op.ReplaceBadge, 2, 5, 0, 4, 2, false), new(Op.SetBadge, 2, 0, 0, 3, 1, true)]),
        (
            27704,
            [
                new(Op.SetHealth, 0, 3, 5, 5, 2, false),
                new(Op.RemoveHealth, 0, 2, 1, 6, 1, true),
                new(Op.SetHealth, 0, 2, 1, 2, 2, true),
            ]
        ),
        (
            3181,
            [
                new(Op.Create, 4, 2, 2, 8, 3, false),
                new(Op.SetClock, 6, 0, 2, 1, 2, true),
                new(Op.Destroy, 6, 1, 0, 0, 3, false),
            ]
        ),
    ];

    // A round that creates and destroys an entity frees a singleton it claimed at once; the calls one by one hold it until finalisation.
    static bool ClaimsThenReleases(Step[] steps)
    {
        var created = new HashSet<int>();
        var claimed = new HashSet<int>();
        var handles = Seeded;
        foreach (var step in steps)
        {
            if (step.Op == Op.Create)
                created.Add(handles++);
            else if (Claims(step) && created.Contains(step.A))
                claimed.Add(step.A);
            else if (step.Op == Op.Destroy && claimed.Contains(step.A))
                return true;
        }
        return false;
    }

    static Tolerance? Excuse(string path, Step[] steps, Outcome expected, Outcome actual) =>
        path switch
        {
            "Commands" when JudgedAsBatch(steps, expected, actual) => Tolerance.JudgedAsBatch,
            "Commands" when ReadsAhead(steps) => Tolerance.ReadsAhead,
            "Walk after parallel commands" when ClaimsThenReleases(steps) =>
                Tolerance.CreatedAndDestroyed,
            _ => null,
        };

    // Only the answers both paths gave: a write that waits is checked when it applies, so where one threw the other may not have.
    static int? Answers(string? actual, string? expected)
    {
        if (actual is null || expected is null)
            return null;
        for (var i = 0; i < Math.Min(actual.Length, expected.Length); i++)
        {
            if (actual[i] is 'T' or 'F' && expected[i] is 'T' or 'F' && actual[i] != expected[i])
                return i;
        }
        return null;
    }

    static bool Claims(Step step) => step.Op is Op.SetClock or Op.SetAnchored;

    // A parallel buffer's singleton claims and requirements are judged against its whole batch at playback, not in call order.
    // The commands path reads presence before any of its steps, so an edit after a step that set or removed the type has no equivalent.
    static bool ReadsAhead(Step[] steps)
    {
        for (var i = 0; i < steps.Length; i++)
        {
            if (TypeOfEdit(steps[i].Op) is not { } edited)
                continue;
            for (var j = 0; j < i; j++)
            {
                if (steps[j].A == steps[i].A && TypeOfWrite(steps[j].Op) == edited)
                    return true;
            }
        }
        return false;

        static Type? TypeOfEdit(Op op) =>
            op switch
            {
                Op.EditHealth or Op.ReplaceHealth => typeof(Health),
                Op.EditBadge or Op.ReplaceBadge => typeof(Badge),
                _ => null,
            };

        static Type? TypeOfWrite(Op op) =>
            op switch
            {
                Op.SetHealth or Op.RemoveHealth => typeof(Health),
                Op.SetBadge or Op.RemoveBadge => typeof(Badge),
                _ => null,
            };
    }

    static readonly string[] Claimed =
    [
        TestWorlds.Registry.Get<Clock>().Name,
        TestWorlds.Registry.Get<Anchored>().Name,
    ];

    static bool JudgedAsBatch(Step[] steps, Outcome expected, Outcome recorded) =>
        steps.Any(Claims)
        && (
            RejectsClaim(recorded.First)
            || steps.Where((step, i) => Claims(step) && expected.Results?[i] == '!').Any()
        );

    static bool RejectsClaim(Exception? error) =>
        error switch
        {
            CommandRejectedException rejected => rejected.Rejections.Any(r =>
                Claimed.Any(name => r.StartsWith(name + " ", StringComparison.Ordinal))
            ),
            AggregateException aggregate => aggregate.InnerExceptions.Any(RejectsClaim),
            _ => false,
        };

    static string? Consistent(string path, bool netted, Outcome expected, Outcome actual)
    {
        foreach (var (id, entries) in actual.Partitions)
        {
            if (actual.Detached[id] is not { } end)
                continue;
            var heard = expected.Partitions.GetValueOrDefault(id)?.Count ?? 0;
            var at = id < actual.Start.Length && actual.Start[id];
            var consistent = !netted || entries.Count <= heard;
            foreach (var detached in entries)
            {
                consistent &= detached != at;
                at = detached;
            }
            if (!consistent || at != end)
                return $"{path} logs partition moves [{string.Join(",", entries.Select(d => d ? "Detached" : "Reattached"))}] for {id}; the immediate writes logged {heard}";
        }
        return null;
    }

    [Test]
    public async Task The_tables_cover_every_relation_rows_and_tracked_component_type_the_registry_declares()
    {
        var covered = RelationCases
            .Select(c => c.Type)
            .Concat(RowCases.Select(c => c.Type))
            .Concat(ComponentCases.Select(c => c.Type))
            .ToHashSet();
        var missing = TestWorlds
            .Registry.Descriptors.ToArray()
            .Where(d =>
                (
                    d.Kind is DescriptorKind.Relation or DescriptorKind.Rows
                    || (d.Kind == DescriptorKind.Component && d.IsTracked)
                )
                && d.Name.StartsWith(
                    typeof(DifferentialModelTests).Namespace + ".",
                    StringComparison.Ordinal
                )
                && !covered.Contains(d.Index)
            )
            .Select(d => d.Name)
            .ToList();

        await Assert.That(missing).IsEmpty();
    }

    [Test]
    public async Task Every_write_path_ends_where_the_immediate_writes_do()
    {
        var kinds = new HashSet<CommandKind>();
        var effective = new HashSet<Op>();
        var excused = new HashSet<Tolerance>();
        var compared = new Dictionary<string, int>();
        var mismatches = new List<string>();
        for (var run = -Pinned.Length; run < Sequences && mismatches.Count < 3; run++)
        {
            var seed = run < 0 ? Pinned[run + Pinned.Length].Seed : 1000 + run;
            Step[] steps = [];
            try
            {
                var expected = Immediate(
                    seed,
                    new Random(seed * 7),
                    out steps,
                    out var real,
                    run < 0 ? Pinned[run + Pinned.Length].Steps : null
                );
                if (expected.Replay is { } replay)
                    mismatches.Add($"run {run}: a second immediate playback threw {replay}");
                if (expected.Leftover)
                    mismatches.Add($"run {run}: the immediate writes' playback left work owed");
                if (expected.Broken is { } broken)
                    mismatches.Add($"run {run}: the immediate writes leave {broken}");
                var cut = new Random(seed * 11).Next(steps.Length + 1);
                var netted = !steps.Any(Reparents);
                var nettedCut = !steps.Take(cut).Any(Reparents);
                var replayed = Replayed(seed, steps, cut, settled: false);
                var full = true;
                // An observer's destroys, cancels, reparents and edges apply at once beside its recorded writes, so its partition moves are not netted.
                foreach (
                    var (path, strict, nets, reference, outcome) in new (
                        string,
                        bool,
                        bool,
                        Func<Outcome>,
                        Func<Outcome>
                    )[]
                    {
                        (
                            "Commands",
                            true,
                            netted,
                            () => expected,
                            () => Recorded(seed, steps, real, kinds)
                        ),
                        ("Batch", true, false, () => expected, () => Batched(seed, steps)),
                        ("Walk", true, netted, () => expected, () => Walked(seed, steps)),
                        (
                            "Observer",
                            true,
                            false,
                            () => expected,
                            () => Observed(seed, steps, steps.Length, throws: false)
                        ),
                        (
                            "Finalisation",
                            true,
                            netted,
                            () => Replayed(seed, steps, steps.Length, settled: true),
                            () => Finalised(seed, steps, steps.Length, throws: false)
                        ),
                        (
                            "Walk after parallel commands",
                            true,
                            netted,
                            () => AfterParallel(seed, steps, walk: false),
                            () => AfterParallel(seed, steps, walk: true)
                        ),
                        (
                            "Walk that throws",
                            true,
                            nettedCut,
                            () => replayed,
                            () => WalkedThrowing(seed, steps, cut)
                        ),
                        (
                            "Observer that throws",
                            true,
                            false,
                            () => replayed,
                            () => Observed(seed, steps, cut, throws: true)
                        ),
                        (
                            "Finalisation that throws",
                            true,
                            nettedCut,
                            () => Replayed(seed, steps, cut, settled: true),
                            () => Finalised(seed, steps, cut, throws: true)
                        ),
                        (
                            "Query that throws after a ref write",
                            true,
                            nettedCut,
                            () => replayed,
                            () => QueryThrowing(seed, steps, cut)
                        ),
                        (
                            "Parallel query that throws after ref writes",
                            true,
                            nettedCut,
                            () => replayed,
                            () => ParallelThrowing(seed, steps, cut)
                        ),
                    }
                )
                {
                    compared.TryAdd(path, 0);
                    var (before, after) = (reference(), outcome());
                    var mismatch = Compare(path, true, strict, nets, before, after);
                    var judged = !before.Policed && !after.Policed;
                    if (mismatch is not null && Excuse(path, steps, before, after) is { } tolerance)
                    {
                        excused.Add(tolerance);
                        mismatch = Compare(path, false, strict, nets, before, after);
                        judged = false;
                    }
                    if (mismatch is not null)
                    {
                        mismatches.Add(
                            $"run {run}, steps {string.Join(" ", steps.Select(s => $"{s.Op}({s.A},{s.B},{s.C},r{s.Relation},{s.Value}{(s.Untracked ? ",u" : "")})"))}: {mismatch}"
                        );
                        break;
                    }
                    if (judged)
                        compared[path]++;
                    full &= judged;
                }
                if (full)
                    effective.UnionWith(
                        steps.Where((_, i) => expected.Results?[i] != '!').Select(s => s.Op)
                    );
            }
            catch (Exception error)
            {
                mismatches.Add(
                    $"run {run}, steps {string.Join(" ", steps.Select(s => $"{s.Op}({s.A},{s.B},{s.C},r{s.Relation},{s.Value}{(s.Untracked ? ",u" : "")})"))}: {error}"
                );
            }
        }

        await Assert.That(mismatches).IsEmpty();
        await Assert.That(kinds).IsEquivalentTo(Enum.GetValues<CommandKind>());
        await Assert.That(effective).IsEquivalentTo(Enum.GetValues<Op>().Except([Op.EditRowKey]));
        await Assert.That(excused).IsEquivalentTo(Enum.GetValues<Tolerance>());
        await Assert
            .That(compared.Where(path => path.Value * 3 < Sequences * 2).Select(path => path.Key))
            .IsEmpty();
    }
}
