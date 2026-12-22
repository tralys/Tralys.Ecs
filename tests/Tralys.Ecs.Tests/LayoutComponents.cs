using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Outside the test namespace, since the model tests drive every relation, rows and tracked type declared in it.
namespace Tralys.Ecs.Layouts;

[InlineArray(2)]
public struct Notches
{
    Notch element;
}

public struct Notch
{
    public byte Kind;
    long width;

    public Notch(byte kind, long width) => (Kind, this.width) = (kind, width);
}

[Component, Tracked]
public partial struct Gauge
{
    public byte Kind;
    public double Value;
    public byte Unit;
}

[Component]
public partial struct Toothed
{
    public byte Lead;
    public Notches Teeth;
    public long? Limit;
}

[Component, StructLayout(LayoutKind.Sequential, Size = 12)]
public partial struct Opaque
{
    public int First;
}

[Relation]
public partial struct Rates
{
    public byte Kind;
    public double Value;
}

[Rows, Tracked]
public partial struct Reading
{
    [RowKey]
    public byte Slot;
    public double Value;
}

[Component]
public partial struct Samples
{
    public BufferHandle<Notch> Notches;
}

[Relation(Traits = RelationTraits.Symmetric)]
public partial struct Treaty
{
    public BufferHandle<int> Terms;
}

[Component]
public partial struct Dated
{
    public byte Kind;
    public DateTimeOffset At;
    public KeyValuePair<byte, double> Share;
}

[Component, Enableable]
public partial struct Pouch
{
    public BufferHandle<int> Coins;
}
