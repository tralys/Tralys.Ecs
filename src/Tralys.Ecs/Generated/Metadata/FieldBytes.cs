using System.Runtime.CompilerServices;

namespace Tralys.Ecs.Generated;

/// <summary>Finds the padding of a <typeparamref name="T"/>: generated metadata marks the bytes each of its fields covers, and what is left
/// over holds no data, so comparisons and captures leave it out.</summary>
public readonly ref struct FieldBytes<T>
    where T : struct
{
    readonly ref byte start;
    readonly bool[] covered;

    /// <summary>No byte of <paramref name="value"/> marked yet.</summary>
    public FieldBytes(ref T value)
    {
        start = ref Unsafe.As<T, byte>(ref value);
        covered = new bool[Unsafe.SizeOf<T>()];
    }

    /// <summary>Marks every byte of <paramref name="field"/>, a field of the value or of a struct inside it.</summary>
    public void Mark<TField>(ref readonly TField field) => Span(in field).Fill(true);

    /// <summary>Marks the bytes of <paramref name="field"/> that hold data, which its metadata hides, told by which of them its equality
    /// reads.</summary>
    public void Mark(ref readonly DateTimeOffset field)
    {
        var bytes = Span(in field);
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] |= MomentBytes.HoldData[i];
    }

    /// <summary>Marks what the marks so far leave out of <paramref name="value"/>, the value or a struct inside it, and no compiler would
    /// pad: a run as wide as the struct's alignment is there by an explicit size or offset, or is a field its metadata hides.</summary>
    public void Close<TStruct>(ref readonly TStruct value)
    {
        var bytes = Span(in value);
        var alignment = ComponentDescriptor.AlignmentOf<TStruct>();
        for (var at = 0; Next(bytes, ref at, out var end); at = end)
        {
            if (end - at >= alignment)
                bytes[at..end].Fill(true);
        }
    }

    /// <summary>The runs left over, as pairs of a first offset and the offset past the last, in offset order.</summary>
    public int[] Padding()
    {
        var runs = new List<int>();
        for (var at = 0; Next(covered, ref at, out var end); at = end)
        {
            runs.Add(at);
            runs.Add(end);
        }
        return [.. runs];
    }

    Span<bool> Span<TField>(ref readonly TField field) =>
        covered.AsSpan(
            (int)
                Unsafe.ByteOffset(
                    ref start,
                    ref Unsafe.As<TField, byte>(ref Unsafe.AsRef(in field))
                ),
            Unsafe.SizeOf<TField>()
        );

    static bool Next(ReadOnlySpan<bool> bytes, ref int at, out int end)
    {
        while (at < bytes.Length && bytes[at])
            at++;
        end = at;
        while (end < bytes.Length && !bytes[end])
            end++;
        return end > at;
    }
}

internal static class MomentBytes
{
    public static readonly bool[] HoldData = Find();

    static bool[] Find()
    {
        var sample = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.FromHours(1));
        var found = new bool[Unsafe.SizeOf<DateTimeOffset>()];
        for (var bit = 0; bit < found.Length * 8; bit++)
        {
            var other = sample;
            Unsafe.Add(ref Unsafe.As<DateTimeOffset, byte>(ref other), bit / 8) ^= (byte)(
                1 << (bit % 8)
            );
            found[bit / 8] = found[bit / 8] || !other.EqualsExact(sample);
        }
        return found;
    }
}
