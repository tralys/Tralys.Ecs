namespace Tralys.Ecs;

// The one decision every component write makes: the log follows storage, observers follow presence (stored and enabled).
internal readonly struct ComponentChange
{
    public readonly bool LogRemoved;
    public readonly bool LogAdded;
    public readonly bool LogEnabled;
    public readonly bool LogDisabled;
    public readonly bool LogReplaced;
    public readonly bool HearRemove;
    public readonly bool HearAdd;
    public readonly bool HearReplace;
    public readonly bool StampAdded;

    ComponentChange(
        bool storedBefore,
        bool enabledBefore,
        bool storedAfter,
        bool enabledAfter,
        bool readded,
        bool replaced
    )
    {
        LogRemoved = storedBefore && (!storedAfter || readded);
        LogAdded = storedAfter && (!storedBefore || readded);
        var kept = storedBefore && storedAfter && !readded;
        LogEnabled = kept && !enabledBefore && enabledAfter;
        LogDisabled = (LogAdded && !enabledAfter) || (kept && enabledBefore && !enabledAfter);
        var presentBefore = storedBefore && enabledBefore;
        var presentAfter = storedAfter && enabledAfter;
        HearRemove = presentBefore && (!presentAfter || readded);
        HearAdd = presentAfter && (!presentBefore || readded);
        HearReplace = replaced && presentBefore && presentAfter && !readded;
        LogReplaced = HearReplace;
        StampAdded = LogAdded || HearAdd;
    }

    ComponentChange(bool hearRemove) => HearRemove = hearRemove;

    public static ComponentChange Of(
        bool storedBefore,
        bool enabledBefore,
        bool storedAfter,
        bool enabledAfter,
        bool readded = false,
        bool replaced = false
    ) => new(storedBefore, enabledBefore, storedAfter, enabledAfter, readded, replaced);

    public static readonly ComponentChange Added = Of(false, false, true, true);

    // A destroyed entity's components leave without log entries; observers still hear each present one go.
    public static ComponentChange Destroyed(bool present) => new(hearRemove: present);

    public LogKinds Logged =>
        new(
            Bit(LogRemoved, LogKind.Removed)
                | Bit(LogAdded, LogKind.Added)
                | Bit(LogEnabled, LogKind.Enabled)
                | Bit(LogDisabled, LogKind.Disabled)
                | Bit(LogReplaced, LogKind.Replaced)
        );

    static uint Bit(bool logged, LogKind kind) => logged ? 1u << (int)kind : 0;

    // Each change stamps only under a tracked record of its own kind: an untracked write beside a tracked flip leaves no stamp.
    public static bool Stamps(bool written, bool flipped, bool trackedWrite, bool trackedFlip) =>
        (written && trackedWrite) || (flipped && trackedFlip);

    public static void Transition(CommandKind kind, ref bool present, ref bool enabled)
    {
        switch (kind)
        {
            case CommandKind.Set:
                present = true;
                enabled = true;
                break;
            case CommandKind.Remove:
                present = false;
                enabled = false;
                break;
            case CommandKind.Enable or CommandKind.Disable when present:
                enabled = kind == CommandKind.Enable;
                break;
        }
    }
}

public sealed partial class World
{
    internal void Report(
        in ComponentChange change,
        Entity entity,
        int type,
        LifecycleReason reason,
        int departed,
        int replacedOld,
        int replacedNew,
        ref byte added
    )
    {
        Log(change, entity, type, reason);
        Hear(change, entity, type, reason, departed, replacedOld, replacedNew, ref added);
    }

    internal void Hear(
        in ComponentChange change,
        Entity entity,
        int type,
        LifecycleReason reason,
        int departed,
        int replacedOld,
        int replacedNew,
        ref byte added
    )
    {
        if (change.HearRemove)
            observers.QueueCapturedRemove(entity, type, departed, reason);
        if (change.HearAdd)
            observers.QueueAdd(entity, type, ref Bytes(ref added), reason);
        if (change.HearReplace)
            observers.QueueCapturedReplace(entity, type, replacedOld, replacedNew);
    }

    int Departed(in ComponentChange change, int type, ref byte value) =>
        change.HearRemove ? observers.CaptureDeparting(type, ref Bytes(ref value)) : -1;

    internal void Log(in ComponentChange change, Entity entity, int type, LifecycleReason reason)
    {
        if (change.LogRemoved)
            changes.Append(LogKind.Removed, entity, type, reason);
        LogAfterRemoval(change, entity, type, reason);
    }

    internal void LogAfterRemoval(
        in ComponentChange change,
        Entity entity,
        int type,
        LifecycleReason reason
    )
    {
        if (change.LogAdded)
            changes.Append(LogKind.Added, entity, type, reason);
        if (change.LogEnabled)
            changes.Append(LogKind.Enabled, entity, type, reason);
        if (change.LogDisabled)
            changes.Append(LogKind.Disabled, entity, type, reason);
        if (change.LogReplaced)
            changes.Append(LogKind.Replaced, entity, type, reason);
    }

    internal void StampColumn(
        in TypeState state,
        bool written,
        bool flipped,
        Archetype archetype,
        int tracked,
        int row
    )
    {
        if (
            tracked < 0
            || !ComponentChange.Stamps(written, flipped, state.Tracked, state.FlipTracked)
        )
            return;
        if (StampsAdded(in state))
            archetype.StampAdded(tracked, row, version);
        else
            archetype.Stamp(tracked, row, version);
    }

    internal void StampSparse(in TypeState state, bool written, SparseStorage storage, int at)
    {
        if (
            !storage.Stamped
            || !ComponentChange.Stamps(written, false, state.Tracked, state.FlipTracked)
        )
            return;
        if (StampsAdded(in state))
            storage.StampAdded(at, version);
        else
            storage.Stamp(at, version);
    }

    static ref byte Bytes(ref byte value) =>
        ref System.Runtime.CompilerServices.Unsafe.IsNullRef(ref value)
            ? ref ZeroBytes.Value
            : ref value;
}
