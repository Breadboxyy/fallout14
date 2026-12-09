// #Cythisiax Added - Expand Rooms mode on the client. Draws the glowing spots where a room can go, lets you click
// one, and shows the little window with the floor buttons and the Build button. Closing that window (Esc does it)
// ends the mode. Looking at a floor you don't have yet shows your first room, where you click the tile its ladder
// or stairs go on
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

    /// <summary>The room spot picked on the ground floor.</summary>
    public Vector2i? SelectedCell { get; private set; }

    /// <summary>The tile picked for a new floor's ladder or stairs.</summary>
    public Vector2i? SelectedTile { get; private set; }

    public bool Stairs { get; private set; }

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
        Close();
    }

    private void OnState(BunkerPlannerStateEvent ev)
    {
        if (!ev.Active)
        {
            Close();
            return;
        }

        if (State?.Depth != ev.Depth)
        {
            SelectedCell = null;
            SelectedTile = null;
        }

        State = ev;
        if (SelectedCell is { } picked && !ev.Available.Contains(picked))
            SelectedCell = null;
        if (!ev.PickingFloor)
            SelectedTile = null;

        if (_overlay == null)
        {
            _overlay = new BunkerPlannerOverlay(this, _transform, _eyeManager, _input);
            _overlays.AddOverlay(_overlay);
        }

        if (_window == null)
        {
            _window = new BunkerPlannerWindow();
            _window.Build.OnPressed += _ => Build();
            _window.Ground.OnPressed += _ => RaiseNetworkEvent(new BunkerPlannerFloorRequest(0));
            _window.Up.OnPressed += _ => RaiseNetworkEvent(new BunkerPlannerFloorRequest(1));
            _window.Down.OnPressed += _ => RaiseNetworkEvent(new BunkerPlannerFloorRequest(-1));
            _window.Ladder.OnPressed += _ => SetStairs(false);
            _window.StairsButton.OnPressed += _ => SetStairs(true);
            _window.OnClose += () =>
            {
                // closed by the player, Esc included. When the server ended it there's nothing left to send
                if (_window != null)
                {
                    _window = null;
                    RaiseNetworkEvent(new BunkerPlannerExitRequest());
                    Close();
                }
            };
            _window.OpenCenteredLeft();
        }

        Refresh();
    }

    private void SetStairs(bool stairs)
    {
        Stairs = stairs;
        Refresh();
    }

    private void Refresh()
    {
        if (State != null)
            _window?.Show(State, SelectedCell, SelectedTile, Stairs);
    }

    private void Build()
    {
        if (State is not { } state)
            return;

        if (state.PickingFloor)
        {
            if (SelectedTile is { } tile)
                RaiseNetworkEvent(new BunkerPlannerBuildFloorRequest(state.Depth, tile, Stairs));
            return;
        }

        if (state.Depth == 0 && SelectedCell is { } cell)
            RaiseNetworkEvent(new BunkerPlannerBuildRequest(cell));
    }

    private void Close()
    {
        State = null;
        SelectedCell = null;
        SelectedTile = null;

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
    }

    /// <summary>Where a point on the map sits on the bunker grid being looked at.</summary>
    private Vector2? LocalAt(MapCoordinates coords)
    {
        if (State is not { } state || !TryGetEntity(state.Grid, out var grid)
            || Transform(grid.Value).MapID != coords.MapId)
            return null;

        return Vector2.Transform(coords.Position, _transform.GetInvWorldMatrix(grid.Value));
    }

    /// <summary>The open room spot under a point on the map, ground floor only.</summary>
    public Vector2i? AvailableAt(MapCoordinates coords)
    {
        if (State is not { Depth: 0 } state || LocalAt(coords) is not { } local)
            return null;

        var cell = BunkerExpansionRules.CellAt(local);
        return state.Available.Contains(cell) ? cell : null;
    }

    /// <summary>The first room tile under a point on the map, while picking a spot for a new floor.</summary>
    public Vector2i? TileAt(MapCoordinates coords)
    {
        if (State is not { PickingFloor: true } || LocalAt(coords) is not { } local)
            return null;

        var tile = new Vector2i((int) MathF.Floor(local.X), (int) MathF.Floor(local.Y));
        return BunkerExpansionRules.IsInsideFirstRoom(tile) ? tile : null;
    }

    private bool OnUse(in PointerInputCmdHandler.PointerInputCmdArgs args)
    {
        if (State == null)
            return false;

        // while planning, clicks only ever pick spots
        var coords = _transform.ToMapCoordinates(args.Coordinates);
        if (State.PickingFloor)
        {
            if (TileAt(coords) is { } tile)
                SelectedTile = tile;
        }
        else if (AvailableAt(coords) is { } cell)
        {
            SelectedCell = cell;
        }

        Refresh();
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
    private static readonly Color Floor = Color.FromHex("#5aa9ff");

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

        var mouse = _eyeManager.PixelToMap(_input.MouseScreenPosition);
        var handle = args.WorldHandle;
        handle.SetTransform(_transform.GetWorldMatrix(grid.Value));

        if (state.PickingFloor)
        {
            // the first room glows blue, the tile under the mouse and the picked one light up
            handle.DrawRect(CellBox(Vector2i.Zero), Floor.WithAlpha(.8f), filled: false);
            foreach (var tile in new[] { _planner.TileAt(mouse), _planner.SelectedTile })
            {
                if (tile is not { } spot)
                    continue;
                var box = new Box2(spot.X, spot.Y, spot.X + 1, spot.Y + 1);
                handle.DrawRect(box, Floor.WithAlpha(.4f));
                handle.DrawRect(box, Floor, filled: false);
            }
        }
        else
        {
            var hovered = _planner.AvailableAt(mouse);
            foreach (var cell in state.Owned)
                handle.DrawRect(CellBox(cell), Owned.WithAlpha(.6f), filled: false);

            foreach (var cell in state.Available)
            {
                var lit = cell == hovered || cell == _planner.SelectedCell;
                var box = CellBox(cell);
                handle.DrawRect(box, Open.WithAlpha(lit ? .35f : .12f));
                handle.DrawRect(box, Open.WithAlpha(lit ? 1f : .5f), filled: false);
            }
        }

        handle.SetTransform(Matrix3x2.Identity);
    }

    private static Box2 CellBox(Vector2i cell)
    {
        var corner = BunkerExpansionRules.Corner(cell);
        var size = BunkerExpansionRules.Half * 2 + 1;
        return new Box2(corner.X, corner.Y, corner.X + size, corner.Y + size);
    }
}

