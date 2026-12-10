# Changelog

All notable changes to this project are documented here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.6.2] - 2026-12-10

### Added

- `[After<T>]` and `[Before<T>]` order a system, or every member of a set, against a system or a set. Against a set, the
  edge means each member of it that is not also a member of what declares the edge, so a system or set ordered after a
  set that holds it runs after the rest of it. A schedule sorts each set it lists by these edges, then the systems in no
  set, keeping add order for the systems no edge orders. `ScheduleBuilder.Build` fails, naming what is wrong, on a cycle
  (each of its links and the attribute behind it), an edge against the schedule's set order, or an edge to a system or
  set the schedule lacks. The generator records the edges in `SystemOrder.After`, `Before` and `Sets`.
- A set can sit in another (`[SystemSet, InSet<Parent>]`), and its members are members of both. A set the schedule lists
  runs its members together; any other set only groups systems for ordering, and its members need not run together. A
  system runs in the listed set that holds its own, or the one `SystemConfig.InSet` configures, so a group can be
  declared once and placed in a different listed set by each schedule. `SystemOrder.Sets` carries a system's set and
  each set holding it with their edges, and `SetOrder` one set's edges.
- `ScheduleBuilder.ReverseTies` breaks those ties in reverse add order, so a test run exposes an order that held only by
  the add order; `ScheduleBuilder.AllowAbsentTargets` drops an edge to a system or set the schedule lacks, for a test rig
  that runs only some of an application's systems on purpose. Both hold for every replan.
- TECS0059 fails a system or set ordered against itself, both after and before one target, or against a type that is
  neither a concrete system nor a set; a set ordered against a set or system inside it, which orders nothing; a set
  nested in itself; a schedule that lists a set and a set holding it; and a nesting or ordering attribute on a type
  that is neither a `[System]` nor a `[SystemSet]`. TECS0029 fails a set nested in a type that is not a set.

### Changed

- A system whose set the schedule does not list now fails the build only when no set holding it is listed either, and
  `SystemConfig.InSet` may place a system whose own sets the schedule does not list; it still fails when they name a
  listed set other than the configured one. A schedule's declared systems include those in a set nested in one of its
  sets.

## [0.6.1] - 2026-12-09

### Changed

- The analyzers skip work that cannot report, cutting their cost about tenfold in a large consumer with the same
  diagnostics: TECS0058 binds only names the generated plumbing could answer to, the ownership checks look only at
  generic members and gather a compile's owners only once a check needs them, TECS0019 builds no flow graph for a body
  that names no borrow, and the world-reach cache no longer holds one lock across its type search.

## [0.6.0] - 2026-12-09

### Added

- TECS0057 fails a `[ComponentInstance]` whose generic definition comes from an assembly an older generator built; rebuild
  that assembly.
- TECS0058 fails hand-written code that names the runtime's `Tralys.Ecs.Generated` namespace, whose factories make values
  that are sound only where the generator puts them; an assembly the runtime grants its internals is exempt.
- `[Borrow(WalkOnly = true)]` marks a borrow only a walk hands out, `OptionalRef<T>` and a `ChunkView`'s `TrackedSpan<T>`,
  `ColumnEdit<T>`, `SparseTerm<T>` and `SparseEdit<T>`: TECS0019 never treats one, or a `ref` taken from it, as stale, since
  nothing moves while a walk is open.
- Each assembly records its public systems and their sets (`SystemManifestAttribute`), so a schedule requires the public
  systems a referenced assembly puts in its sets; an internal system stays its own assembly's.
- `CachedQuery.RunParallelFor` and `ReduceParallelFor` run a query over a list of entities, in list order, as the one worker
  of a partitioned run.

### Changed

- A broken invariant that `WorldOptions.VerifyInvariants` finds is no longer an `InvalidOperationException`, so a
  `catch` or assertion meant for a rejected call can no longer swallow it.
