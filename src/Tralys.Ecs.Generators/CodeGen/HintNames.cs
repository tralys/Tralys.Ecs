using System.Text;

namespace Tralys.Ecs.Generators.CodeGen;

/// <summary>Which of a set of names need more than themselves as a hint name, since the compiler compares hint names ignoring case and
/// drops the generator's whole output when two match.</summary>
sealed record HintNames(EquatableArray<string> Shared, EquatableArray<string> Repeated)
{
    public static HintNames Of(IEnumerable<string> names)
    {
        var shared = new List<string>();
        var repeated = new List<string>();
        foreach (var hint in names.GroupBy(Plain, StringComparer.OrdinalIgnoreCase))
        {
            if (hint.Skip(1).Any())
                shared.Add(hint.Key);
            foreach (var name in hint.GroupBy(name => name, StringComparer.Ordinal))
            {
                if (name.Skip(1).Any())
                    repeated.Add(name.Key);
            }
        }
        return new(new([.. shared]), new([.. repeated]));
    }

    /// <summary>The hint for <paramref name="name"/>; null for one declared twice, which does not compile anyway.</summary>
    public string? For(string name)
    {
        if (Repeated.Items.Contains(name))
            return null;
        var plain = Plain(name);
        return Shared.Items.Contains(plain, StringComparer.OrdinalIgnoreCase)
            ? $"{plain}-{Source.Hash(name):x16}"
            : plain;
    }

    static string Plain(string name)
    {
        var text = new StringBuilder();
        foreach (var c in name)
            text.Append(char.IsLetterOrDigit(c) || c == '.' ? c : '_');
        return text.ToString();
    }
}
