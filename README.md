# Tralys.Ecs

A source-generated entity component system for .NET. Components are plain structs. At compile time the generator
emits their metadata, queries, systems, views and lookups. The core uses no reflection and is trim- and
NativeAOT-compatible. Analyzers reject a query body that breaks the world's write rules before it runs.

| Package | Role |
|---|---|
| `Tralys.Ecs` | Worlds, archetype storage, components, tags, relations, hierarchy, keyed rows, owned buffers, indexes, commands, observers, change tracking, capture and restore. Carries the generator and analyzers. |
| `Tralys.Ecs.Scheduling` | Schedules: systems in sets, run conditions, cadences, fault quarantine, playback points and schedule observers. |
| `Tralys.Ecs.Executor.Pool` | `WorkerPool`, dedicated worker threads for parallel queries. |
| `Tralys.Ecs.Testing` | `WorldHarness`, `WorldDiff`, `AllocationAssert` and `ShuffledExecutor`, for determinism and allocation tests. |

Targets `net11.0`.

## Install

```sh
dotnet add package Tralys.Ecs
dotnet add package Tralys.Ecs.Scheduling
```

## Declare

```csharp
[Component]
public partial struct Position { public float X; public float Y; }

[Component]
public partial struct Velocity { public float X; public float Y; }

[Component, UniqueIndex(nameof(Code))]
public partial struct Unit { public int Code; public int Health; }

[Tag]
public partial struct Frozen;
```

Each declaration can take options:

- Storage and presence: `[Enableable]`, `[Storage(StorageKind.Sparse)]`, `[Singleton]`, `[ReplaceOnly]`.
- Change tracking: `[Tracked]`, `[PropagateChanges(...)]`.
- Indexes: `[UniqueIndex]`, `[MultiIndex]`, `[OrderedIndex]`.

`[Relation]` declares an edge type, and `[Rows]` with a `[RowKey]` field declares keyed rows owned by an entity. A
type's identity is its fully qualified name, which must be unique across every loaded module.

`[Owns<T>]` on a class or struct makes it the one writer of the component, tag, rows or relation type `T` in its assembly: any
other type that edits, sets, removes, creates it in a bundle, walks it by `ref` in a query, holds a writable handle, or adds, edits
or removes its rows or edges fails the build, and an assembly that references the owner only reads it. `Destroy<T>` and `CancelDestroy<T>` end or revive an entity that
stores `T`, and `SetParent<T>` and `ClearParent<T>` hand its end to a parent or take it back, checked as a write of `T` where an owner holds it or the caller's assembly declares it (and of `Entity` otherwise), so the owner of a body's
identity is the one that ends it. `[Owns<Entity>]` owns
the rest: untyped destroys, revivals and reparents, detaches, untyped writes, clears and restores. `[assembly: ComponentAuthority("Server", "Client")]` on the assembly that declares shared components names
the assemblies that may own them, one owner each; every other assembly only reads them. `[ComponentAuthority("Client")]` on one
declared type names its own, in place of its assembly's, and leaves the assembly's other types alone. A wrapper that writes on its callers' behalf, such
as a generic `Set<T>` over your own entity type, carries `[Writes]`, so each call is checked with its concrete type; a
sealed class marked `[Writes]` is checked wherever it is constructed (a mark no call or construction reaches fails, TECS0056).
A generic struct that holds a writable handle of its type parameter needs no mark: it is checked wherever it is constructed, or held
in a field, over a concrete type.

## Use

```csharp
using var world = World.Create(Registry.Build(EcsModule.All));

var unit = world.Create();
world.Set(unit, new Position { X = 1 });
world.Set(unit, new Unit { Code = 7, Health = 10 });

using (var edit = world.Edit<Position>(unit))
    edit.Value.X += 1;

world.UnitByCode().TryGet(7, out var found);
```