- TECS0019 checks a `[Borrow]` handed in as a parameter (an `in` component, which may be a copy, is not one), and counts
  a call that can reach a world through a held interface, a held class with a member a subclass may override, or a
  referenced base's private fields. A class with nothing to override is not open, and an auto-property setter is trivial
  from a referenced assembly as from source. The message names the route to the world, and gives a borrow handed in its
  own remedy.
- TECS0005 looks inside struct fields: an entity in a managed collection nested in a component's struct field fails the
  build.
- These declarations now fail the build: a static lookup on a system, a tag with an instance field, a bundle holding one
  type twice, a category bit outside 0 to 63, a second or a static row key, a row key of a type the module cannot see, a
  closed presence-mask instance with a float key, and nested types whose index accessors share a name.
- TECS0056 also refuses `[Writes]` on a query, a collect predicate or an act, on a base member a derived type implements an
  interface with, and on a class that reaches a `new()` constraint through a nested type argument, a member or a base.
- `ComponentDescriptor.Fields` lists auto-properties under their property names, so capture policies apply to them and a
  restore remaps an `Entity` held in one.
- Capture images are format version 4, which records the image's length, so `CaptureImage.Read` takes only the image's own
  bytes and leaves the stream right after it, and a stream that cannot seek is no longer copied to its end. Images written
  by 0.5.0 are refused.
- `RelationTargets<R>.Payload` returns a copy rather than a `ref readonly`, so a payload read can no longer outlive the
  edge list it points into.
- `World.Dispose` under `CheckThread` throws on a thread other than the owner.
- A system's generated query runner binds the system's lookup fields to its world every time it runs, so one called
  outside `Run`, or on another world, reads the world it was given.

## [0.5.0] - 2026-12-06

### Changed

- `SetParent` and `ClearParent` are ownership writes: a child ends with its parent, and leaves a dying one alive, so the
  untyped calls on `World`, `WorldEntity` and `Commands` are `[Owns<Entity>]`'s, as untyped destroys are.

### Added

- `World.SetParent<T>`, `World.ClearParent<T>` and their `WorldEntity` forms reparent a child that stores `T`, and throw
  on one that does not; ownership checks them as writes of `T` where an owner holds it or the caller's assembly declares
  it, and of `Entity` otherwise, as it does `Destroy<T>`.

## [0.4.0] - 2026-12-06

### Added

- `[Owns<T>]` makes a type the one writer of a component or tag in its assembly; edits, sets, removes, bundle creates,
  query `ref` columns and writable handles anywhere else fail the build (TECS0051), as does a second
  owner (TECS0052). A referencing assembly only reads what its references own. `[Owns<Entity>]` owns untyped destroys
  and revivals, detaches, untyped writes, clears and restores.
- `World.Destroy<T>`, `WorldEntity.Destroy<T>` and `World.CancelDestroy<T>` end or revive an entity that stores `T`, and
  throw on one that does not; ownership checks them as writes of `T` where an owner holds it or the caller's assembly
  declares it, and of `Entity` otherwise, so a body's lifetime belongs to the owner of its identity. `[Owns<Entity>]` is refused in an assembly whose
  references already own it.
- `[assembly: ComponentAuthority(...)]` names the assemblies that may own an assembly's components (TECS0053); every
  other assembly only reads them.
- A write whose component type is a type parameter fails where ownership applies (TECS0054), since no owner can be
  checked; `[Writes]` on the wrapper moves the check to each call, with its concrete type, and on a generic class to
  each construction.
- `[Writes]` fails the build (TECS0056) where no call or construction reaches the check: on an override, an interface
  implementation, a virtual or abstract member, an operator, a conversion, a finalizer, a member the language calls
  implicitly (`GetEnumerator`, `Dispose`, `Deconstruct`, `GetAwaiter`, …), a lambda, a struct, an unsealed or static
  class, or a marked class handed to a `new()` constraint. A class-level mark covers only its instance members. A
  lifetime write of a type parameter is delegated only to a mark that is itself `Lifetime`.
- An assembly an authority list names writes a shared component only through its own owner of it; with none, it
  reads it.
