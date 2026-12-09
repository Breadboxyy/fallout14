using Content.Shared._Misfits.PipBoy;
namespace Content.Shared._f14.Bunkers;
[RegisterComponent]
public sealed partial class BunkerComputerComponent : Component
{
    // #Cythisiax Added - who set this computer's password. Only they (or the room owner) can change it or lock it.
    // Saved with the room so it sticks between rounds
    [DataField]
    public string? OwnerKey;
}
public static class BunkerComputerSecurity
{
    public static bool IsLocked(IEntityManager entities,EntityUid uid) => entities.HasComponent<BunkerComputerComponent>(uid) &&
        entities.TryGetComponent<PipBoyNetworkComponent>(uid,out var network) && network.IsLocked;
}
