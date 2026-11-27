using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

/// <summary>A scoped <c>ref</c> to one component. Disposing it stamps the row and moves its index entries only if the value changed; a
/// managed component, whose inner mutations a shallow compare cannot see, counts as changed on every dispose.</summary>
[MustDispose("its change stamp and index update are lost")]
[Borrow]
public ref struct ComponentEdit<T>
    where T : struct, IMutableComponent
{
    World? world;
    StoredSlot<T> slot;
    readonly T original;
    readonly SparseStorage? sparse;
    readonly int structural;
    readonly int sparseMoves;
    readonly PayloadStore? payloads;
    readonly int payloadResets;

    internal ComponentEdit(
        World world,
        ref T value,
        scoped in ValueLocation location,
        Entity entity
    )
    {
        this.world = world;
        slot = new StoredSlot<T>(
            world,
            entity,
            ComponentType<T>.Index,
            ref value,
            in location,
            watchesRefreshes: true
        );
        original = WriteScope.Before<T, StoredSlot<T>>(ref slot, 0);
        structural = world.structuralCount;
        sparse = location.Sparse;
        sparseMoves = location.Sparse?.Moves ?? 0;
        if (location.Kind == LocationKind.Overlay)
        {
            payloads = world.stage.Payloads<T>(ComponentType<T>.Index);
            payloadResets = payloads.Resets;
        }
    }

    /// <summary>The component by <c>ref</c>; writes land at once.</summary>
    /// <exception cref="InvalidOperationException">The edit has no value, or a structural change ran since it was opened.</exception>
    public readonly ref T Value
    {
        get
        {
            ref var value = ref slot.At(0);
            if (Unsafe.IsNullRef(ref value))
                Optional<T>.ThrowEmpty();
            CheckMoves();
            return ref value;
        }
    }

    readonly void CheckMoves()
    {
        if (
            world is not null
            && (
                world.structuralCount != structural
                || (sparse is not null && sparse.Moves != sparseMoves)
                || (payloads is not null && payloads.Resets != payloadResets)
            )
        )
            throw new InvalidOperationException(
                "A structural change ran while this edit was open, so its ref may point at another entity's row."
            );
    }

    /// <summary>False for an edit of a component the entity lacks or holds disabled, from <c>FindEdit</c>, or for <c>default</c>.</summary>
    public readonly bool HasValue => !Unsafe.IsNullRef(ref slot.At(0));

    /// <summary>Stamps the row, unless an untracked scope is open now, and moves its index entries if the value changed; a second dispose
    /// does nothing.</summary>
    /// <exception cref="InvalidOperationException">A structural change ran while the edit was open, or the new value collides in a
    /// unique index.</exception>
    [Effect(Effects.Mutates)]
    public void Dispose()
    {
        if (world is null)
            return;
        CheckMoves();
        var target = world;
        world = null;
        WriteScope.Release(ref slot, 0, in original);
        if (slot.Indexed)
            target.ThrowIndexConflicts();
    }
}
