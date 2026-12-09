namespace Tralys.Ecs.Tests;

public sealed partial class IndexModelTests
{
    const int Codes = 5;
    const int Zones = 3;
    const int Dues = 6;

    [Query]
    static void Shift(ref Lot lot, [Arg] int code, [Arg] int zone)
    {
        if (lot.Code == code)
            lot.Zone = zone;
    }

    [Query(Parallel = true)]
    static void Rotate(Entity entity, ref Lot lot, Commands commands, [Arg] int salt)
    {
        switch ((entity.Index * 31u + (uint)salt) % 7)
        {
            case 0:
                lot.Code = (lot.Code + 1) % Codes;
                break;
            case 1:
                lot.Due--;
                break;
            case 2:
                commands.Remove<Lot>(entity);
                break;
            case 3:
                commands.Set(commands.Create(), lot);
                break;
        }
    }

    [Query(Parallel = true)]
    static void Defer(Entity entity, in Position position, Commands commands, [Arg] int salt)
    {
        switch ((entity.Index * 17u + (uint)salt) % 9)
        {
            case 0:
                commands.Remove<Lot>(entity);
                break;
            case 1:
                commands.Set(
                    commands.Create(),
                    new Lot
                    {
                        Code = salt % Codes,
                        Zone = salt % Zones,
                        Due = salt % Dues,
                    }
                );
                break;
            case 2:
                commands.Set(entity, new SparseLot { Code = salt % Codes });
                break;
        }
    }

    [Query]
    static void Bump(ref SparseLot lot, [Arg] int from, [Arg] int to)
    {
        if (lot.Code == from)
            lot.Code = to;
    }

    [Query, IncludePendingDestroy, IncludeDetached]
    static void Gather(Entity entity, in Lot lot, [Arg] List<Entity> into) => into.Add(entity);

    [Query, IncludePendingDestroy, IncludeDetached]
    static void GatherSparse(Entity entity, in SparseLot lot, [Arg] List<Entity> into) =>
        into.Add(entity);

    [Test]
    public async Task Every_index_matches_world_state_through_random_writes()
    {
        using var world = TestWorlds.Create(
            new WorldOptions { Executor = new ShuffledExecutor(seed: 3) }
        );
        var random = new Random(11);
        var known = new List<Entity>();
        var seen = new HashSet<Entity>();
        var found = new List<Entity>();
        var model = new Model(world);
        string? failure = null;
        for (var step = 0; step < 3000 && failure is null; step++)
        {
            found.Clear();
            var op = Step(world, random, known, found);
            RunGather(world, found);
            RunGatherSparse(world, found);
            foreach (var entity in found)
            {
                if (seen.Add(entity))
                    known.Add(entity);
            }
            if (model.Check(known, step) is { } problem)
                failure = $"step {step}, {op}: {problem}";
        }

        await Assert.That(failure).IsNull();
    }

    static string Step(World world, Random random, List<Entity> known, List<Entity> found)
    {
        var target = known.Count > 0 ? known[random.Next(known.Count)] : default;
        var state = world.StateOf(target);
        var live = state != LifecycleState.Dead;
        var lot = new Lot
        {
            Code = random.Next(Codes),
            Zone = random.Next(Zones),
            Due = random.Next(-1, Dues),
        };
        switch (random.Next(17))
        {
            case 0:
                var created = world.Create();
                world.Set(created, new Position());
                world.Set(created, lot);
                found.Add(created);
                return "create";
            case 1:
                found.Add(world.Create(new LotBundle { Lot = lot }));
                return "create bundle";
            case 2 when live:
                world.Set(target, lot);
                return "set";
            case 3 when live && world.Has<Lot>(target):
            {
                using var edit = world.Edit<Lot>(target);
                if (random.Next(3) == 0)
                    edit.Value.Code = lot.Code;
                else if (random.Next(2) == 0)
                    edit.Value.Zone = lot.Zone;
                else
                    edit.Value.Due = lot.Due;
                return "edit";
            }
            case 4 when live:
                world.Remove<Lot>(target);
                return "remove";
            case 5 when live && state != LifecycleState.PendingDestroy:
                world.Destroy(target);
                return "destroy";
            case 6 when world.allocator.Slots[target.Index].State == LifecycleState.PendingDestroy:
                world.CancelDestroy(target);
                return "cancel destroy";
            case 7 when state == LifecycleState.Alive && !world.IsDetached(target):
                world.Detach(target);
                return "detach";
            case 8 when state == LifecycleState.Alive && world.IsDetached(target):
                world.Reattach(target);
                return "reattach";
            case 9 when live:
            {
                var at = known.IndexOf(target);
                var parent = at > 0 && random.Next(4) > 0 ? known[random.Next(at)] : default;
                if (world.Exists(parent))
                    world.SetParent(target, parent);
                else
                    world.ClearParent(target);
                return "set parent";
            }
            case 10:
                RunShift(world, lot.Code, lot.Zone);
                return "serial ref";
            case 11:
                RunRotate(world, random.Next());
                return "parallel ref";
            case 12:
                RunDefer(world, random.Next());
                return "deferred commands";
            case 13:
                world.Playback();
                return "playback";
            case 14:
                world.Playback();
                return "finalising playback";
            case 15 when live:
                if (random.Next(2) == 0)
                    world.Set(target, new SparseLot { Code = lot.Code });
                else
                    world.Remove<SparseLot>(target);
                return "sparse";
            case 16:
                RunBump(world, lot.Code, random.Next(Codes));
                return "sparse ref";
            default:
                return "nothing";
        }
    }

