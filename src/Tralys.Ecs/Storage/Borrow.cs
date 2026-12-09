using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

/// <summary>An optional query term: <see cref="HasValue"/> is false when the entity lacks the component or has it disabled.</summary>
[Borrow]
public readonly ref struct Optional<T>
    where T : struct, IDeclared
{
    readonly ref readonly T value;
    readonly BorrowCheck check;

    internal Optional(ref readonly T value) => this.value = ref value;

    internal Optional(ref readonly T value, BorrowCheck check)
    {
        this.value = ref value;
        this.check = check;
    }

    /// <summary>Whether the term has a value.</summary>
    public bool HasValue => !Unsafe.IsNullRef(in value);

    /// <summary>The value by <c>ref readonly</c>.</summary>
    /// <exception cref="InvalidOperationException"><see cref="HasValue"/> is false, or, with <see cref="WorldOptions.CheckBorrows"/>, the
    /// storage the value lives in moved since it was found.</exception>
    public ref readonly T Value
    {
        get
        {
            if (Unsafe.IsNullRef(in value))
                ThrowEmpty();
            check.Verify();
            return ref value;
        }
    }

    /// <summary>A copy of the value, or <c>default</c> when there is none.</summary>
    /// <exception cref="InvalidOperationException">With <see cref="WorldOptions.CheckBorrows"/>, the storage the value lives in moved
    /// since it was found.</exception>
    public T GetValueOrDefault()
    {
        if (!HasValue)
            return default;
        check.Verify();
        return value;
    }

    internal static void ThrowEmpty() =>
        throw new InvalidOperationException($"The optional {typeof(T).Name} has no value.");
}

internal interface IMoveCount
{
    int MoveCount { get; }
}

internal readonly struct BorrowCheck
{
    readonly IMoveCount? storage;
    readonly int moves;

    BorrowCheck(IMoveCount storage)
    {
        this.storage = storage;
        moves = storage.MoveCount;
    }

    public static BorrowCheck Of(IMoveCount? storage) => storage is null ? default : new(storage);

    public bool Moved => storage is not null && storage.MoveCount != moves;

    public void Verify()
    {
        if (Moved)
            throw new InvalidOperationException(
                "The storage this optional points into moved since it was found, so it may read another entity or row; find it again."
            );
    }
}

/// <summary>A writable optional query term. Generated queries stamp the row on release only if the value changed.</summary>
[Borrow(WalkOnly = true)]
public readonly ref struct OptionalRef<T>
    where T : struct, IMutableComponent
{
    readonly ref T value;

    internal OptionalRef(ref T value) => this.value = ref value;

    /// <summary>Whether the term has a value.</summary>
    public bool HasValue => !Unsafe.IsNullRef(ref value);

    /// <summary>The value by <c>ref</c>; throws <see cref="InvalidOperationException"/> when <see cref="HasValue"/> is false.</summary>
    public ref T Value
    {
        get
        {
            if (Unsafe.IsNullRef(ref value))
                Optional<T>.ThrowEmpty();
            return ref value;
        }
    }
}
