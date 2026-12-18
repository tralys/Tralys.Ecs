namespace Tralys.Ecs;

/// <summary>Declares a system set. A set a schedule lists runs its systems together, in its place in the schedule; any other set only groups
/// systems for ordering. A set may sit in another through <see cref="InSetAttribute{TSet}"/>, and its members are then members of
/// both.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SystemSetAttribute : Attribute;

/// <summary>Puts the system, or the set, in the <see cref="SystemSetAttribute"/> set <typeparamref name="TSet"/>.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class InSetAttribute<TSet> : Attribute
    where TSet : class;

/// <summary>Runs the system, or every member of the set, after <typeparamref name="T"/>: a system, or a <see cref="SystemSetAttribute"/>
/// set, meaning each of its members that is not a member of what declares the edge. A schedule build fails when it holds neither, or
/// when its set order runs the two the other way.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class AfterAttribute<T> : Attribute
    where T : class;

/// <summary>Runs the system, or every member of the set, before <typeparamref name="T"/>: a system, or a <see cref="SystemSetAttribute"/>
/// set, meaning each of its members that is not a member of what declares the edge. A schedule build fails when it holds neither, or
/// when its set order runs the two the other way.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class BeforeAttribute<T> : Attribute
    where T : class;

/// <summary>Where a set's attributes place it, as the module of its assembly publishes it: the set its
/// <see cref="InSetAttribute{TSet}"/> puts it in, and the edges its <see cref="AfterAttribute{T}"/> and
/// <see cref="BeforeAttribute{T}"/> attributes declare for every member.</summary>
public sealed class SetOrder
{
    /// <summary>The order of <paramref name="set"/>: in <paramref name="parent"/>, or in no set, after each system or set of
    /// <paramref name="after"/> and before each of <paramref name="before"/>.</summary>
    public SetOrder(Type set, Type? parent, Type[] after, Type[] before)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(before);
        Set = set;
        Parent = parent;
        After = after;
        Before = before;
    }

    /// <summary>The <see cref="SystemSetAttribute"/> type.</summary>
    public Type Set { get; }

    /// <summary>The set holding this one, or null.</summary>
    public Type? Parent { get; }

    /// <summary>The systems and sets every member of the set runs after.</summary>
    public IReadOnlyList<Type> After { get; }

    /// <summary>The systems and sets every member of the set runs before.</summary>
    public IReadOnlyList<Type> Before { get; }
}

/// <summary>Where a system's attributes place it in a schedule: its own set, and the systems and sets it runs after and before. The sets
/// holding its own, and their edges, come from the modules of a world's registry. A schedule builder starts from it and may configure
/// another set.</summary>
public sealed class SystemOrder
{
    /// <summary>No set and no edges.</summary>
    public static SystemOrder None { get; } = new(null);

    /// <summary>An order in <paramref name="set"/>, or in no set, with no edges.</summary>
    public SystemOrder(Type? set)
        : this(set, [], []) { }

    /// <summary>An order in <paramref name="set"/>, or in no set, after each system or set of <paramref name="after"/> and before each
    /// of <paramref name="before"/>.</summary>
    public SystemOrder(Type? set, Type[] after, Type[] before)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(before);
        Set = set;
        After = after;
        Before = before;
    }

    /// <summary>The <see cref="SystemSetAttribute"/> type the system is in, or null.</summary>
    public Type? Set { get; }

    /// <summary>The systems and sets the system runs after, as its <see cref="AfterAttribute{T}"/> attributes name them.</summary>
    public IReadOnlyList<Type> After { get; }

    /// <summary>The systems and sets the system runs before, as its <see cref="BeforeAttribute{T}"/> attributes name them.</summary>
    public IReadOnlyList<Type> Before { get; }
}