- `World.Extract`, `RefLookup<T>`'s constructor and the generated-code gateway's write routes carry `[Writes]`.
- A `[SuppressMessage]` or `[UnconditionalSuppressMessage]` naming TECS0051-0054 or TECS0056 fails the build (TECS0055),
  whatever order its arguments come in.

### Changed

- An `EntityBatch` whose changes wait for the next playback is open until disposed, as one that applies at its dispose is:
  `Playback`, capture and the other settled-only calls throw inside it, and a walk opened in it leaves its records for the
  next playback.
- The generated index and rows accessor classes of a nested type join the names of the types it is nested in with `_`:
  `Outer.Inner`'s are `Outer_InnerIndexes` and `Outer_InnerRowsAccess`, where they were `OuterInnerIndexes` and
  `OuterInnerRowsAccess`. Rename references to them. Two types whose accessor classes would still share a name in one
  namespace, such as `A.B_C` and `A_B.C`, are each reported on their declaration (TECS0042), naming the class they share.
- A type's capture shape covers the offset and size of each field and the offset of every entity and buffer handle it
  holds, as measured at run time, so reading refuses bytes laid out at other offsets with the same field types and order.
  Capture images are format version 3; images written by 0.3.0 are refused.

### Removed

- TECS0049 and TECS0050. The runtime marks its protocol steps with Tralys.Analyzers' `[OwnedBy]`, checked by TRA0006
  and TRA0007, which also see a caller in another assembly.

## [0.3.0] - 2026-12-01

### Fixed

- A playback applied waiting serial records and parallel commands in the order of the systems that recorded them, while
  every other rule counts a serial record at its call and a parallel command at playback. A `CancelDestroy` recorded in a
  batch after an earlier system's parallel `Destroy` of its parent returned false yet spared the child, and a unique key
  and the value it came from could settle in different orders. Waiting serial records now apply first.
- Two parallel claims of one singleton in a playback were judged in the order their entities first appeared in it, not
  the order of the claims, so an earlier claim could be rejected for a later one.
- A serial `[Query]` body that threw after writing a `ref` column left that row unstamped and unindexed, and kept the
  buffers it replaced. The row in flight is now released before the exception leaves the run.
- A parallel run whose body threw dropped the index edits of the chunks that had finished, leaving the index stale for
  good. It now applies them and throws an `AggregateException` holding the fault and any index conflict.
- A `RowEdit` whose dispose refused a key change left the row under the new key, with its key map, presence bit and
  reverse index still on the old one. The row is now restored before the refusal throws.
- `Edit` of a managed component that owns a `BufferHandle` leaked the buffer it replaced.
- A `ref` query over a `[ComponentInstance]` closed generic whose type argument owns a buffer threw on every run.
- A recorded `ClearTargets` or `ClearSources` on a symmetric relation, followed by a `Relate` from the other end, lost the
  later edge.
- A destroy observer's `Retarget` off a target being released dropped the edge. It now relates to the new target; when
  the payload owns buffers it is a command failure, since the release has already freed them.
- A destroy observer's `CancelDestroy` of an entity that was not yet dying returned false, yet spared it when the cascade
  doomed it later. It now does nothing.
- Nested batches that destroyed a `Throw` source and then its target threw a spurious `TargetPolicyException`: a batch's
  close now holds its destroy back while another entity's destroy waits.
- In a walk, an exclusive `Relate` followed by a `Retarget` from the target it dropped, and a `PresenceMask` row key out
  of range, threw when the walk closed instead of at the call; a parallel body's out-of-range key threw at playback.
- `EntityWatch` polled real changes as `Unchanged` after `World.Reset`.
- Capture merged rows keyed by entities that no longer exist; it now leaves them out.
- An entity created after an `Extract` whose destroy observer wrote to a leaving entity could inherit that entity's index
  and stay invisible to queries.
- An `Extract` whose leave-behind hit an index conflict had already unparented some children; it now unparents them all,
  then throws before anything is removed.
- `CaptureImage.Compare` found no difference when children under an external parent were in a different order.
- Restoring a detached entity logged `Detached` without telling observers, and an entity detached only through an
  ancestor was placed as detached itself, so restoring its parent link reported a spurious reattach.