public sealed class BunkerPlannerWindow : FancyWindow
{
    public readonly Button Build = new() { Disabled = true };
    public readonly Button Ground = new() { Text = Loc.GetString("bunker-planner-ground"), HorizontalExpand = true };
    public readonly Button Up = new() { Text = Loc.GetString("bunker-planner-up"), HorizontalExpand = true };
    public readonly Button Down = new() { Text = Loc.GetString("bunker-planner-down"), HorizontalExpand = true };
    public readonly Button Ladder = new() { Text = Loc.GetString("bunker-planner-ladder"), HorizontalExpand = true };
    public readonly Button StairsButton = new() { Text = Loc.GetString("bunker-planner-stairs"), HorizontalExpand = true };

    private readonly RichTextLabel _help = new();
    private readonly Label _caps = new();
    private readonly BoxContainer _style = new() { Orientation = BoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };

    public BunkerPlannerWindow()
    {
        Title = Loc.GetString("bunker-planner-title");
        MinSize = new Vector2(380, 240);

        var box = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Margin = new Thickness(10),
        };

        var floors = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        floors.AddChild(Down);
        floors.AddChild(Ground);
        floors.AddChild(Up);
        box.AddChild(floors);

        box.AddChild(_help);
        box.AddChild(_caps);

        _style.AddChild(Ladder);
        _style.AddChild(StairsButton);
        box.AddChild(_style);

        box.AddChild(Build);
        box.AddChild(new Label { Text = Loc.GetString("bunker-planner-exit"), FontColorOverride = Color.Gray });
        ContentsContainer.AddChild(box);
    }

    public void Show(BunkerPlannerStateEvent state, Vector2i? cell, Vector2i? tile, bool stairs)
    {
        Ground.Disabled = state.Depth == 0;
        Up.Disabled = state.Depth == 1;
        Down.Disabled = state.Depth == -1;
        _caps.Text = Loc.GetString("bunker-planner-caps", ("caps", state.Caps));

        Ladder.Disabled = !stairs;
        StairsButton.Disabled = stairs;
        _style.Visible = state.PickingFloor;
        Build.Visible = true;

        if (state.PickingFloor)
        {
            SetHelp(Loc.GetString("bunker-planner-pick-tile"));
            Build.Text = Loc.GetString(state.Depth > 0 ? "bunker-planner-build-up" : "bunker-planner-build-down",
                ("price", BunkerExpansionRules.FloorPrice));
            Build.Disabled = tile == null;
            return;
        }

        if (state.Depth != 0)
        {
            // a floor you already have, nothing to buy here
            SetHelp(Loc.GetString("bunker-planner-floor-owned"));
            Build.Visible = false;
            return;
        }

        SetHelp(Loc.GetString("bunker-planner-help"));
        if (cell == null || state.NextCost is not { } price)
        {
            Build.Text = Loc.GetString("bunker-planner-pick");
            Build.Disabled = true;
            return;
        }

        Build.Text = Loc.GetString("bunker-planner-build", ("price", price));
        Build.Disabled = false;
    }

    private void SetHelp(string text) => _help.SetMessage(FormattedMessage.FromUnformatted(text));
}
