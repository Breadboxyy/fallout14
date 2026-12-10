using Robust.Shared.Prototypes;
using Content.Server.Botany.Systems;
using Content.Shared.Botany.Components;

namespace Content.Server.Botany.Components;

[RegisterComponent]
// #Cythisiax Changed - bunkers turn mutated produce back to normal when they load
[Access(typeof(BotanySystem), typeof(Content.Server._f14.Bunkers.PersonalBunkerSystem))]
public sealed partial class ProduceComponent : SharedProduceComponent
{
    [DataField("targetSolution")] public string SolutionName { get; set; } = "food";

    /// <summary>
    ///     Seed data used to create a <see cref="SeedComponent"/> when this produce has its seeds extracted.
    /// </summary>
    [DataField("seed")]
    public SeedData? Seed;

    /// <summary>
    ///     Seed data used to create a <see cref="SeedComponent"/> when this produce has its seeds extracted.
    /// </summary>
    [DataField("seedId")]
    public ProtoId<SeedPrototype>? SeedId;
}