- A capture column over 2 GiB overflowed while being written or read.
- A restored row dropped for a key it cannot place no longer lists its other references in `RestoreResult.Deferred`.
- `Registry.Build` bound an `[Alias]` two types share silently to the first; it now throws.
- `Observers.Remove(default)` removed the first observer registered; it now throws.
- `ChangeWatch.Dispose` off the owner thread under `CheckThread` left a half-disposed watch; it now throws before
  changing anything.
- A negative `WorldOptions.WatchQueueCap` was accepted and made every collect mark `Everything`; it now throws.
- `WorldHarness.RunUntilQuiescent` timed out when an edge's payload changed every tick: a payload change is a value
  write, not a structural change.
- A `ScheduleBuilder.Add` whose `configure` threw left a half-configured system behind, and a retry was rejected.
- A playback, or the close of a walk or `EntityBatch`, stamped a component whose only value change was written under
  `Untracked()` when recorded enable flips on it cancelled out; flips that cancel now leave it unstamped.
- After a playback, entities with equal keys in an `[OrderedIndex]` came due in the order the playback folded them, not
  the order of the calls that wrote them; equal keys now come due in write order, as a unique index orders them.
- `World.Reset` called from an observer during a playback went ahead; it is refused there, as `Clear` is.
- Closing a walk or an `EntityBatch` threw a broken invariant before the failures it had collected, and skipped the
  reference check a playback runs; every close now checks, verifies and throws as a playback does.
- A playback, walk or batch stamped a component whose tracked writes left its value as it was when its only enable flip was
  written under `Untracked()`; a value write and an enable flip now each stamp only under a tracked record of their own
  kind, as immediate writes do.
- A serial `[Query]` `ref` term, `ColumnEdit` or `SparseEdit` whose row's indexed key was written through the world while it
  was open (`Set`, `Replace`) and then put back left the index on the world's write. A row whose type's indexes were
  refreshed while it was open is now reindexed when it is released, as a `ComponentEdit` already was.
- Edge links, unlinks and payload changes inside `Untracked()` raised `RelatedVersionOf`; they now leave it, as every other
  write there leaves its stamp.
- `Rows.Remove` and `Rows.Clear` through a handle to a destroyed entity whose index a live one reuses could record a
  removal against the live entity and mark it pending; they now do nothing.
- `Commands.Create<TBundle>` skipped the check that the world's registry holds every type in the bundle, and failed out of
  range instead; it now refuses such a bundle before recording anything, as `World.Create<TBundle>` does.
- A reparent that waited for its child let a later reparent onto the same parent apply first, reordering the parent's
  children. The parents a waiting reparent leaves and joins now wait with it.
- An exclusive `Relate`, or a `Retarget`, whose target was released before it applied was dropped whole, so the source kept
  the edges the write would have cleared; it now applies every step but the link to the released target.
- After a playback, the close of a walk or an `EntityBatch`, a unique or ordered index could give a shared key to another
  entity than the same calls made one by one: a key changed and changed back within one round kept its old place, a key
  changed in a round took the place of the round's last write to its value rather than of the write that changed it, and
  a reattach, reparent or rescue applied after a later key write moved the entry back to its own call.

### Changed

- A unique index orders the entities sharing a key, and an ordered index those with equal keys, by the call that last
  wrote the key. Detaching, reattaching, a pending destroy and its cancel keep an entity's place, where they used to
  re-enter it as the newest: a reattached or rescued entity no longer takes a `ReplaceExisting` key written while it was
  away, and under `KeepExisting` and `Throw` it takes the key back when its own write was earlier, a `Throw` conflict then
  naming it `Holder`. A key written while the entity is pending destroy counts at the write.
- Every end of an edge write that waits, and the owner of a row write that waits, records its later structural writes
  until that write applies, so they keep their order. Only one end used to wait.
- `Unrelate` and `Rows.Remove` answer counting the writes that wait, as the other recorded verbs do, rather than reading
  storage.
