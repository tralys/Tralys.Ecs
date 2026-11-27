namespace Tralys.Ecs;

internal static class Versions
{
    // Returns the value before the call, so a caller can tell whether it raised anything.
    public static ulong Max(ref ulong location, ulong value)
    {
        var current = Volatile.Read(ref location);
        while (current < value)
        {
            var seen = Interlocked.CompareExchange(ref location, value, current);
            if (seen == current)
                return current;
            current = seen;
        }
        return current;
    }
}
