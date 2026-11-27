namespace Tralys.Ecs.Generated;

/// <summary>What releasing one row of a written query term needs: its value before the body ran and where that value lives. Generated
/// code takes it from <see cref="Plumbing"/> and hands it back unread.</summary>
public readonly struct TermWrite<T>
    where T : struct
{
    // A slot of -2 marks a value held by a waiting change, so a row carries one field fewer.
    const int Waiting = -2;

    internal readonly T Before;
    internal readonly int Slot;
    internal readonly int Refreshes;

    internal TermWrite(in T before, int slot, int refreshes, bool recorded)
    {
        Before = before;
        Slot = recorded ? Waiting : slot;
        Refreshes = refreshes;
    }

    internal bool Recorded => Slot == Waiting;
}
