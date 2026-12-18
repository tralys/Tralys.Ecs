using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

/// <summary>The descriptors and system sets one assembly declares; the generator emits one per assembly.</summary>
public sealed class ComponentModule(
    string assembly,
    ComponentDescriptor[] descriptors,
    SetOrder[] sets,
    bool optimized
)
{
    /// <summary>The name of the declaring assembly.</summary>
    public string Assembly { get; } = assembly;

    /// <summary>The descriptors the assembly declares.</summary>
    public IReadOnlyList<ComponentDescriptor> Descriptors { get; } = descriptors;

    /// <summary>The <see cref="SystemSetAttribute"/> sets the assembly declares, each with the set holding it and its edges.</summary>
    public IReadOnlyList<SetOrder> Sets { get; } = sets;

    /// <summary>Whether the declaring assembly was compiled without the <c>DEBUG</c> symbol; a registry with a module compiled with it turns
    /// <see cref="WorldOptions.CheckBorrows"/> on by default.</summary>
    public bool Optimized { get; } = optimized;
}

/// <summary>An immutable set of component modules. Dense indices are process-wide, so worlds from different registries agree on them.</summary>
public sealed class Registry
{
    static readonly Lock bindGate = new();
    static int nextIndex;

    readonly ComponentDescriptor?[] byIndex;
    readonly ComponentDescriptor[] sorted;
    readonly Dictionary<string, ComponentDescriptor> byName;
    readonly Dictionary<string, ComponentDescriptor> byAlias;
    readonly Dictionary<Type, SetOrder> sets;

    Registry(
        ComponentDescriptor?[] byIndex,
        ComponentDescriptor[] sorted,
        Dictionary<string, ComponentDescriptor> byAlias,
        Dictionary<Type, SetOrder> sets,
        bool optimized
    )
    {
        this.byIndex = byIndex;
        this.sorted = sorted;
        this.byAlias = byAlias;
        this.sets = sets;
        byName = sorted.ToDictionary(d => d.Name, StringComparer.Ordinal);
        Optimized = optimized;
        Layout = new RegistryLayout(this);
    }

    /// <summary>A registry of every descriptor in <paramref name="modules"/>, counting a repeated descriptor once; throws <see cref="InvalidOperationException"/> for a type name two modules declare, an alias two types take or that names another type, a system set two modules describe, or a missing required type, <see cref="NotSupportedException"/> for a sparse enableable type, an indexed tag, or more than 65535 sparse types.</summary>
    public static Registry Build(params ReadOnlySpan<ComponentModule> modules)
    {
        var seen = new HashSet<ComponentDescriptor>(ReferenceEqualityComparer.Instance);
        var byName = new Dictionary<string, ComponentDescriptor>(StringComparer.Ordinal);
        var sets = new Dictionary<Type, SetOrder>();
        var optimized = true;
        foreach (var module in modules)
        {
            optimized &= module.Optimized;
            foreach (var set in module.Sets)
            {
                if (!sets.TryAdd(set.Set, set) && sets[set.Set] != set)
                    throw new InvalidOperationException($"{set.Set} is described by two modules.");
            }
            foreach (var descriptor in module.Descriptors)
            {
                if (!seen.Add(descriptor))
                    continue;
                if (!byName.TryAdd(descriptor.Name, descriptor))
                    throw new InvalidOperationException(
                        $"{descriptor.Name} is declared by two modules."
                    );
                Validate(descriptor);
            }
        }

        var byAlias = Aliases(byName);
        var sorted = byName.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
        var max = -1;
        lock (bindGate)
        {
            foreach (var descriptor in sorted)
            {
                var index = Bind(descriptor);
                descriptor.Index = index;
                max = Math.Max(max, index);
            }
        }

        var byIndex = new ComponentDescriptor?[max + 1];
        foreach (var descriptor in sorted)
            byIndex[descriptor.Index] = descriptor;

        foreach (var descriptor in sorted)
        {
            var required = descriptor.RequiresNames;
            var resolved = new int[required.Length];
            for (var i = 0; i < required.Length; i++)
            {
                if (!byName.TryGetValue(required[i], out var target))
                    throw new InvalidOperationException(
                        $"{descriptor.Name} requires {required[i]}, which no module in this registry declares."
                    );
                resolved[i] = target.Index;
            }
            descriptor.requires = resolved;
        }

        return new Registry(byIndex, sorted, byAlias, sets, optimized);
    }

