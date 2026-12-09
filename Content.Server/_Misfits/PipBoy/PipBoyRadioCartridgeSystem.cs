// #F14 Add - opens the jukebox window when the Pip-Boy radio cartridge is selected.
using Content.Shared.Audio.Jukebox;
using Content.Shared.CartridgeLoader;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.Player; // #F14 Fix - ActorComponent lives here, the publish build stopped without it

namespace Content.Server._Misfits.PipBoy;

public sealed class PipBoyRadioCartridgeSystem : EntitySystem
{
    [Dependency] private readonly UserInterfaceSystem _ui = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<JukeboxComponent, CartridgeUiReadyEvent>(OnUiReady);
    }

    private void OnUiReady(Entity<JukeboxComponent> ent, ref CartridgeUiReadyEvent args)
    {
        if (!HasComp<CartridgeComponent>(ent.Owner))
            return;

        if (!_container.TryGetContainingContainer((args.Loader, null, null), out var container))
            return;

        if (!HasComp<ActorComponent>(container.Owner))
            return;

        _ui.TryOpenUi(ent.Owner, JukeboxUiKey.Key, container.Owner);
    }
}
