using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal abstract class RelationStore(int type, ComponentDescriptor descriptor)
{
    public readonly int Type = type;
    public readonly EdgeRules Rules = EdgeRules.Of(descriptor);

    public TargetPolicy Policy => Rules.Policy;

    public abstract ReadOnlySpan<Entity> SourcesOf(Entity target);

    public abstract bool HasTargets { get; }

    // A free node reads as the null entity.
    public abstract int TargetNodes { get; }

    public abstract Entity TargetNode(int node);

    // Applies every step to directed edges; true when any edge was unlinked.
    public abstract bool Apply(
        World world,
        in EdgeSteps steps,
        ref byte payload,
        LifecycleReason reason
    );

    public abstract void Retarget(World world, in EdgeSteps steps, Entity source, Entity oldTarget);

    public abstract void ReleaseEntity(World world, Entity entity, LifecycleReason reason);

    public abstract void RaiseSources(Entity target, ulong version);

    public abstract void Clear();

    public abstract RelationStore Clone();

    public abstract void Load(RelationStore source);

    public abstract int EdgeCount(Entity source);

    public abstract Entity EdgeTarget(Entity source, int edge);

    public abstract ref byte EdgePayload(Entity source, int edge);
}

internal sealed class RelationStore<R> : RelationStore
    where R : struct
{
    internal struct Edge
    {
        public Entity Target;
        public R Payload;
    }

    internal struct Node
    {
        public Entity Entity;
        public int List;
        public ulong RelatedVersion;
    }

    internal readonly ref struct PayloadSlot : IReleaseSlot<R>
    {
        readonly World world;
        readonly int type;
        readonly ref Node node;
        readonly ref R payload;
        readonly Entity source;
        readonly Entity target;
        readonly LifecycleReason reason;

        public PayloadSlot(
            World world,
            int type,
            ref Node node,
            ref R payload,
            Entity source,
            Entity target,
            LifecycleReason reason
        )
        {
            this.world = world;
            this.type = type;
            this.node = ref node;
            this.payload = ref payload;
            this.source = source;
            this.target = target;
            this.reason = reason;
        }

        bool IReleaseSlot<R>.Compares => true;

        bool IReleaseSlot<R>.Stale => false;

        ref R IReleaseSlot<R>.At(int row) => ref payload;

        void IReleaseSlot<R>.ReleaseBuffers(int row, in R before)
        {
            if (world.layout.OwnsBuffers[type])
                world.ReleaseBuffers(type, in before, in payload, parallel: false);
        }

        void IReleaseSlot<R>.Stamp(int row) => Versions.Max(ref node.RelatedVersion, world.version);

        void IReleaseSlot<R>.Notify(int row, in R before)
        {
            world.changes.Append(LogKind.RelationChanged, source, type, reason, target.Bits);
            world.observers.QueueRelationChanged(
                source,
                target,
                type,
                ref Unsafe.As<R, byte>(ref Unsafe.AsRef(in before)),
                ref Unsafe.As<R, byte>(ref payload),
                reason
            );
        }

        void IReleaseSlot<R>.Reindex(int row, in R before) { }
    }

    readonly ComponentDescriptor descriptor;
    readonly EntityMap sourceMap = new();
    readonly EntityMap targetMap = new();
    Node[] sources = new Node[8];
    Node[] targets = new Node[8];
    int sourceCount;
    int targetCount;
    readonly Stack<int> freeSources = new();
    readonly Stack<int> freeTargets = new();
    readonly ListArena<Edge> edges = new();
    readonly ListArena<Entity> reverse = new();

    public RelationStore(int type, ComponentDescriptor descriptor)
        : base(type, descriptor) => this.descriptor = descriptor;

    public override RelationStore Clone()
    {
        var copy = new RelationStore<R>(Type, descriptor);
        copy.Load(this);
        return copy;
    }

    public override void Load(RelationStore other)
    {
        var source = (RelationStore<R>)other;
        sourceMap.Load(source.sourceMap);
        targetMap.Load(source.targetMap);
        Copies.Load(ref sources, source.sources, source.sourceCount);
        Copies.Load(ref targets, source.targets, source.targetCount);
        sourceCount = source.sourceCount;
        targetCount = source.targetCount;
        Copies.Load(freeSources, source.freeSources);
        Copies.Load(freeTargets, source.freeTargets);
        edges.Load(source.edges);
        reverse.Load(source.reverse);
    }

    public ReadOnlySpan<Edge> EdgesOf(Entity source)
    {
        ref var node = ref Find(sources, sourceMap, source);
        return Unsafe.IsNullRef(ref node) ? default : edges.Span(node.List);
    }

    public override ReadOnlySpan<Entity> SourcesOf(Entity target)
    {
        ref var node = ref Find(targets, targetMap, target);
        return Unsafe.IsNullRef(ref node) ? default : reverse.Span(node.List);
    }

    public EntityList ListSources(Entity target)
    {
        ref var node = ref Find(targets, targetMap, target);
        return Unsafe.IsNullRef(ref node) ? default : new EntityList(reverse, node.List);
    }

    public ListArena<Edge> EdgeLists => edges;

    public int EdgeListOf(Entity source)
    {
        ref var node = ref Find(sources, sourceMap, source);
        return Unsafe.IsNullRef(ref node) ? -1 : node.List;
    }

    public override bool HasTargets => targetCount > freeTargets.Count;

    public override int TargetNodes => targetCount;

    public override Entity TargetNode(int node) => targets[node].Entity;

    public override int EdgeCount(Entity source) => EdgesOf(source).Length;

    public override Entity EdgeTarget(Entity source, int edge) => EdgesOf(source)[edge].Target;

    public override ref byte EdgePayload(Entity source, int edge)
    {
        ref var node = ref Find(sources, sourceMap, source);
        return ref Unsafe.As<R, byte>(ref edges.At(node.List, edge).Payload);
    }

    public ulong RelatedVersionOf(Entity source)
    {
        ref var node = ref Find(sources, sourceMap, source);
        return Unsafe.IsNullRef(ref node) ? 0 : Volatile.Read(ref node.RelatedVersion);
    }

    public int IndexOf(Entity source, Entity target)
    {
        var list = EdgesOf(source);
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i].Target == target)
                return i;
        }
        return -1;
    }

    public bool Apply(World world, in EdgeSteps steps, in R payload, LifecycleReason reason)
    {
        var unlinked = false;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            switch (step.Kind)
            {
                case EdgeStepKind.Link:
                    Link(world, step.Source, step.Target, payload, reason);
                    break;
                case EdgeStepKind.Unlink:
                    unlinked |= Unlink(world, step.Source, step.Target, reason, release: true);
                    break;
                case EdgeStepKind.Detach:
                    unlinked |= Unlink(world, step.Source, step.Target, reason, release: false);
                    break;
                case EdgeStepKind.UnlinkFrom:
                    unlinked |= UnlinkFrom(world, step.Source, step.Target, reason);
                    break;
                case EdgeStepKind.UnlinkTo:
                    unlinked |= UnlinkTo(world, step.Target, step.Source, reason);
                    break;
            }
        }
        return unlinked;
    }

    public override bool Apply(
        World world,
        in EdgeSteps steps,
        ref byte payload,
        LifecycleReason reason
    ) =>
        Apply(
            world,
            steps,
            Unsafe.IsNullRef(ref payload) ? default : Unsafe.As<byte, R>(ref payload),
            reason
        );

    // The edge moves with its current payload, copied before the detach step shifts the list it lives in.
    public override void Retarget(World world, in EdgeSteps steps, Entity source, Entity oldTarget)
    {
        var at = IndexOf(source, oldTarget);
        if (at < 0)
            throw new InvalidOperationException(
                $"{source} has no {descriptor.Name} edge to {oldTarget} to retarget."
            );
        var moving = EdgesOf(source)[at].Payload;
        Apply(world, steps, moving, default);
    }

    bool UnlinkFrom(World world, Entity source, Entity kept, LifecycleReason reason)
    {
        var unlinked = false;
        for (var list = EdgesOf(source); !list.IsEmpty; list = EdgesOf(source))
        {
            var at = list[0].Target == kept ? 1 : 0;
            if (at == list.Length)
                break;
            unlinked |= Unlink(world, source, list[at].Target, reason, release: true);
        }
        return unlinked;
    }

    bool UnlinkTo(World world, Entity target, Entity kept, LifecycleReason reason)
    {
        var unlinked = false;
        for (var list = SourcesOf(target); !list.IsEmpty; list = SourcesOf(target))
        {
            var at = list[0] == kept ? 1 : 0;
            if (at == list.Length)
                break;
            unlinked |= Unlink(world, list[at], target, reason, release: true);
        }
        return unlinked;
    }

    void Link(World world, Entity source, Entity target, in R payload, LifecycleReason reason)
    {
        var at = IndexOf(source, target);
        if (at >= 0)
        {
            ref var node = ref Find(sources, sourceMap, source);
            ref var stored = ref edges.At(node.List, at).Payload;
            var slot = new PayloadSlot(world, Type, ref node, ref stored, source, target, reason);
            var before = stored;
            stored = payload;
            WriteScope.Release(ref slot, 0, in before);
            return;
        }
        ref var from = ref Ensure(
            ref sources,
            sourceMap,
            ref sourceCount,
            freeSources,
            edges,
            source
        );
        Versions.Max(ref from.RelatedVersion, world.version);
        edges.Add(from.List, new Edge { Target = target, Payload = payload });
        ref var to = ref Ensure(
            ref targets,
            targetMap,
            ref targetCount,
            freeTargets,
            reverse,
            target
        );
        reverse.Add(to.List, source);
        var copy = payload;
        world.changes.Append(LogKind.Related, source, Type, reason, target.Bits);
        world.observers.QueueRelation(
            source,
            target,
            Type,
            ref Unsafe.As<R, byte>(ref copy),
            true,
            reason
        );
    }

    bool Unlink(World world, Entity source, Entity target, LifecycleReason reason, bool release)
    {
        var at = IndexOf(source, target);
        if (at < 0)
            return false;
        ref var from = ref Find(sources, sourceMap, source);
        Versions.Max(ref from.RelatedVersion, world.version);
        var payload = edges.At(from.List, at).Payload;
        edges.RemoveAt(from.List, at);
        ref var to = ref Find(targets, targetMap, target);
        var back = reverse.Span(to.List).IndexOf(source);
        reverse.RemoveAt(to.List, back);
        if (reverse.Count(to.List) == 0)
            Free(targets, targetMap, freeTargets, reverse, target);
        world.changes.Append(LogKind.Unrelated, source, Type, reason, target.Bits);
        if (release && world.layout.OwnsBuffers[Type])
            world.FreeBuffers(Type, ref Unsafe.As<R, byte>(ref payload));
        world.observers.QueueRelation(
            source,
            target,
            Type,
            ref Unsafe.As<R, byte>(ref payload),
            false,
            reason
        );
        return true;
    }

    public override void ReleaseEntity(World world, Entity entity, LifecycleReason reason)
    {
        Apply(
            world,
            Rules.Normalize(EdgeWrite.ClearTargets, entity, default, default),
            default(R),
            reason
        );
        Apply(
            world,
            Rules.Normalize(EdgeWrite.ClearSources, entity, default, default),
            default(R),
            reason
        );
        Free(sources, sourceMap, freeSources, edges, entity);
    }

    public override void RaiseSources(Entity target, ulong version)
    {
        foreach (var source in SourcesOf(target))
        {
            ref var node = ref Find(sources, sourceMap, source);
            if (!Unsafe.IsNullRef(ref node))
                Versions.Max(ref node.RelatedVersion, version);
        }
    }

    public override void Clear()
    {
        sourceMap.Clear();
        targetMap.Clear();
        Array.Clear(sources, 0, sourceCount);
        Array.Clear(targets, 0, targetCount);
        sourceCount = targetCount = 0;
        freeSources.Clear();
        freeTargets.Clear();
        edges.Clear();
        reverse.Clear();
    }

    static ref Node Find(Node[] nodes, EntityMap map, Entity entity)
    {
        var slot = map.Get(entity.Index);
        if (slot < 0)
            return ref Unsafe.NullRef<Node>();
        ref var node = ref nodes[slot];
        return ref node.Entity == entity ? ref node : ref Unsafe.NullRef<Node>();
    }

    static ref Node Ensure<T>(
        ref Node[] nodes,
        EntityMap map,
        ref int count,
        Stack<int> free,
        ListArena<T> lists,
        Entity entity
    )
    {
        ref var found = ref Find(nodes, map, entity);
        if (!Unsafe.IsNullRef(ref found))
            return ref found;
        var slot = free.Count > 0 ? free.Pop() : count++;
        if (slot == nodes.Length)
            Array.Resize(ref nodes, nodes.Length * 2);
        var list = lists.New();
        nodes[slot] = new Node { Entity = entity, List = list };
        map.Set(entity.Index, slot);
        return ref nodes[slot];
    }

    static void Free<T>(
        Node[] nodes,
        EntityMap map,
        Stack<int> free,
        ListArena<T> lists,
        Entity entity
    )
    {
        var slot = map.Get(entity.Index);
        if (slot < 0 || nodes[slot].Entity != entity)
            return;
        lists.Free(nodes[slot].List);
        nodes[slot] = default;
        map.Remove(entity.Index);
        free.Push(slot);
    }
}

