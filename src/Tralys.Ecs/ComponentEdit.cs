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
    ComponentSlot<T> slot;
    readonly T original;
    readonly BorrowCheck moves;
    readonly ulong epoch;

    internal ComponentEdit(
        World world,
        ref T value,
        scoped in ValueLocation location,
        Entity entity
    )
    {
        this.world = world;
        var type = ComponentType<T>.Index;
        slot = new ComponentSlot<T>(
            world,
            entity,
            type,
            ref value,
            in location,
            refreshes: world.RefreshMark(type)
        );
        original = WriteScope.Before<T, ComponentSlot<T>>(ref slot, 0);
        moves = BorrowCheck.Of(world.MovesOf<T>(in location, type));
        epoch = world.changes.Epoch;
    }

    /// <summary>The component by <c>ref</c>; writes land at once.</summary>
    /// <exception cref="InvalidOperationException">The edit has no value, or a structural change ran since it was opened.</exception>
    public readonly ref T Value
    {
        get
        {
            ref var value = ref slot.Value;
            if (Unsafe.IsNullRef(ref value))
                Optional<T>.ThrowEmpty();
            CheckMoves();
            return ref value;
        }
    }

    readonly void CheckMoves()
    {
        if (world is not null && moves.Moved)
            ThrowMoved();
    }

    static void ThrowMoved() =>
        throw new InvalidOperationException(
            "A structural change ran while this edit was open, so its ref may point at another entity's row."
        );

    /// <summary>False for an edit of a component the entity lacks or holds disabled, from <c>FindEdit</c>, or for <c>default</c>.</summary>
    public readonly bool HasValue => !Unsafe.IsNullRef(ref slot.Value);

    /// <summary>Stamps the row, unless an untracked scope is open now, and moves its index entries if the value changed, finding the
    /// entity's value afresh if a structural change ran while the edit was open; a second dispose does nothing.</summary>
    /// <exception cref="InvalidOperationException">A structural change ran while the edit was open, thrown once the entity's value is
    /// stamped and reindexed, or the new value collides in a unique index.</exception>
    [Effect(Effects.Mutates)]
    public void Dispose()
    {
        if (world is null)
            return;
        var target = world;
        world = null;
        var moved = moves.Moved;
        // A clear, reset or dispose since the edit opened dropped its write along with the rest of the world.
        if (moved)
        {
            var kept = slot.Compares && target.changes.Epoch == epoch;
            slot = kept ? slot.Relocated() : default;
            if (kept && !HasValue)
                target.FreeReplacedByEdit(slot.Entity, in original);
        }
        if (HasValue)
        {
            WriteScope.Release(ref slot, 0, in original);
            if (slot.Indexed)
                target.ThrowIndexFailures();
        }
        if (moved)
            ThrowMoved();
    }
}
