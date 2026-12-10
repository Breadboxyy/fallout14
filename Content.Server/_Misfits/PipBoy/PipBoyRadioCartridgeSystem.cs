// #F14 Add - opens the jukebox window when the Pip-Boy radio cartridge is selected.
using System.Linq;
using Content.Shared.Audio.Jukebox;
using Content.Shared.CartridgeLoader;
using Content.Shared.PDA;
using Robust.Server.GameObjects;

namespace Content.Server._Misfits.PipBoy;

public sealed class PipBoyRadioCartridgeSystem : EntitySystem
{
    [Dependency] private readonly UserInterfaceSystem _ui = default!;

    public override void Initialize()
    {
        base.Initialize();
        // #Cythisiax Fixed - this used to wait for the "program screen is ready" signal, but that only gets sent for
        // programs with their own screen inside the Pip-Boy. The radio has none, so the jukebox never opened.
        // Now it opens the moment the radio is picked
        SubscribeLocalEvent<JukeboxComponent, CartridgeActivatedEvent>(OnActivated);
    }

    private void OnActivated(Entity<JukeboxComponent> ent, ref CartridgeActivatedEvent args)
    {
        if (!HasComp<CartridgeComponent>(ent.Owner))
            return;

        // #Cythisiax Fixed - open it for whoever has the Pip-Boy screen up, so it works from a bag or a table too
        foreach (var actor in _ui.GetActors(args.Loader, PdaUiKey.Key).ToArray())
            _ui.OpenUi(ent.Owner, JukeboxUiKey.Key, actor);
    }
}