    // A capture image finds a type by its name or an alias, so each must name one type.
    static Dictionary<string, ComponentDescriptor> Aliases(
        Dictionary<string, ComponentDescriptor> byName
    )
    {
        var aliases = new Dictionary<string, ComponentDescriptor>(StringComparer.Ordinal);
        foreach (var descriptor in byName.Values)
        {
            foreach (var alias in descriptor.Aliases)
            {
                if (byName.TryGetValue(alias, out var named) && named != descriptor)
                    throw new InvalidOperationException(
                        $"{descriptor.Name} takes the alias {alias}, which names another type."
                    );
                if (!aliases.TryAdd(alias, descriptor) && aliases[alias] != descriptor)
                    throw new InvalidOperationException(
                        $"{descriptor.Name} and {aliases[alias].Name} both take the alias {alias}."
                    );
            }
        }
        return aliases;
    }

    static unsafe int Bind(ComponentDescriptor descriptor)
    {
        var existing = descriptor.Ops.GetIndex();
        if (existing >= 0)
            return existing;
        var index = nextIndex++;
        descriptor.Ops.Bind(index);
        return index;
    }

    static void Validate(ComponentDescriptor descriptor)
    {
        if (descriptor.IsSparse && descriptor.IsEnableable)
            throw new NotSupportedException(
                $"{descriptor.Name}: sparse components and tags carry no enable bits."
            );
    }

    internal int IndexBound => byIndex.Length;

    internal bool Optimized { get; }

    /// <summary>Every descriptor, in ordinal name order.</summary>
    public ReadOnlySpan<ComponentDescriptor> Descriptors => sorted;

    /// <summary>Whether dense index <paramref name="index"/> names a type in this registry.</summary>
    public bool Contains(int index) => At(index) is not null;

    /// <summary>The descriptor at dense index <paramref name="index"/>; throws <see cref="ArgumentOutOfRangeException"/> when it is not in this registry.</summary>
    public ComponentDescriptor this[int index] =>
        At(index)
        ?? throw new ArgumentOutOfRangeException(
            nameof(index),
            $"Dense index {index} is not in this registry."
        );

    ComponentDescriptor? At(int index) =>
        (uint)index < (uint)byIndex.Length ? byIndex[index] : null;

    /// <summary>The descriptor named <paramref name="name"/>, or null.</summary>
    public ComponentDescriptor? FindByName(string name) => byName.GetValueOrDefault(name);

    internal ComponentDescriptor? FindByNameOrAlias(string name) =>
        byName.GetValueOrDefault(name) ?? byAlias.GetValueOrDefault(name);

    /// <summary>The order the module declaring the <see cref="SystemSetAttribute"/> set <paramref name="set"/> publishes for it, or null
    /// when no module in this registry declares it.</summary>
    public SetOrder? FindSet(Type set) => sets.GetValueOrDefault(set);

    internal RegistryLayout Layout { get; }
    QueryShape?[] shapes = [];
    readonly Lock shapeGate = new();
    BundleInfo?[] bundles = [];
    readonly Lock bundleGate = new();

    internal BundleInfo BundleOf<TBundle>()
        where TBundle : struct, IBundle
    {
        var id = BundleSlot<TBundle>.Id;
        var known = Volatile.Read(ref bundles);
        return id < known.Length && known[id] is { } info ? info : AddBundle<TBundle>(id);
    }

    BundleInfo AddBundle<TBundle>(int id)
        where TBundle : struct, IBundle
    {
        var info = BundleInfo.Of<TBundle>(this);
        lock (bundleGate)
        {
            var current = bundles;
            if (id < current.Length && current[id] is { } raced)
                return raced;
            if (id >= current.Length)
                Array.Resize(ref current, Math.Max(id + 1, current.Length * 2));
            current[id] = info;
            Volatile.Write(ref bundles, current);
            return info;
        }
    }

    internal QueryShape ShapeOf(QueryDesc desc)
    {
        lock (shapeGate)
        {
            if (desc.Id >= shapes.Length)
                Array.Resize(ref shapes, Math.Max(desc.Id + 1, shapes.Length * 2));
            return shapes[desc.Id] ??= new QueryShape(this, desc);
        }
    }

    /// <summary>The descriptor of <typeparamref name="T"/>; throws <see cref="InvalidOperationException"/> when it is not in this registry.</summary>
    public ComponentDescriptor Get<T>()
        where T : struct => this[IndexOf<T>()];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int IndexOf<T>()
        where T : struct
    {
        var index = ComponentType<T>.Index;
        if ((uint)index >= (uint)byIndex.Length || byIndex[index] is null)
            ThrowUnregistered<T>();
        return index;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ThrowUnregistered<T>() =>
        throw new InvalidOperationException(
            $"{typeof(T).Name} is not in this world's registry; pass its assembly's module to Registry.Build."
        );
}
