// #Cythisiax Added - Expand Rooms mode on the client. Draws the glowing spots where a room can go, lets you click
// one, and shows the little window with the Build button. Closing that window (Esc does it) ends the mode
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._f14.Bunkers;
using Content.Shared.Interaction;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Enums;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;
using Robust.Shared.Utility;

namespace Content.Client._f14.Bunkers;

public sealed class BunkerPlannerSystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly IEyeManager _eyeManager = default!;
    [Dependency] private readonly IInputManager _input = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    public BunkerPlannerStateEvent? State { get; private set; }
    public Vector2i? Selected { get; private set; }

    private BunkerPlannerOverlay? _overlay;
    private BunkerPlannerWindow? _window;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<BunkerPlannerStateEvent>(OnState);

        // ahead of normal clicking, so picking a spot doesn't also try to use whatever is under the mouse
        CommandBinds.Builder
            .BindBefore(EngineKeyFunctions.Use, new PointerInputCmdHandler(OnUse, outsidePrediction: true),
                typeof(SharedInteractionSystem))
            .Register<BunkerPlannerSystem>();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        CommandBinds.Unregister<BunkerPlannerSystem>();
        Close(notifyServer: false);
    }

    private void OnState(BunkerPlannerStateEvent ev)
    {
        if (!ev.Active)
        {
            Close(notifyServer: false);
            return;
        }

        State = ev;
        if (Selected is { } picked && !ev.Available.Contains(picked))
            Selected = null;

        if (_overlay == null)
        {
            _overlay = new BunkerPlannerOverlay(this, _transform, _eyeManager, _input);
            _overlays.AddOverlay(_overlay);
        }

        if (_window == null)
        {
            _window = new BunkerPlannerWindow();
            _window.Build.OnPressed += _ =>
            {
                if (Selected is { } cell)
                    RaiseNetworkEvent(new BunkerPlannerBuildRequest(cell));
            };
            _window.OnClose += () =>
            {
                // closed by the player, Esc included. When the server ended it there's nothing left to send
                if (_window != null)
                {
                    _window = null;
                    RaiseNetworkEvent(new BunkerPlannerExitRequest());
                    Close(notifyServer: false);
                }
            };
            _window.OpenCenteredLeft();
        }

        _window.Show(ev, Selected);
    }

    private void Close(bool notifyServer)
    {
        State = null;
        Selected = null;

        if (_overlay != null)
        {
            _overlays.RemoveOverlay(_overlay);
            _overlay = null;
        }

        if (_window != null)
        {
            var window = _window;
            _window = null;
            window.Close();
        }

        if (notifyServer)
            RaiseNetworkEvent(new BunkerPlannerExitRequest());
    }

    /// <summary>The spot under a point on the map, if there's an open one there.</summary>
    public Vector2i? AvailableAt(MapCoordinates coords)
    {
        if (State is not { } state || !TryGetEntity(state.Grid, out var grid))
            return null;

        if (Transform(grid.Value).MapID != coords.MapId)
            return null;

        var local = Vector2.Transform(coords.Position, _transform.GetInvWorldMatrix(grid.Value));
        var cell = BunkerExpansionRules.CellAt(local);
        return state.Available.Contains(cell) ? cell : null;
    }

    private bool OnUse(in PointerInputCmdHandler.PointerInputCmdArgs args)
    {
        if (State == null)
            return false;

        // while planning, clicks only ever pick spots
        var cell = AvailableAt(_transform.ToMapCoordinates(args.Coordinates));
        if (cell != null)
        {
            Selected = cell;
            _window?.Show(State, Selected);
        }

        return true;
    }
}

public sealed class BunkerPlannerOverlay : Overlay
{
    private readonly BunkerPlannerSystem _planner;
    private readonly SharedTransformSystem _transform;
    private readonly IEyeManager _eyeManager;
    private readonly IInputManager _input;
    private readonly IEntityManager _entities;

    private static readonly Color Open = Color.FromHex("#4fd46a");
    private static readonly Color Owned = Color.FromHex("#ffd6a0");

    public override OverlaySpace Space => OverlaySpace.WorldSpace;

    public BunkerPlannerOverlay(BunkerPlannerSystem planner, SharedTransformSystem transform, IEyeManager eyeManager,
        IInputManager input)
    {
        _planner = planner;
        _transform = transform;
        _eyeManager = eyeManager;
        _input = input;
        _entities = IoCManager.Resolve<IEntityManager>();
        ZIndex = 1000;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (_planner.State is not { } state || !_entities.TryGetEntity(state.Grid, out var grid)
            || _entities.GetComponent<TransformComponent>(grid.Value).MapID != args.MapId)
            return;

        var hovered = _planner.AvailableAt(_eyeManager.PixelToMap(_input.MouseScreenPosition));
        var handle = args.WorldHandle;
        handle.SetTransform(_transform.GetWorldMatrix(grid.Value));

        foreach (var cell in state.Owned)
            handle.DrawRect(Box(cell), Owned.WithAlpha(.6f), filled: false);

        foreach (var cell in state.Available)
        {
            var lit = cell == hovered || cell == _planner.Selected;
            var box = Box(cell);
            handle.DrawRect(box, Open.WithAlpha(lit ? .35f : .12f));
            handle.DrawRect(box, Open.WithAlpha(lit ? 1f : .5f), filled: false);
        }

        handle.SetTransform(Matrix3x2.Identity);
    }

    private static Box2 Box(Vector2i cell)
    {
        var corner = BunkerExpansionRules.Corner(cell);
        var size = BunkerExpansionRules.Half * 2 + 1;
        return new Box2(corner.X, corner.Y, corner.X + size, corner.Y + size);
    }
}

public sealed class BunkerPlannerWindow : FancyWindow
{
    public readonly Button Build = new() { Disabled = true };

    private readonly Label _caps = new();

    public BunkerPlannerWindow()
    {
        Title = Loc.GetString("bunker-planner-title");
        MinSize = new Vector2(360, 200);

        var box = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Margin = new Thickness(10),
        };
        var help = new RichTextLabel();
        help.SetMessage(FormattedMessage.FromUnformatted(Loc.GetString("bunker-planner-help")));
        box.AddChild(help);
        box.AddChild(_caps);
        box.AddChild(Build);
        box.AddChild(new Label { Text = Loc.GetString("bunker-planner-exit"), FontColorOverride = Color.Gray });
        ContentsContainer.AddChild(box);
    }

    public void Show(BunkerPlannerStateEvent state, Vector2i? selected)
    {
        _caps.Text = Loc.GetString("bunker-planner-caps", ("caps", state.Caps));

        if (selected == null || state.NextCost is not { } price)
        {
            Build.Text = Loc.GetString("bunker-planner-pick");
            Build.Disabled = true;
            return;
        }

        Build.Text = Loc.GetString("bunker-planner-build", ("price", price));
        Build.Disabled = false;
    }
}
