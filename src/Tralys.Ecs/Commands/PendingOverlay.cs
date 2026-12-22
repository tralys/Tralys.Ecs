using System.Runtime.InteropServices;

namespace Tralys.Ecs;

internal sealed class PendingOverlay
{
    // A pending enable flip of a stored component: the value stays in storage, only the bit is overlaid.
    public const int Stored = -2;

    // Entry types below zero mark an entity's recorded lifecycle rather than a component.
    public const int Destroying = -1;
    public const int Detaching = -3;

    struct Entry
    {
        public int Type;
        public bool Present;
        public bool Enabled;
        public int Payload;
        public int Reported;
        public int Next;
    }

    readonly Dictionary<uint, int> heads = [];
    Entry[] entries = new Entry[32];
    int count;
    bool marked;

    // Every end a waiting edge, row write or reparent reaches waits with it, so a later write to that end keeps call order.
    readonly HashSet<(uint Entity, int Type)> sources = [];
    readonly HashSet<(uint Entity, int Type)> targets = [];
    readonly HashSet<(uint Entity, int Type)> rows = [];
    readonly Dictionary<uint, int> typed = [];

    // A cancel under a dying ancestor records a move to no parent, since it unparents when it applies.
    readonly Dictionary<uint, Entity> parents = [];
    readonly HashSet<uint> reparented = [];

    readonly HashSet<uint> joinedThenLeft = [];

    public bool IsEmpty =>
        heads.Count == 0 && typed.Count == 0 && parents.Count == 0 && reparented.Count == 0;

    public bool HasLifecycle { get; private set; }

    public bool HasParents => parents.Count > 0;

    public bool HasEdges => sources.Count > 0 || targets.Count > 0;

    public Dictionary<uint, Entity>.Enumerator Moves => parents.GetEnumerator();

    public bool HasReparents => reparented.Count > 0;

    int IndexOf(uint entity, int type, out int head)
    {
        head = heads.TryGetValue(entity, out var first) ? first : -1;
        for (var at = head; at >= 0; at = entries[at].Next)
        {
            if (entries[at].Type == type)
                return at;
        }
        return -1;
    }

    public bool TryGet(uint entity, int type, out bool present, out bool enabled, out int payload)
    {
        var at = IndexOf(entity, type, out _);
        if (at < 0)
        {
            present = enabled = false;
            payload = -1;
            return false;
        }
        present = entries[at].Present;
        enabled = present && entries[at].Enabled;
        payload = entries[at].Payload;
        return true;
    }

    // A flip with no entry yet leaves the value in storage and overlays only the bit.
    public void Apply(uint entity, int type, CommandKind kind, int payload)
    {
        var at = EntryOf(entity, type, kind is CommandKind.Enable or CommandKind.Disable);
        ComponentChange.Transition(kind, ref entries[at].Present, ref entries[at].Enabled);
        if (kind is CommandKind.Set or CommandKind.Remove)
            entries[at].Payload = payload;
    }

    public int ReportedOf(uint entity, int type) =>
        heads.Count > 0 && IndexOf(entity, type, out _) is var at and >= 0
            ? entries[at].Reported
            : -1;

    public void KeepReported(uint entity, int type, int payload) =>
        entries[IndexOf(entity, type, out _)].Reported = payload;

    public void Mark(uint entity, int lifecycle, bool on)
    {
        entries[EntryOf(entity, lifecycle, false)].Present = on;
        marked = HasLifecycle = true;
    }

    int EntryOf(uint entity, int type, bool stored)
    {
        var at = IndexOf(entity, type, out var head);
        if (at >= 0)
            return at;
        if (count == entries.Length)
            Array.Resize(ref entries, count * 2);
        at = count++;
        entries[at] = new Entry
        {
            Type = type,
            Present = stored,
            Payload = stored ? Stored : -1,
            Reported = -1,
            Next = head,
        };
        heads[entity] = at;
        return at;
    }

