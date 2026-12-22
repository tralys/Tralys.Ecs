namespace Tralys.Ecs;

public sealed partial class World
{
    internal ulong version = 1;
    internal int untrackedDepth;
    internal long runSequence;
    internal SystemId currentSystem;

    /// <summary>The world's change version. It advances before every system run, every playback, every run of a <c>Changed</c> query and every cursor read, so a write is never stamped with a version a consumer has already read.</summary>
    public ulong Version => version;

    internal bool Tracking => untrackedDepth == 0;

    // A write landing after a read must carry a newer version than the one the read consumed.
    internal void CloseReadWindow() => version++;

    /// <summary>Advances <see cref="Version"/> outside any run, so later writes stamp a version newer than one read from
    /// <see cref="Version"/> before the call.</summary>
    [Effect(Effects.Mutates)]
    public void AdvanceVersion()
    {
        CheckWritable();
        version++;
    }

    // Playback applies a record in the scope it was made in, whatever scope the playback runs in.
    internal TrackingScope TrackingAs(bool tracked) => new(this, tracked);

    internal readonly ref struct TrackingScope
    {
        readonly World world;
        readonly int depth;

        public TrackingScope(World world, bool tracked)
        {
            this.world = world;
            depth = world.untrackedDepth;
            world.untrackedDepth = tracked ? 0 : 1;
        }

        public void Dispose() => world.untrackedDepth = depth;
    }

    /// <summary>Writes inside the scope stamp nothing, and no write, move, detach or destroy made in it raises a descendant or related
    /// version; indexes are still maintained.</summary>
    [Effect(Effects.Mutates)]
    public UntrackedScope Untracked()
    {
        CheckWritable();
        untrackedDepth++;
        return new UntrackedScope(this);
    }

    /// <summary>Opens a system run: advances the version and attributes work to <paramref name="system"/> until disposed.</summary>
    [Effect(Effects.Mutates)]
    public SystemRunScope BeginSystemRun(SystemId system)
    {
        CheckWritable();
        version++;
        runSequence++;
        var scope = new SystemRunScope(this, currentSystem);
        currentSystem = system;
        return scope;
    }

    internal SystemRunScope EnsureSystemRun(SystemId system) =>
        currentSystem == default ? BeginSystemRun(system) : default;

    /// <summary>The system the open run attributes work to; <c>default</c> outside any run.</summary>
    public SystemId CurrentSystem => currentSystem;
}