    // A unique index orders holders by the step that last changed their key; lane moves and pending destroy keep that place.
    sealed class Model(World world)
    {
        readonly Dictionary<Entity, (int Key, int Step)> codes = [];
        readonly Dictionary<Entity, ((Entity, int) Key, int Step)> parented = [];
        readonly Dictionary<Entity, (int Key, int Step)> sparseCodes = [];
        readonly Dictionary<Entity, (int Key, int Step)> dues = [];

        public string? Check(List<Entity> known, int step)
        {
            var lots = new List<(Entity Entity, Lot Lot, int Lane)>();
            var nowCodes = new Dictionary<Entity, (int, int)>();
            var nowParented = new Dictionary<Entity, ((Entity, int), int)>();
            var nowSparse = new Dictionary<Entity, (int, int)>();
            var nowDues = new Dictionary<Entity, int>();
            foreach (var entity in known)
            {
                if (world.StateOf(entity) == LifecycleState.Dead)
                    continue;
                var lane = Lane(entity);
                if (world.TryGet<Lot>(entity, out var lot))
                {
                    if (lane >= 0)
                        lots.Add((entity, lot, lane));
                    nowCodes[entity] = (lot.Code, lane);
                    nowParented[entity] = ((world.Parent(entity), lot.Code), lane);
                    nowDues[entity] = lot.Due;
                }
                if (world.TryGet<SparseLot>(entity, out var sparse))
                    nowSparse[entity] = (sparse.Code, lane);
            }
            foreach (var entity in dues.Keys.Where(e => !nowDues.ContainsKey(e)).ToList())
                dues.Remove(entity);
            foreach (var (entity, due) in nowDues)
            {
                if (!dues.TryGetValue(entity, out var claim) || claim.Key != due)
                    dues[entity] = (due, step);
            }
            return Unique(
                    "Lot.ByCode",
                    step,
                    nowCodes,
                    codes,
                    false,
                    (key, detached) =>
                    {
                        var index = world.LotByCode();
                        var hit = (detached ? index.IncludeDetached() : index).TryGet(
                            key,
                            out var holder
                        );
                        return (hit, holder);
                    }
                )
                ?? Unique(
                    "Lot.ByCodeUnderParent",
                    step,
                    nowParented,
                    parented,
                    true,
                    (key, detached) =>
                    {
                        var index = world.LotByCodeUnderParent();
                        var hit = (detached ? index.IncludeDetached() : index).TryGet(
                            key,
                            out var holder
                        );
                        return (hit, holder);
                    }
                )
                ?? Unique(
                    "SparseLot.ByCode",
                    step,
                    nowSparse,
                    sparseCodes,
                    false,
                    (key, detached) =>
                    {
                        var index = world.SparseLotByCode();
                        var hit = (detached ? index.IncludeDetached() : index).TryGet(
                            key,
                            out var holder
                        );
                        return (hit, holder);
                    }
                )
                ?? Lists(lots)
                ?? Ordered(lots);
        }

        int Lane(Entity entity)
        {
            if (world.StateOf(entity) == LifecycleState.PendingDestroy)
                return -1;
            return world.IsDetached(entity) ? 1 : 0;
        }