- An exclusive symmetric `Relate` drops both ends' old edges before it links, so observers hear both removals before the
  add; each end's outgoing edges go before the incoming mirrors of them, as `ClearTargets` and `ClearSources` on a
  symmetric relation now remove them too.
- A `SystemConfig` throws once its system's schedule is built or the system is added to one; configure a system in the
  call that adds it.
- `ChunkEnumerator` is `[MustDispose]`, so TECS0032 reports one that is neither disposed nor handed on.
- Generated `ref` queries release each written row through one runtime call; rebuild with the matching generator.
- TECS0019 counts a runtime type as reaching a world when a public method returns or hands out through `out` or `ref` a
  type that does, in place of a fixed list of handle types, and follows user-defined `++`, `--` and compound assignment
  operators as calls.
- `ICaptureBoundary.Include` and `IExternalRefTranslator.Translate` take a `WorldReader`, as their `[Effect(None)]` says.
- A restored detached entity lands attached and is detached by the partition pass once its parent link is back, as a
  detach would, so its `Detached` entry follows its `Added` entries.
- A capture image's key covers every trait but those that leave a value's bytes alone, so a trait added later changes the
  key instead of passing unchecked; every key the existing traits make is unchanged, so no image is refused for it.
- `Playback`, `Clear`, `Reset`, `Snapshot`, `Capture`, `Extract`, `Restore`, `Dispose` and `TrimExcess` refuse an unsettled
  world through one gate with one wording, and `Playback`, `Clear` and `Reset` declare `Effects.Settled`.
- `TrackedSpan.Edit` and `SparseTerm.Edit` write through the value a row's entity recorded, as generated `ref` terms do,
  rather than the stored one a recorded change would overwrite.
- A `ComponentEdit` of a sparse or recorded value stays valid across a structural change that leaves its storage in place;
  only a move of the storage it points into invalidates it.
- Generated query terms read and write through `Plumbing.Get`, `Find`, `Edit` and `FindEdit`, and release through `Owes` and
  `Release` with the `TermWrite<T>` the edit returned, so how a row's waiting changes are read, what a release compares and
  whether it is owed are decided in the runtime alone; rebuild with the matching generator.
- `SparseTerm.Edit` of an entity whose waiting changes remove the component returns an edit without a value, as a generated
  sparse term reads it, rather than an edit of the stored value the removal will drop.
- `Registry.Build` rejects an index on a component without a value and a registry over the sparse type limit, which the
  first world made from it used to reject.
- An `[Effect]` outside the runtime, generated code included, must equal what its body can reach (TECS0047), so a
  declaration cannot hide a move from TECS0019. Every runtime method whose body can reach an effect declares it, so
  `CachedQuery`'s runs, `SystemBase.Run`, the edit disposals and the kernel, executor, visitor and fault-sink seams now
  carry `[Effect]`, and TECS0019 reads a call to a query run by that declaration.

### Added

- `ChangeSet(World)` makes a set that belongs to its world from the start. A set made with `new()` joins a world only when
  a watch first collects into it, so a mark made by hand before then survived a `Clear` or `Reset`; one made for its world
  is emptied by either.

### Removed

- `Plumbing.Changed`, `Plumbing.StampIfChanged`, `Plumbing.StampOnly` and the three-argument sparse `Plumbing.Release`,
  which only generated code called.
- `Plumbing.Compares` and `Plumbing.Same`, which only generated code called.
- `Plumbing.Overlay`, `Plumbing.Overlaid`, `Plumbing.HasRow`, `Plumbing.Unstamped` and the slot-returning sparse
  `Plumbing.Find`, which only generated code called.

## [0.2.0] - 2026-11-27

### Changed

- A finalisation that would break a `Throw` relation spares the root that breaks it and reports it once; the world's other
  destroys go ahead. It used to leave the whole batch pending and throw on every later playback.
- Destroy observers read a frozen world while finalisation releases its plan: every structural write they make, destroys,
  cancels, reparents and edge and row adds and removes included, records and applies after the release, in the same
  playback, while a value write applies at once. Rescue a dying entity with `CancelDestroy` before finalisation.
