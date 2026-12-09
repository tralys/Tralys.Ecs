using Microsoft.CodeAnalysis;
using Flag = Tralys.Ecs.Generated.Effects;

namespace Tralys.Ecs.Generators;

static class Effects
{
    public const int None = (int)Flag.None;
    public const int Structural = (int)Flag.Structural;
    public const int MovesEntities = (int)Flag.MovesEntities;
    public const int Mutates = (int)Flag.Mutates;
    public const int Settled = (int)Flag.Settled;
    public const int OwnerThread = (int)Flag.OwnerThread;
    public const int MovesRowBlocks = (int)Flag.MovesRowBlocks;
    public const int Moves = MovesEntities | MovesRowBlocks;

    static readonly (int Flag, string Name)[] Names =
    [
        .. Enum.GetValues(typeof(Flag))
            .Cast<Flag>()
            .Where(flag => flag != Flag.None)
            .Select(flag => ((int)flag, flag.ToString())),
    ];

    public static IEnumerable<int> Flags(int flags) =>
        Names.Where(n => (flags & n.Flag) != 0).Select(n => n.Flag);

    public static string Describe(int flags) =>
        flags == None
            ? "None"
            : string.Join(" | ", Names.Where(n => (flags & n.Flag) != 0).Select(n => n.Name));

    public static string Declare(int flags) =>
        "[global::Tralys.Ecs.Generated.Effect("
        + string.Join(
            " | ",
            Describe(flags)
                .Split([" | "], StringSplitOptions.None)
                .Select(name => "global::Tralys.Ecs.Generated.Effects." + name)
        )
        + ")]";

    public static int? Declared(ISymbol symbol)
    {
        var definition = symbol switch
        {
            IMethodSymbol method => (method.ReducedFrom ?? method).OriginalDefinition,
            _ => symbol.OriginalDefinition,
        };
        if (Symbols.Attribute(definition, Symbols.EffectAttribute) is not { } attribute)
            return null;
        return
            attribute.ConstructorArguments.Length == 1
            && attribute.ConstructorArguments[0].Value is int value
            ? value
            : None;
    }

    public static bool IsBorrow(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        && Symbols.Has(named.OriginalDefinition, Symbols.BorrowAttribute);

    public static bool WalkOnly(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        && Symbols.Attribute(named.OriginalDefinition, Symbols.BorrowAttribute) is { } borrow
        && borrow.NamedArguments.Any(a => a is { Key: "WalkOnly", Value.Value: true });
}