    public bool Marked(uint entity, int lifecycle, bool unmarked) =>
        IndexOf(entity, lifecycle, out _) is var at and >= 0 ? entries[at].Present : unmarked;

    public bool HasMark(uint entity, int lifecycle) => IndexOf(entity, lifecycle, out _) >= 0;

    public IEnumerable<uint> Adding(int type)
    {
        foreach (var (entity, head) in heads)
        {
            for (var at = head; at >= 0; at = entries[at].Next)
            {
                if (entries[at].Type == type && entries[at].Present)
                    yield return entity;
            }
        }
    }

    public void AddSource(uint entity, int type) => Add(sources, entity, type);

    public void AddTarget(uint entity, int type) => Add(targets, entity, type);

    public void AddRows(uint entity, int type) => Add(rows, entity, type);

    void Add(HashSet<(uint Entity, int Type)> set, uint entity, int type)
    {
        if (set.Add((entity, type)))
            typed[entity] = typed.GetValueOrDefault(entity) + 1;
    }

    public bool SourceWaits(uint entity, int type) =>
        sources.Count > 0 && sources.Contains((entity, type));

    public bool TargetWaits(uint entity, int type) =>
        targets.Count > 0 && targets.Contains((entity, type));

    public bool LinksWait(int type)
    {
        foreach (var (_, waiting) in targets)
        {
            if (waiting == type)
                return true;
        }
        return false;
    }

    public bool RowsWait(uint entity, int type) => rows.Count > 0 && rows.Contains((entity, type));

    public void NoteParent(uint child, Entity left, Entity parent)
    {
        if (!left.IsDefault)
        {
            reparented.Add(left.Index);
            if (parents.ContainsKey(child))
                joinedThenLeft.Add(left.Index);
        }
        reparented.Add(child);
        if (!parent.IsDefault)
            reparented.Add(parent.Index);
        parents[child] = parent;
        HasLifecycle = true;
    }

    public bool Reparented(uint entity) => reparented.Count > 0 && reparented.Contains(entity);

    public bool JoinedThenLeft(uint entity) =>
        joinedThenLeft.Count > 0 && joinedThenLeft.Contains(entity);

    public bool TryParent(uint child, out Entity parent)
    {
        parent = default;
        return parents.Count > 0 && parents.TryGetValue(child, out parent);
    }

    public bool HoldsPending(uint entity) => typed.ContainsKey(entity);

    public void Drop(uint entity)
    {
        heads.Remove(entity);
        // A closed batch leaves nothing staged, so no playback would ever Clear the entries it wrote.
        if (heads.Count == 0)
        {
            count = 0;
            marked = false;
            HasLifecycle = parents.Count > 0;
        }
    }

    public void Forget(uint entity)
    {
        Drop(entity);
        if (typed.Remove(entity))
            ForgetEnds(entity);
        if (parents.Remove(entity))
            HasLifecycle = marked || parents.Count > 0;
        if (reparented.Remove(entity))
            ForgetParent(entity);
        joinedThenLeft.Remove(entity);
    }

    // Left in place, the index would name whatever entity reuses it.
    void ForgetParent(uint entity)
    {
        foreach (var (child, parent) in parents)
        {
            if (parent.Index == entity)
                CollectionsMarshal.GetValueRefOrNullRef(parents, child) = default;
        }
    }

    // Out of line so releasing an entity with no waiting ends allocates no closure.
    void ForgetEnds(uint entity)
    {
        sources.RemoveWhere(e => e.Entity == entity);
        targets.RemoveWhere(e => e.Entity == entity);
        rows.RemoveWhere(e => e.Entity == entity);
    }

    public void Clear()
    {
        heads.Clear();
        count = 0;
        marked = HasLifecycle = false;
        sources.Clear();
        targets.Clear();
        rows.Clear();
        typed.Clear();
        parents.Clear();
        reparented.Clear();
        joinedThenLeft.Clear();
    }
}
