// #Cythisiax Added - anything with this is never kept in a personal bunker save. Put it on event only items in yaml,
// and anything an admin spawns from the spawn menu gets it by itself so event handouts can't be stockpiled
using Robust.Shared.GameStates;

namespace Content.Shared._f14.Bunkers;

[RegisterComponent, NetworkedComponent]
public sealed partial class BunkerNoSaveComponent : Component;
