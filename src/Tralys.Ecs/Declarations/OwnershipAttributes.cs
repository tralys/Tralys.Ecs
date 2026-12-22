namespace Tralys.Ecs;

/// <summary>Makes the declaring type the one writer of the component, tag, rows or relation type <typeparamref name="T"/> in its
/// compilation, and every other type there and in any assembly that references it a reader. <see cref="Entity"/> as
/// <typeparamref name="T"/> owns the writes that name no type: untyped destroys, revivals and reparents, detaches, untyped writes, clears,
/// resets and restores.</summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct,
    AllowMultiple = true,
    Inherited = false
)]
public sealed class OwnsAttribute<T> : Attribute
    where T : struct;

/// <summary>Names the assemblies that may own this assembly's components, tags, rows and relation types, or, on one of them, that type
/// alone, overriding its assembly's list; any other assembly only reads it, and a named one writes it only through its own owner of
/// it. A list that reaches a generic type covers its closed instances wherever they are declared; without one, each belongs to the
/// assembly that declares it with <see cref="ComponentInstanceAttribute{T}"/>.</summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Struct, Inherited = false)]
public sealed class ComponentAuthorityAttribute(params string[] assemblies) : Attribute
{
    /// <summary>The simple names of the assemblies that may declare an owner.</summary>
    public string[] Assemblies { get; } = assemblies;
}

/// <summary>Marks a member that writes component, row or edge storage on its callers' behalf: each call is checked as a write of the type
/// it names, else of the one each of its declared-type parameters names, else of what its bundle type parameters hold, else of the one
/// each declared-type parameter of its type or an enclosing type names, or, naming none, of whatever the entity or world holds. Inside
/// it, a write of those types is the caller's, so a generic wrapper is checked where it is closed over a concrete type. On a sealed
/// class, each construction is checked as a write of what it names, and its instance members write on that construction's behalf. A
/// generic struct that holds a writable handle of its type parameter needs no mark: its construction, and a field that holds it, is
/// checked as a write of what it is closed over. A mark no call or construction reaches is refused: on an override, an interface
/// implementation, a virtual member, an operator, a member the language calls implicitly, a lambda, a struct, an unsealed or static
/// class, or a class handed to a <c>new()</c> constraint.</summary>
[AttributeUsage(
    AttributeTargets.Method
        | AttributeTargets.Property
        | AttributeTargets.Class
        | AttributeTargets.Struct,
    Inherited = false
)]
public sealed class WritesAttribute : Attribute
{
    /// <summary>A member whose written type comes from its type parameters, or that writes whatever the entity or world holds.</summary>
    public WritesAttribute() { }

    /// <summary>A member that writes <paramref name="component"/>.</summary>
    public WritesAttribute(Type component) => Component = component;

    /// <summary>The component, tag, rows or relation type written, when the member's type parameters do not name it.</summary>
    public Type? Component { get; }

    /// <summary>The member ends or revives the entity that stores the type it names: checked as a write of that type where an owner
    /// holds it or the caller's assembly declares it, and otherwise of <see cref="Entity"/>, since there a type nobody owns protects no
    /// body.</summary>
    public bool Lifetime { get; set; }
}
