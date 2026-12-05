using Content.Server.DeviceLinking.Components;
using Content.Server.DeviceNetwork;
using Content.Server.Explosion.EntitySystems;
using Content.Shared.Access.Systems; // #Cythisiax Added - ID check for buttons that need one
using Content.Shared.Interaction;
using Content.Shared.Popups; // #Cythisiax Added - access denied message
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;

namespace Content.Server.DeviceLinking.Systems;

public sealed class SignalSwitchSystem : EntitySystem
{
    [Dependency] private readonly DeviceLinkSystem _deviceLink = default!;
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly TriggerSystem _trigger = default!;
    [Dependency] private readonly AccessReaderSystem _access = default!; // #Cythisiax Added
    [Dependency] private readonly SharedPopupSystem _popup = default!; // #Cythisiax Added

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<SignalSwitchComponent, ComponentInit>(OnInit);
        SubscribeLocalEvent<SignalSwitchComponent, ActivateInWorldEvent>(OnActivated);
    }

    private void OnInit(EntityUid uid, SignalSwitchComponent comp, ComponentInit args)
    {
        _deviceLink.EnsureSourcePorts(uid, comp.OnPort, comp.OffPort, comp.StatusPort);
    }

    private void OnActivated(EntityUid uid, SignalSwitchComponent comp, ActivateInWorldEvent args)
    {
        if (args.Handled || !args.Complex)
            return;

        // #Cythisiax Added - no right ID, no press
        if (comp.RequireAccess && !_access.IsAllowed(args.User, uid))
        {
            _popup.PopupEntity(Loc.GetString("lock-comp-has-user-access-fail"), uid, args.User);
            args.Handled = true;
            return;
        }

        var nextState = !comp.State;
        var nextPort = nextState ? comp.OnPort : comp.OffPort;

        if (_trigger.TryPacifiedBlockLinkedArm(uid, nextPort, args.User))
        {
            args.Handled = true;
            return;
        }

        comp.State = nextState;
        _deviceLink.InvokePort(uid, nextPort);

        // only send status if it's a toggle switch and not a button
        if (comp.OnPort != comp.OffPort)
        {
            _deviceLink.SendSignal(uid, comp.StatusPort, comp.State);
        }

        _audio.PlayPvs(comp.ClickSound, uid, AudioParams.Default.WithVariation(0.125f).WithVolume(8f));

        args.Handled = true;
    }
}