        static string? Unique<TKey>(
            string name,
            int step,
            Dictionary<Entity, (TKey Key, int Lane)> now,
            Dictionary<Entity, (TKey Key, int Step)> claims,
            bool latestWins,
            Func<TKey, bool, (bool Hit, Entity Holder)> lookup
        )
            where TKey : notnull
        {
            foreach (var entity in claims.Keys.Where(e => !now.ContainsKey(e)).ToList())
                claims.Remove(entity);
            var groups = new Dictionary<(TKey, int), List<Entity>>();
            foreach (var (entity, at) in now)
            {
                if (!claims.TryGetValue(entity, out var claim) || !claim.Key.Equals(at.Key))
                    claims[entity] = (at.Key, step);
                if (at.Lane < 0)
                    continue;
                if (!groups.TryGetValue((at.Key, at.Lane), out var members))
                    groups[(at.Key, at.Lane)] = members = [];
                members.Add(entity);
            }
            foreach (var key in claims.Values.Select(c => c.Key).Distinct())
            {
                for (var lane = 0; lane < 2; lane++)
                {
                    groups.TryGetValue((key, lane), out var members);
                    if (lane == 1 && groups.ContainsKey((key, 0)))
                        continue;
                    var (hit, holder) = lookup(key, lane == 1);
                    if (members is null)
                    {
                        if (hit)
                            return $"{name} finds {holder} under {key}, which no entity holds";
                        continue;
                    }
                    if (!hit || !members.Contains(holder))
                        return $"{name} returns {(hit ? holder : "nothing")} for {key}, held by {string.Join(", ", members)}";
                    var steps = members.Select(e => claims[e].Step).ToList();
                    var winning = latestWins ? steps.Max() : steps.Min();
                    if (claims[holder].Step != winning)
                        return $"{name} gives {key} to {holder}, which claimed it at step {claims[holder].Step}; the policy wants a claim from step {winning}";
                }
            }
            return null;
        }

        string? Lists(List<(Entity Entity, Lot Lot, int Lane)> lots)
        {
            for (var zone = 0; zone < Zones; zone++)
            {
                var z = zone;
                if (
                    Differs(
                        world.LotByZone().Get(zone),
                        lots.Where(l => l.Lane == 0 && l.Lot.Zone == z)
                    )
                    || Differs(
                        world.LotByZone().IncludeDetached().Get(zone),
                        lots.Where(l => l.Lot.Zone == z)
                    )
                )
                    return $"Lot.ByZone lists the wrong members of zone {zone}";
                for (var code = 0; code < Codes; code++)
                {
                    var c = code;
                    if (
                        Differs(
                            world.LotByZoneCode().Get((zone, code)),
                            lots.Where(l => l.Lane == 0 && l.Lot.Zone == z && l.Lot.Code == c)
                        )
                        || Differs(
                            world.LotByZoneCode().IncludeDetached().Get((zone, code)),
                            lots.Where(l => l.Lot.Zone == z && l.Lot.Code == c)
                        )
                    )
                        return $"Lot.ByZoneCode lists the wrong entities for ({zone}, {code})";
                }
            }
            return null;
        }

        static bool Differs(
            EntityList list,
            IEnumerable<(Entity Entity, Lot Lot, int Lane)> expected
        )
        {
            var actual = new Entity[list.Count];
            list.CopyTo(actual);
            var wanted = expected.Select(l => l.Entity).ToHashSet();
            return actual.Length != wanted.Count || !wanted.SetEquals(actual);
        }

        string? Ordered(List<(Entity Entity, Lot Lot, int Lane)> lots)
        {
            for (var detached = 0; detached < 2; detached++)
            {
                var index = detached == 1 ? world.LotDue().IncludeDetached() : world.LotDue();
                var listed = lots.Where(l => l.Lot.Due >= 0 && l.Lane <= detached).ToList();
                if (index.Count != listed.Count)
                    return $"Lot.Due counts {index.Count}, expected {listed.Count}";
                var peeked = index.TryPeek(out var first, out _);
                if (peeked != listed.Count > 0 || (peeked && first != listed.Min(l => l.Lot.Due)))
                    return "Lot.Due peeks the wrong entry";
                for (var bound = 0; bound < Dues; bound += 2)
                {
                    var due = new List<Entity>();
                    foreach (var entity in index.Due(bound))
                        due.Add(entity);
                    var keys = due.Select(e => world.Get<Lot>(e).Due).ToList();
                    var wanted = listed.Where(l => l.Lot.Due <= bound).Select(l => l.Entity);
                    if (!due.ToHashSet().SetEquals(wanted) || due.Count != wanted.Count())
                        return $"Lot.Due({bound}) yields the wrong entities";
                    if (!keys.SequenceEqual(keys.Order()))
                        return $"Lot.Due({bound}) is out of key order";
                    for (var i = 1; i < due.Count; i++)
                    {
                        if (keys[i] == keys[i - 1] && dues[due[i]].Step < dues[due[i - 1]].Step)
                            return $"Lot.Due({bound}) yields {due[i - 1]}, keyed at step {dues[due[i - 1]].Step}, before {due[i]}, keyed at step {dues[due[i]].Step}";
                    }
                }
            }
            return null;
        }
    }
}
