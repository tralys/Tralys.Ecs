namespace Tralys.Ecs;

// Every end a waiting edge, row write or reparent reaches waits with it, so a later write to that end keeps call order.
internal sealed class WaitingWrites
{
    readonly HashSet<(uint Entity, int Type)> sources = [];
    readonly HashSet<(uint Entity, int Type)> targets = [];
    readonly HashSet<(uint Entity, int Type)> rows = [];
    readonly Dictionary<uint, int> typed = [];

    // A cancel under a dying ancestor records a move to no parent, since it unparents when it applies.
    readonly Dictionary<uint, Entity> parents = [];
    readonly HashSet<uint> reparented = [];

    public bool IsEmpty => typed.Count == 0 && parents.Count == 0 && reparented.Count == 0;

    public bool HasParents => parents.Count > 0;

    public bool HasReparents => reparented.Count > 0;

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

    public bool RowsWait(uint entity, int type) => rows.Count > 0 && rows.Contains((entity, type));

    public void NoteParent(uint child, Entity left, Entity parent)
    {
        if (!left.IsDefault)
            reparented.Add(left.Index);
        reparented.Add(child);
        if (!parent.IsDefault)
            reparented.Add(parent.Index);
        parents[child] = parent;
    }

    public bool Reparented(uint entity) => reparented.Count > 0 && reparented.Contains(entity);

    public bool TryParent(uint child, out Entity parent)
    {
        parent = default;
        return parents.Count > 0 && parents.TryGetValue(child, out parent);
    }

    public bool HoldsPending(uint entity) => typed.ContainsKey(entity);

    public void Forget(uint entity)
    {
        if (typed.Remove(entity))
        {
            sources.RemoveWhere(e => e.Entity == entity);
            targets.RemoveWhere(e => e.Entity == entity);
            rows.RemoveWhere(e => e.Entity == entity);
        }
        parents.Remove(entity);
        reparented.Remove(entity);
    }

    public void Clear()
    {
        sources.Clear();
        targets.Clear();
        rows.Clear();
        typed.Clear();
        parents.Clear();
        reparented.Clear();
    }
}
