// #Cythisiax Added - Fan the Hammer trait. Hit the button and your revolver fires way faster for a few seconds,
// but the shots spray all over the place while it lasts.

using Content.Shared.Actions;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Misfits.FanTheHammer;

/// <summary>
/// Given by the Fan the Hammer trait. Holds the button and the numbers for how strong the burst is.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class FanTheHammerComponent : Component
{
    /// <summary>The button the player presses to start fanning.</summary>
    [DataField]
    public EntProtoId Action = "ActionFanTheHammer";

    [DataField, AutoNetworkedField]
    public EntityUid? ActionEntity;

    /// <summary>How long the fast shooting lasts.</summary>
    [DataField]
    public TimeSpan Duration = TimeSpan.FromSeconds(4);

    /// <summary>How much faster the revolver shoots, 2 means twice as fast.</summary>
    [DataField]
    public float FireRateMultiplier = 2f;

    /// <summary>How much wider the shots spread, 2 means twice as sloppy.</summary>
    [DataField]
    public float SpreadMultiplier = 2f;
}

/// <summary>
/// Sits on the player while they're fanning the hammer and goes away when time is up.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class FanTheHammerActiveComponent : Component
{
    [DataField, AutoNetworkedField]
    public TimeSpan ExpiresAt;

    [DataField, AutoNetworkedField]
    public float FireRateMultiplier = 2f;

    [DataField, AutoNetworkedField]
    public float SpreadMultiplier = 2f;
}

/// <summary>Raised when the player presses the Fan the Hammer button.</summary>
public sealed partial class FanTheHammerActionEvent : InstantActionEvent;