```csharp
public readonly record struct GameTick(double Seconds, float Delta) : ITickContext;

[SystemSet]
public sealed class Simulation;

[Schedule, Set<Simulation>]
public sealed partial class GameSchedule;

[System, InSet<Simulation>]
public sealed partial class MoveSystem : SystemBase
{
    [Query(Parallel = true), Without<Frozen>]
    static void Move(ref Position position, in Velocity velocity, [Arg] float delta)
    {
        position.X += velocity.X * delta;
        position.Y += velocity.Y * delta;
    }

    protected override void OnRun(in RunContext context) =>
        RunMove(context.World, context.Tick<GameTick>().Delta);
}

var builder = new ScheduleBuilder<GameTick>(GameSchedule.Declaration);
builder.Add(new MoveSystem());
var schedule = builder.Build(world);
schedule.Run(new GameTick(seconds, delta));
```

## Verbs

The same verbs mean the same thing on `World`, `WorldEntity`, lookups, `Rows` and generated views.

| Verb | Meaning |
|---|---|
| `Has` | Present: stored and, for an `[Enableable]` type, enabled. |
| `Get` / `TryGet` / `Find` | `ref readonly` read that throws if absent / copy out / optional reference. |
| `Edit` / `FindEdit` / `EditOrAdd` | Scoped `ref` write; it stamps and reindexes on dispose, and only if the value changed. |
| `Set` / `Replace` / `Remove` | Add or overwrite / overwrite a present value / remove. |
| `SetEnabled` | Flip a stored `[Enableable]` value. |
| `HasStored`, `TryGetStored` | As `Has` and `TryGet`, but a disabled value counts. |

A handle is usable while `IsLive`: it exists, and neither it nor an ancestor is pending destroy.

## When writes apply

- **Outside a walk:** writes apply at once.
- **Serial `[Query]` body or `[Collect]` predicate:**
  - Writes values at once.
  - A structural change records, and applies when the walk closes, before `RunX` returns; nothing moves while the walk is open.
- **Parallel body:**
  - Writes its own `ref` columns.
  - Reads through a `WorldReader` parameter; it can't take a `World` or `WorldEntity` (TECS0015).
  - Records structural changes through a `Commands` parameter, applied at the next playback.
- **Destroy:** `Destroy` marks the entity pending. It stays readable until a finalising playback, and an observer can
  still rescue it before finalisation.
- **Readonly references:** a non-`readonly` struct method called through a `ref readonly` runs on a copy, so
  TECS0046 rejects the call.

## Changes, capture and threading

- `world.Changes` hands out cursors: `Sample(cursor).Changed<T>()` and `ChangedRows<TKey, TRow>()` report what a
  `[Tracked]` type stamped since the cursor's last commit. `Changes.Watch<TBits, TScope>` turns stamps and the structural
  changes it asks for into per-entity work across declared hops, each watch holding only its own.
- `world.Observers` notifies add, remove, replace and destroy observers. An enable reaches them as an add and a
  disable as a removal. An immediate write reports at once; a playback reports each component's net change over the
  batch.
- `Snapshot` and `Reset` rewind a whole world. `Capture` and `Restore` move a subtree between worlds, and
  `CaptureImage.Write` and `Read` persist it. Reading refuses bytes whose type, `SchemaVersion` or layout has
  changed.
- Parallel queries run on `WorldOptions.Executor`, inline by default:
  `World.Create(registry, new WorldOptions { Executor = new WorkerPool() })`.
- A schedule never runs two systems at once, so its order is total. After a system leaves recorded work, the
  schedule plays it back, so the next system sees it.
- `[After<T>]` and `[Before<T>]` order a system, or every member of a set, against another system or a set. A set can
  sit in another (`[SystemSet, InSet<Parent>]`). A schedule runs the sets it lists in the order its `[Set<...>]`
  attributes give, and within each sorts systems by their edges and their sets' edges, keeping add order for the rest;
  a set it does not list only groups systems for ordering. It refuses a cycle, or an edge to a system it lacks.

## Building

```sh
dotnet build Tralys.Ecs.slnx
dotnet run --project tests/Tralys.Ecs.Tests
dotnet run --project tests/Tralys.Ecs.Generators.Tests
dotnet run --project tests/Tralys.Ecs.Scheduling.Tests
dotnet publish tests/Tralys.Ecs.Aot.Smoke -c Release
```

Warnings are errors. Each package tracks its public API in `PublicAPI.*.txt`. Working in the repo:
[CLAUDE.md](CLAUDE.md).

## License

MIT.
