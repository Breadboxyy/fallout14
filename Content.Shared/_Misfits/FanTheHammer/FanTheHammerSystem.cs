// #Cythisiax Added - Fan the Hammer trait. Runs on both sides so the faster shooting doesn't stutter for the player.

using Content.Shared.Actions;
using Content.Shared.Hands;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Popups;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.Shared._Misfits.FanTheHammer;

public sealed class FanTheHammerSystem : EntitySystem
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly INetManager _net = default!;
    [Dependency] private readonly SharedActionsSystem _actions = default!;
    [Dependency] private readonly SharedGunSystem _gun = default!;
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly SharedPopupSystem _popup = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<FanTheHammerComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<FanTheHammerComponent, ComponentShutdown>(OnShutdown);
        SubscribeLocalEvent<FanTheHammerComponent, FanTheHammerActionEvent>(OnAction);

        SubscribeLocalEvent<FanTheHammerActiveComponent, ComponentShutdown>(OnActiveShutdown);
        SubscribeLocalEvent<FanTheHammerActiveComponent, DidEquipHandEvent>(OnPickedUp);
        SubscribeLocalEvent<FanTheHammerActiveComponent, DidUnequipHandEvent>(OnPutDown);

        // raised on every gun when its numbers get worked out again
        SubscribeLocalEvent<GunRefreshModifiersEvent>(OnGunRefresh);
    }

    private void OnMapInit(Entity<FanTheHammerComponent> ent, ref MapInitEvent args)
    {
        _actions.AddAction(ent.Owner, ref ent.Comp.ActionEntity, ent.Comp.Action);
        Dirty(ent);
    }

    private void OnShutdown(Entity<FanTheHammerComponent> ent, ref ComponentShutdown args)
    {
        _actions.RemoveAction(ent.Owner, ent.Comp.ActionEntity);
    }

    private void OnAction(Entity<FanTheHammerComponent> ent, ref FanTheHammerActionEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = true;

        var active = EnsureComp<FanTheHammerActiveComponent>(ent);
        active.ExpiresAt = _timing.CurTime + ent.Comp.Duration;
        active.FireRateMultiplier = ent.Comp.FireRateMultiplier;
        active.SpreadMultiplier = ent.Comp.SpreadMultiplier;
        Dirty(ent, active);

        RefreshHeldGuns(ent);
        _popup.PopupClient(Loc.GetString("fan-the-hammer-start"), ent, ent);
    }

    // time's up, only the server takes it off and the player's side follows along
    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_net.IsClient)
            return;

        var now = _timing.CurTime;
        var query = EntityQueryEnumerator<FanTheHammerActiveComponent>();
        while (query.MoveNext(out var uid, out var active))
        {
            if (active.ExpiresAt > now)
                continue;

            RemCompDeferred<FanTheHammerActiveComponent>(uid);
        }
    }

    private void OnActiveShutdown(Entity<FanTheHammerActiveComponent> ent, ref ComponentShutdown args)
    {
        if (TerminatingOrDeleted(ent))
            return;

        RefreshHeldGuns(ent);
        _popup.PopupClient(Loc.GetString("fan-the-hammer-end"), ent, ent);
    }

    // a revolver grabbed mid burst gets the boost too
    // hand events are classes, so they take the plain (uid, component, args) shape, not Entity and ref
    private void OnPickedUp(EntityUid uid, FanTheHammerActiveComponent comp, DidEquipHandEvent args)
    {
        RefreshGun(args.Equipped);
    }

    // and one that gets put away goes back to normal
    private void OnPutDown(EntityUid uid, FanTheHammerActiveComponent comp, DidUnequipHandEvent args)
    {
        RefreshGun(args.Unequipped);
    }

    private void OnGunRefresh(ref GunRefreshModifiersEvent args)
    {
        var gunUid = args.Gun.Owner;
        if (!HasComp<RevolverAmmoProviderComponent>(gunUid))
            return;

        var holder = Transform(gunUid).ParentUid;
        if (!TryComp<FanTheHammerActiveComponent>(holder, out var active)
            || active.LifeStage >= ComponentLifeStage.Stopping
            || active.ExpiresAt <= _timing.CurTime)
            return;

        // only counts while it's actually in their hands, not in a holster
        if (!_hands.IsHolding(holder, gunUid))
            return;

        args.FireRate *= active.FireRateMultiplier;
        args.MinAngle = new Angle(args.MinAngle.Theta * active.SpreadMultiplier);
        args.MaxAngle = new Angle(args.MaxAngle.Theta * active.SpreadMultiplier);
        args.AngleIncrease = new Angle(args.AngleIncrease.Theta * active.SpreadMultiplier);
    }

    private void RefreshHeldGuns(EntityUid user)
    {
        foreach (var held in _hands.EnumerateHeld(user))
        {
            RefreshGun(held);
        }
    }

    private void RefreshGun(EntityUid item)
    {
        if (TryComp<GunComponent>(item, out var gun) && HasComp<RevolverAmmoProviderComponent>(item))
            _gun.RefreshModifiers((item, gun));
    }
}
