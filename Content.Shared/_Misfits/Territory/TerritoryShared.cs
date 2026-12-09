// #F14 Add - Region territory for the Wasteland map. This is the war system now, no /war involved.
using Robust.Shared.GameObjects;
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