- An observer that throws no longer stops a playback: every round and finalisation still runs, and its exception is thrown
  with any others once the playback has finished.
- A recorded edge or reparent whose target is dying or gone when it applies gets that target's policy, and a revival that
  would leave a live `Throw` source onto a dying target is refused.
- A serial `[Query]` body or `[Collect]` predicate may change structure: the change records, through any handle to the
  world, and applies when the outermost walk closes, before `RunX` returns. Rows and edges added or removed in a walk
  record too, so nothing moves while a walk is open, and a walk skips a later row its recorded changes, or an ancestor's
  recorded destroy or detach, take out of the query. A later row's value columns read the value a walk recorded for it.
  Events wait for the next playback. Commands a parallel body recorded never hold a walk back. When the body throws and
  applying what it recorded fails too, a kernel run throws both.
- A parallel body reads through a `WorldReader` parameter and may not take a `World` or `WorldEntity` (TECS0015).
- `[Effect]` flags are the runtime's own, computed by an analyzer on its build and required to match (TECS0047,
  TECS0048); consumer code is never annotated. Borrows are types: a `ref` return, a ref property or a `[Borrow]` ref
  struct. TECS0019 flags a borrow used after a runtime call that moves its storage, or after a call into code handed or
  holding a world handle, or through an interface or overridable member, whose implementation may hold one.
- A `ChangeSet` a watch has filled is empty after the world is cleared or reset, so a mark made by hand after either
  survives the next collect; enumerating one across either throws.
- `ComponentEdit.Value` and `RowEdit.Value` throw once their storage has moved; `Optional` reads do too under
  `WorldOptions.CheckBorrows`, which defaults to on when a module is built with `DEBUG`.
- `Changed<T>` on an inherited tag is rejected (TECS0020).
- A capture image's layout key holds physical layout only, never names, so a renamed type reads through `[Alias]`. Images
  written by 0.1 are refused.
- An observer registered after an event was queued no longer hears it, and removing one twice does nothing.
- `Extract` reports destroy observers' exceptions in `ExtractResult.ObserverFailures` instead of rethrowing them, so the
  image is not lost.
- A watch routes each input's `Hop` from an entity back from detached, pending destroy or a restore, since its changes
  while away reached no route.
- A `ChangeSet` last filled before a `Clear` or `Reset` is emptied first, and a collect asks its scope and routes only
  about entities that exist and are admitted.
- `Playback` throws while an `EntityBatch` is open; it used to land the batch before its dispose.
- A recorded destroy or cancel applies in record order with the batch's reparents and edges, through the same procedure
  as the immediate call, so the log records each destroy and spare as the immediate calls would instead of netting them
  over the playback. A recorded `CancelDestroy` returns whether reads see the entity dying, itself or through an
  ancestor.
- A `SetParent` that would close a cycle with a reparent still waiting throws at the call, recorded or not.
- A waiting `Retarget` counts the edge writes that wait when it checks for the edge.
- A unique-index conflict is settled by write order: a write recorded for later counts at its call, a parallel command at
  the playback that applies it. A playback used to hand the key to whichever write it happened to apply last.

### Added

- `WorldReader`, `EntityReader` and `RowsReader<TKey, TRow>`, reached through `World.Reader`, `WorldEntity.Reader`,
  `ChunkView.Reader` and `ChunkContext.Reader`. A reader's rows enumeration throws if the rows move under it.
- `ChangeWindow`, `ChangeSample.Window` and `ChangeTracking.Commit(CursorId, ChangeWindow)`.
- `Effects.MovesEntities`, `Effects.MovesRowBlocks` and `[Borrow]`.
- `WorldOptions.VerifyInvariants` and `WorldOptions.CheckBorrows`.
- `ExtractResult.ObserverFailures`.

### Removed

