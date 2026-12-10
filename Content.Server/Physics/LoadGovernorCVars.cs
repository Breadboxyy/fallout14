// #Cythisiax Added - settings for the load governor, see LoadGovernorSystem.
using Robust.Shared;
using Robust.Shared.Configuration;

namespace Content.Server.Physics;

[CVarDefs]
public sealed class LoadGovernorCVars : CVars
{
    /// <summary>
    /// Turns the load governor on or off. Off puts everything it changed back to normal.
    /// </summary>
    public static readonly CVarDef<bool> Enabled =
        CVarDef.Create("governor.enabled", true, CVar.SERVERONLY);

    /// <summary>
    /// If the average time per tick stays above this (in ms) the governor turns things down one step.
    /// At 30 ticks a second each tick has 33.3 ms, so 30 means "about to fall behind".
    /// </summary>
    public static readonly CVarDef<float> HighMs =
        CVarDef.Create("governor.high_ms", 30f, CVar.SERVERONLY);

    /// <summary>
    /// If the average time per tick stays below this (in ms) the governor turns things back up one step.
    /// </summary>
    public static readonly CVarDef<float> LowMs =
        CVarDef.Create("governor.low_ms", 22f, CVar.SERVERONLY);

    /// <summary>
    /// How long (seconds) it has to stay too busy before stepping down.
    /// </summary>
    public static readonly CVarDef<float> StepDownSeconds =
        CVarDef.Create("governor.step_down_seconds", 30f, CVar.SERVERONLY);

    /// <summary>
    /// How long (seconds) it has to stay calm before stepping back up. Longer than stepping down
    /// so it doesn't flip back and forth.
    /// </summary>
    public static readonly CVarDef<float> StepUpSeconds =
        CVarDef.Create("governor.step_up_seconds", 180f, CVar.SERVERONLY);

    /// <summary>
    /// The furthest it's allowed to turn things down, 0 to 4. 0 means it only watches.
    /// #Cythisiax Changed - defaults to 0 now. Step 1 halved physics, and at 30 physics steps a second
    /// bullets move about a tile per step and skip right through people (issue 38).
    /// Steps 2 to 4 make mobs think slower and wake closer, so they're only used if someone raises this by hand.
    /// </summary>
    public static readonly CVarDef<int> MaxLevel =
        CVarDef.Create("governor.max_level", 0, CVar.SERVERONLY);

    /// <summary>
    /// Shrinks how close a player has to be before a sleeping mob wakes up. 1 is normal,
    /// 0.75 means mobs wake at three quarters of their usual distance. The governor sets this,
    /// but it works by hand too.
    /// </summary>
    public static readonly CVarDef<float> NpcWakeRangeScale =
        CVarDef.Create("governor.npc_wake_range_scale", 1f, CVar.SERVERONLY);
}
