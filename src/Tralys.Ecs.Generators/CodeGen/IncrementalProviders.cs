using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.CodeGen;

static class IncrementalProviders
{
    public static IncrementalValuesProvider<T> WhereNotNull<T>(
        this IncrementalValuesProvider<T?> source
    )
        where T : class =>
        source.SelectMany(
            static (item, _) => item is null ? ImmutableArray<T>.Empty : ImmutableArray.Create(item)
        );

    /// <summary>Pairs each model with the hint name of the file it emits, or null when it emits none; <paramref name="nameOf"/> is null for
    /// a model that emits none.</summary>
    public static IncrementalValuesProvider<(T Model, string? Hint)> WithHints<T>(
        this IncrementalValuesProvider<T> models,
        Func<T, string?> nameOf
    ) => models.WithHints(models.Collect().Select((all, _) => Hints(all, nameOf)), nameOf);

    public static IncrementalValuesProvider<(T Model, string? Hint)> WithHints<T>(
        this IncrementalValuesProvider<T> models,
        IncrementalValueProvider<HintNames> hints,
        Func<T, string?> nameOf
    ) =>
        models
            .Combine(hints)
            .Select(
                (pair, _) =>
                    (pair.Left, nameOf(pair.Left) is { } name ? pair.Right.For(name) : null)
            );

    public static HintNames Hints<T>(IEnumerable<T> models, Func<T, string?> nameOf) =>
        HintNames.Of(models.Select(nameOf).OfType<string>());
}
