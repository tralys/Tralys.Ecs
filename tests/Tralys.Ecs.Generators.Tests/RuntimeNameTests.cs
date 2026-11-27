using System.Reflection;
using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Tests;

public sealed class RuntimeNameTests
{
    [Test]
    public async Task Every_runtime_name_the_generator_keys_on_resolves_in_the_runtime()
    {
        var compilation = GeneratorHarness.Compile("Names", "", []);
        var symbols =
            typeof(EcsGenerator).Assembly.GetType("Tralys.Ecs.Generators.Symbols")
            ?? throw new InvalidOperationException("The generator has no Symbols table.");
        var fields = symbols.GetFields(BindingFlags.Public | BindingFlags.Static);
        var missing = new List<string>();
        foreach (var field in fields)
        {
            if (
                field.IsLiteral
                && field.GetRawConstantValue() is string name
                && name.StartsWith("Tralys.Ecs.", StringComparison.Ordinal)
                && compilation.GetTypeByMetadataName(name) is null
            )
                missing.Add(name);
        }
        var members =
            symbols.GetField("Members")?.GetValue(null) as (string Type, string Member)[]
            ?? throw new InvalidOperationException("The generator has no Members table.");
        foreach (var (type, member) in members)
        {
            if (!Declares(compilation.GetTypeByMetadataName(type), member))
                missing.Add(type + "." + member);
        }
        var space = symbols.GetField("RuntimeNamespace")?.GetRawConstantValue() as string;
        if (compilation.GetTypeByMetadataName(space + ".World") is null)
            missing.Add(space ?? "RuntimeNamespace");

        await Assert.That(missing).IsEmpty();
    }

    static bool Declares(INamedTypeSymbol? type, string member)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (!current.GetMembers(member).IsEmpty)
                return true;
        }
        return false;
    }
}
