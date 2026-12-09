namespace Tralys.Ecs.Generated;

/// <summary>Declares a runtime member's <see cref="Effects"/>. On a public method the analyzer checks it equals what the body can reach;
/// on a hidden method or a field it is a primitive, the effect of calling the method or writing the field; on an interface, abstract or
/// function-pointer member it bounds what any implementation may do.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Field, Inherited = false)]
public sealed class EffectAttribute(Effects effects) : Attribute
{
    /// <summary>The member's effects, combined as flags.</summary>
    public Effects Effects { get; } = effects;
}

/// <summary>Marks a type whose instances point into world storage, so the analyzer treats a local holding one as a borrow that a later
/// move of that storage invalidates.</summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class BorrowAttribute : Attribute
{
    /// <summary>Whether instances are made only inside a walk, where nothing moves, so one is never stale.</summary>
    public bool WalkOnly { get; init; }
}
