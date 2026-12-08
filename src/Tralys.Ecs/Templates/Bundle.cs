namespace Tralys.Ecs;

/// <summary>Implemented by the generator on <see cref="BundleAttribute"/> structs.</summary>
public interface IBundle
{
    /// <summary>Adds the type of each of the bundle's fields to <paramref name="shape"/>.</summary>
    [Effect(Effects.None)]
    static abstract void Describe(ref BundleShape shape);

    /// <summary>Hands each non-tag field's value to <paramref name="writer"/>.</summary>
    [Effect(Effects.None)]
    void Write(ref BundleWriter writer);
}

internal static class BundleSlot<TBundle>
    where TBundle : struct, IBundle
{
    public static readonly int Id = BundleIds.Next();
}

internal static class BundleIds
{
    static int next;

    public static int Next() => Interlocked.Increment(ref next) - 1;
}

// Fixed per registry and built without touching a world, so parallel bodies may read it.
internal sealed class BundleInfo
{
    public readonly int Id;
    public readonly int[] SignatureTypes;
    public readonly int[] Tags;
    public readonly int[] SparseTags;
    public readonly int[] Singletons;
    public readonly int[] IndexedTypes;

    BundleInfo(int id, List<int> types, RegistryLayout layout)
    {
        Id = id;
        SignatureTypes =
        [
            .. types.Where(t =>
                layout.Class[t] is StorageClass.Column or StorageClass.SignatureTag
            ),
        ];
        SparseTags = [.. types.Where(t => layout.Class[t] == StorageClass.SparseTag)];
        Tags =
        [
            .. SignatureTypes.Where(t => layout.Class[t] == StorageClass.SignatureTag),
            .. SparseTags,
        ];
        Singletons = [.. types.Where(t => layout.SingletonSlot[t] >= 0)];
        IndexedTypes = [.. types.Where(t => layout.IndexBase[t] >= 0)];
    }

    public static BundleInfo Of<TBundle>(Registry registry)
        where TBundle : struct, IBundle
    {
        var types = new List<int>();
        var shape = new BundleShape(types);
        TBundle.Describe(ref shape);
        var seen = new HashSet<int>();
        foreach (var type in types)
        {
            if (!registry.Contains(type))
                throw new InvalidOperationException(
                    $"Bundle {typeof(TBundle).Name} holds a type outside this world's registry."
                );
            if (!seen.Add(type))
                throw new InvalidOperationException(
                    $"Bundle {typeof(TBundle).Name} holds {registry[type].Name} twice."
                );
            foreach (var required in registry[type].Requires)
            {
                if (!types.Contains(required))
                    throw new InvalidOperationException(
                        $"Bundle {typeof(TBundle).Name}: {registry[type].Name} requires {registry[required].Name}."
                    );
            }
        }
        return new BundleInfo(BundleSlot<TBundle>.Id, types, registry.Layout);
    }
}
