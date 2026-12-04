namespace Tralys.Ecs;

/// <summary>What an observer callback receives besides the event: the world and why the change happened.</summary>
public readonly ref struct ObserverContext
{
    internal ObserverContext(World world, LifecycleReason reason)
    {
        World = world;
        Reason = reason;
    }

    /// <summary>The world the event happened in. Creates, adds, removes, enables, disables and detaches made through it record and apply
    /// later in the same playback; outside finalisation, destroys, cancels and reparents apply at once.</summary>
    public World World { get; }

    /// <summary>Why the change happened: the reason the operation was given, such as the destroy that released an edge or a parent link; <see cref="LifecycleReason.None"/> for replace events.</summary>
    public LifecycleReason Reason { get; }
}