/// <summary>The targets of one source in relation <typeparamref name="R"/>, in the order they were related. It throws once an edge of
/// <typeparamref name="R"/> from that source is made or broken; take <see cref="World.SnapshotTargets{R}"/> to edit them while
/// walking.</summary>
public readonly ref struct RelationTargets<R>
    where R : struct, IRelation
{
    readonly ListArena<RelationStore<R>.Edge>? lists;
    readonly int list;
    readonly int stamp;

    internal RelationTargets(ListArena<RelationStore<R>.Edge> lists, int list)
    {
        this.lists = lists;
        this.list = list;
        stamp = lists.StampOf(list);
    }

    ReadOnlySpan<RelationStore<R>.Edge> Edges => lists is not null ? lists.Span(list) : default;

    /// <summary>How many targets the source has.</summary>
    public int Count
    {
        get
        {
            Check();
            return Edges.Length;
        }
    }

    /// <summary>The target of the edge at <paramref name="index"/>.</summary>
    public Entity this[int index]
    {
        get
        {
            Check();
            return Edges[index].Target;
        }
    }

    /// <summary>The payload of the edge at <paramref name="index"/>; the ref is valid while the list is.</summary>
    public ref readonly R Payload(int index)
    {
        Check();
        return ref Edges[index].Payload;
    }

    /// <summary>Walks the targets in the order they were related; it throws once an edge from the source is made or broken.</summary>
    public Enumerator GetEnumerator() => new(this);

    readonly void Check()
    {
        if (lists is not null && lists.StampOf(list) != stamp)
            ThrowChanged();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ThrowChanged() =>
        throw new InvalidOperationException(
            "The relation changed after its targets were read; take SnapshotTargets before an edit that makes or breaks an edge."
        );

    /// <summary>Walks a <see cref="RelationTargets{R}"/>.</summary>
    public ref struct Enumerator
    {
        readonly RelationTargets<R> targets;
        int index;

        internal Enumerator(RelationTargets<R> targets)
        {
            this.targets = targets;
            index = -1;
        }

        /// <summary>The target at the current position.</summary>
        public readonly Entity Current => targets[index];

        /// <summary>Advances; false past the last target.</summary>
        public bool MoveNext() => ++index < targets.Count;
    }
}