- `ChangeTracking.Commit(CursorId, ulong)`, `Effects.MovesRows` and `Effects.Borrows`.
- `[Structural]`, `ChunkView.World` and `ChunkContext.World`, and the analyzers built on consumer effects: TECS0017,
  TECS0038, TECS0043 and TECS0045.
- The two-argument `ComponentModule` constructor, `ChunkContext(World, int, int)`, `UpCache<T>(World)` and
  `Plumbing.ParentTerm<T>(World, Entity)`, which only generated code called: code generated by 0.1 must be regenerated.

### Fixed

- Resetting to a snapshot after resetting to an older one corrupted the world.
- A recorded edge or reparent onto a dying `Throw` target, or a cancel that revived a `Throw` source, wedged every later
  finalising playback.
- A rows enumeration from a parallel query body raced on the block's iteration count.
- A rows enumeration or row edit left open across a `Reset`, or the entity's release, unbalanced the block's counts, so a
  later enumeration's removals skipped rows; an edit whose rows the reset dropped wrote where nothing read.
- A watch whose scope read a component threw on every collect after its entity was destroyed, and dead or reissued
  handles kept stale marks after an overflow, a clear or a reset.
- A cursor committing a window from before a reset skipped the writes after it.
- A cancelled create dropped a `DestroySource` cascade onto it; a symmetric `DestroySource` relation left its mirror source
  alive; a source released in an earlier wave than its target made finalisation throw.
- A detach recorded through `Commands` left later reparents unpartitioned, and a recorded detach and reattach logged moves
  that never happened.
- `Changed<T>` on an inherited tag matched every inheriting row on every run.
- A re-enabled tracked component did not sample as added.
- A recorded retarget off a placeholder was dropped; a singleton claim lost to a rival its requirement rejected.
- `Extract` with a throwing destroy observer cut off the children it left behind, and a child a destroy observer parented
  under the subset was cut off without being unparented.
- `CachedQuery.Count()` counted rows a walk's recorded changes skip.
- A placeholder key in a recorded row removal was never resolved, and a recorded edge or row whose apply failed leaked
  the buffers its value held.
- `Unrelate`, `ClearTargets` and `ClearSources` with a dead handle could leave another entity's later changes waiting;
  they now do nothing, as outside a walk, and `Retarget` throws.
- Closing an `EntityBatch` reported only its first failure.
- Reading an image with a parent cycle restored part of it before throwing.
- TECS0019 missed edits, view properties and rows borrows held across a row move, and `SetParent`, `ClearParent`,
  `CancelDestroy` and the `Rows` writes declared no move.
- A value written in place, by `Set` or an edit, over a `Set` recorded inside `Untracked()` was never stamped.
- Removing an indexed component and detaching or reattaching its entity in one playback left the old unique key indexed,
  even after the entity was released.
- A recorded `CancelDestroy` after a recorded `SetParent` or `ClearParent` judged the entity by its old parent.
- An `EntityBatch` that an exception left open kept every later walk from applying, and neither `Reset` nor `Clear`
  recovered the world.
- A playback stamped a component that only an untracked write had changed, when a later tracked write repeated the
  value.
- A recorded `Relate` judged liveness by the settled world, so it refused a `Throw` edge whose end a `CancelDestroy`
  recorded earlier had already spared.

## [0.1.1] - 2026-11-23

### Fixed

- A schedule with an observer allocated a string on every run of each of its sets under native AOT, which builds a
  type's name afresh on each read; it reads the name only when the observer fails to run the set.

## [0.1.0] - 2026-11-23

### Added

- `Tralys.Ecs`: worlds, archetype storage, components, tags, relations, hierarchy, keyed rows, owned buffers,
  indexes, commands, observers, change tracking, capture and restore, with the source generator and analyzers.
- `Tralys.Ecs.Scheduling`: systems in sets, run conditions, cadences, fault quarantine, playback points and schedule
  observers.
- `Tralys.Ecs.Executor.Pool`: `WorkerPool`, dedicated worker threads for parallel queries.
- `Tralys.Ecs.Testing`: `WorldHarness`, `WorldDiff`, `AllocationAssert` and `ShuffledExecutor`.
