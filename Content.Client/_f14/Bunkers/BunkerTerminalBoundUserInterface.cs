// #Cythisiax Added - the bunker terminal window. Only the Bunker screen, showing how many rooms you have, what
// the next one costs and the Expand Rooms button
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._f14.Bunkers;
using JetBrains.Annotations;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._f14.Bunkers;

[UsedImplicitly]
public sealed class BunkerTerminalBoundUserInterface(EntityUid owner, Enum uiKey) : BoundUserInterface(owner, uiKey)
{
    private BunkerTerminalWindow? _window;

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindow<BunkerTerminalWindow>();
        _window.Expand.OnPressed += _ => SendMessage(new BunkerExpandStartMessage());
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is BunkerTerminalState terminal)
            _window?.Show(terminal);
    }
}

public sealed class BunkerTerminalWindow : FancyWindow
{
    public readonly Button Expand = new() { Text = Loc.GetString("bunker-terminal-expand"), Disabled = true };

    private readonly Label _rooms = new();
    private readonly Label _next = new();
    private readonly Label _caps = new();
    private readonly Label _floors = new()
    {
        Text = Loc.GetString("bunker-terminal-floors", ("price", BunkerExpansionRules.FloorPrice)),
    };
    private readonly Label _note = new() { Visible = false, Text = Loc.GetString("bunker-terminal-not-owner") };

    public BunkerTerminalWindow()
    {
        Title = Loc.GetString("bunker-terminal-title");
        MinSize = new Vector2(320, 180);

        var box = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Margin = new Thickness(10),
        };
        box.AddChild(_rooms);
        box.AddChild(_next);
        box.AddChild(_floors);
        box.AddChild(_caps);
        box.AddChild(_note);
        box.AddChild(Expand);
        ContentsContainer.AddChild(box);
    }

    public void Show(BunkerTerminalState state)
    {
        _rooms.Text = Loc.GetString("bunker-terminal-rooms", ("rooms", state.Rooms), ("max", state.MaxRooms));
        _next.Text = state.NextCost is { } price
            ? Loc.GetString("bunker-terminal-next", ("price", price))
            : Loc.GetString("bunker-terminal-maxed");
        _caps.Text = Loc.GetString("bunker-terminal-caps", ("caps", state.Caps));
        _note.Visible = !state.Owner;
        Expand.Disabled = !state.Owner || !state.CanExpand;
    }
}
