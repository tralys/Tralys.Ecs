namespace Tralys.Ecs;

/// <summary>A query body run once per matched chunk. A parallel run, such as <see cref="CachedQuery.RunParallel{TKernel}"/> or
/// <see cref="CachedQuery.RunParallelFor{TKernel}"/>, hands each chunk its own copy of the caller's kernel and never writes one back, so
/// a kernel keeps no per-run state there.</summary>
public interface IChunkKernel
{
    /// <summary>Called once per matched chunk with a view of it.</summary>
    [Effect(
        Effects.Structural
            | Effects.MovesEntities
            | Effects.Mutates
            | Effects.OwnerThread
            | Effects.MovesRowBlocks
    )]
    void Execute(ref ChunkView chunk);
}

/// <summary>A query body that folds rows into a per-chunk partial; partials are combined in chunk order, so the result does not depend on how
/// chunks were spread across workers.</summary>
public interface IReducingKernel<TAccumulator>
    where TAccumulator : struct, IReduction<TAccumulator>
{
    /// <summary>Called once per matched chunk; folds its visited rows into <paramref name="partial"/>, which starts as <see cref="IReduction{TSelf}.Identity"/>.</summary>
    [Effect(
        Effects.Structural
            | Effects.MovesEntities
            | Effects.Mutates
            | Effects.OwnerThread
            | Effects.MovesRowBlocks
    )]
    void Execute(ref ChunkView chunk, ref TAccumulator partial);
}

/// <summary>An accumulator a query can reduce into.</summary>
public interface IReduction<TSelf>
    where TSelf : struct, IReduction<TSelf>
{
    /// <summary>The value that combining leaves unchanged; every partial starts from it.</summary>
    static abstract TSelf Identity
    {
        [Effect(Effects.None)]
        get;
    }

    /// <summary>Combines two partials, <paramref name="left"/> earlier in chunk order; it must be associative.</summary>
    [Effect(Effects.None)]
    static abstract TSelf Combine(in TSelf left, in TSelf right);
}

/// <summary>The act half of a collect-then-act run, called once per collected entity that is still eligible.</summary>
public interface IEntityAction
{
    /// <summary>Called for one collected entity that is still eligible, once the collect's walk has closed; structural changes apply at
    /// once, or record when the collect runs inside another walk.</summary>
    [Effect(
        Effects.Structural
            | Effects.MovesEntities
            | Effects.Mutates
            | Effects.OwnerThread
            | Effects.MovesRowBlocks
    )]
    void Act(Entity entity);
}
