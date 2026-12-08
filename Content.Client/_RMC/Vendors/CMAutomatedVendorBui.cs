using Content.Shared._RMC.Vendors;
using Robust.Client.UserInterface;
using Robust.Shared.GameObjects;

namespace Content.Client._RMC.Vendors;

public sealed class CMAutomatedVendorBui : BoundUserInterface
{
    private readonly IEntityManager _entities;
    private CMAutomatedVendorWindow? _window;

    public CMAutomatedVendorBui(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
        _entities = IoCManager.Resolve<IEntityManager>();
    }

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindow<CMAutomatedVendorWindow>();
        _window.OnVend += (section, entry) => SendMessage(new CMAutomatedVendorVendMessage(section, entry));
        _window.OnReplenishHeld += () => SendMessage(new CMAutomatedVendorReplenishMessage());
        _window.OnStoreHeld += () => SendMessage(new CMAutomatedVendorStoreHeldMessage());
        _window.OnWithdrawStored += item => SendMessage(new CMAutomatedVendorWithdrawStoredMessage(item));

        // #F14 - a soft-disabled vendor shows its notice instead of the catalogue.
        ShowOutOfServiceIfNeeded();
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (ShowOutOfServiceIfNeeded())
            return;

        _window?.UpdateState((CMAutomatedVendorState) state);
    }

    private bool ShowOutOfServiceIfNeeded()
    {
        if (!_entities.TryGetComponent(Owner, out CMAutomatedVendorComponent? vendor) || vendor.VendorEnabled)
            return false;

        _window?.ShowOutOfService(vendor.OutOfServiceMessage);
        return true;
    }
}
