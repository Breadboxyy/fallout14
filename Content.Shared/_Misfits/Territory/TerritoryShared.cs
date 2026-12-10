// #F14 Add - Region territory for the Wasteland map. This is the war system now, no /war involved.
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates; // #Cythisiax Added
using Robust.Shared.Maths;
using Robust.Shared.Serialization;

namespace Content.Shared._Misfits.Territory;

/// <summary>
/// What a map region is currently doing. Neutral has no owner, Contesting has a banner counting down,
/// Captured belongs to a faction, Contested is grey and waiting for a banner to be broken.
/// </summary>
[Serializable, NetSerializable]
public enum TerritoryState : byte
{
    Neutral,
    Contesting,
    Captured,
    Contested,
}

/// <summary>
/// Placed banner that claims the region it stands in for the faction in <see cref="Faction"/>.
/// Four of these exist, NCR, CaesarLegion, Enclave and BrotherhoodOfSteel.
/// </summary>
[RegisterComponent]
public sealed partial class TerritoryBannerComponent : Component
{
    [DataField(required: true)]
    public string Faction = string.Empty;
}

// #Cythisiax Added - the one grey used for contested ground, on the war map and on banner circles alike
public static class TerritoryColors
{
    public static readonly Color Contested = new(0.18f, 0.18f, 0.18f);
}

// #Cythisiax Added - what a capture circle is doing right now, the bar colour follows this
[Serializable, NetSerializable]
public enum TerritoryCaptureStatus : byte
{
    /// <summary>Fewer than the needed number inside, the timer is back at zero.</summary>
    Short,
    /// <summary>Enough inside and the timer is filling.</summary>
    Holding,
    /// <summary>Enemies inside match or outnumber the holders, the timer is frozen.</summary>
    Paused,
}

/// <summary>
/// #Cythisiax Added - put on a banner while it is capturing. Clients draw the circle and the capture bar from this.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class TerritoryCaptureComponent : Component
{
    /// <summary>How far the circle reaches from the banner, in tiles.</summary>
    [DataField, AutoNetworkedField]
    public float Radius = 9f;

    /// <summary>The capturing faction's map colour.</summary>
    [DataField, AutoNetworkedField]
    public Color Color = Color.White;

    /// <summary>How full the capture bar is, 0 to 1.</summary>
    [DataField, AutoNetworkedField]
    public float Progress;

    /// <summary>How many of the faction are inside the circle.</summary>
    [DataField, AutoNetworkedField]
    public int Count;

    /// <summary>How many need to be inside for the timer to run.</summary>
    [DataField, AutoNetworkedField]
    public int Needed = 3;

    [DataField, AutoNetworkedField]
    public TerritoryCaptureStatus Status;

    /// <summary>Name shown under the bar, like NCR Army.</summary>
    [DataField, AutoNetworkedField]
    public string FactionName = string.Empty;
}
