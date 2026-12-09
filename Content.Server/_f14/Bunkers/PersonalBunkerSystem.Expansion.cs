// #Cythisiax Added - Bunker expansion. Buying the first bunker at the hatch, the bunker terminal in the first
// room, and the Expand Rooms mode where the owner flies a camera around their bunker and clicks where the
// next room goes. Prices live in BunkerExpansionRules
using System.Numerics;
using Content.Server.Database;
using Content.Shared._f14.Bunkers;
using Content.Shared._Misfits.Currency.Components;
using Content.Shared.Damage;
using Content.Shared.Light.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._f14.Bunkers;

public sealed partial class PersonalBunkerSystem
{
    [Dependency] private readonly SharedEyeSystem _eye = default!;
    [Dependency] private readonly SharedMoverController _mover = default!;
    [Dependency] private readonly SharedTransformSystem _xforms = default!;

    private const string TerminalPrototype = "N14ComputerTerminalPlayerBunker";
    private const string PlannerEyePrototype = "F14BunkerPlannerEye";
    private const string WallPrototype = "F14PersonalBunkerWall";
    private const string LightPrototype = "F14PersonalBunkerLight";
    private const string FloorTile = "N14FloorConcrete";

    // the terminal hangs on the first room's top wall
    private static readonly Vector2 TerminalSpot = new(.5f, 3.5f);

    private sealed class Planner(Room room, EntityUid eye, Vector2 bodyAt)
    {
        public readonly Room Room = room;
        public readonly EntityUid Eye = eye;
        public readonly Vector2 BodyAt = bodyAt;
    }

    private readonly Dictionary<EntityUid, Planner> _planners = new();

    private void InitializeExpansion()
    {
        SubscribeLocalEvent<BunkerTerminalComponent, BoundUIOpenedEvent>(OnTerminalOpened);
        SubscribeLocalEvent<BunkerTerminalComponent, BunkerExpandStartMessage>(OnExpandStart);
        SubscribeLocalEvent<BunkerPlannerUserComponent, DamageChangedEvent>(OnPlannerHurt);
        SubscribeNetworkEvent<BunkerPlannerBuildRequest>(OnBuildRequest);
        SubscribeNetworkEvent<BunkerPlannerExitRequest>(OnExitRequest);
    }

    // ---------------------------------------------------------------- caps

    /// <summary>Takes caps from the character's wallet and saves it, false if they're short or it isn't loaded yet.</summary>
    private bool TryChargeCaps(EntityUid user, int amount)
    {
        if (!TryComp<PersistentCurrencyComponent>(user, out var wallet) || !wallet.Loaded || wallet.Bottlecaps < amount)
            return false;

        wallet.Bottlecaps -= amount;
        Dirty(user, wallet);
        if (wallet.UserId != null && wallet.CharacterName != null && Guid.TryParse(wallet.UserId, out var player))
        {
            _ = _db.UpsertCharacterCurrencyAsync(player, wallet.CharacterName, wallet.Bottlecaps, wallet.NcrDollars,
                wallet.Silver, wallet.Gold, wallet.LegionDenarii, wallet.PrewarMoney);
        }

        return true;
    }

    private int CapsOf(EntityUid user) =>
        TryComp<PersistentCurrencyComponent>(user, out var wallet) ? wallet.Bottlecaps : 0;

    // ---------------------------------------------------------------- rooms

    private List<Vector2i> OwnedRooms(EntityUid grid) =>
        BunkerExpansionRules.Owned(CompOrNull<PersonalBunkerLayoutComponent>(grid));

    private int RoomCount(EntityUid grid) => OwnedRooms(grid).Count;

    /// <summary>Puts the terminal in the first room if it doesn't have one, older saves included.</summary>
    private void EnsureTerminal(EntityUid grid)
    {
        var query = EntityQueryEnumerator<BunkerTerminalComponent, TransformComponent>();
        while (query.MoveNext(out _, out _, out var xform))
        {
            if (xform.GridUid == grid)
                return;
        }

        Spawn(TerminalPrototype, new EntityCoordinates(grid, TerminalSpot));
    }

    /// <summary>
    /// Lays out a new room. Floor, roof and a light everywhere inside, walls around it wherever there isn't one
    /// already, then a doorway knocked through every wall it shares with a room the bunker already has.
    /// </summary>
    private void BuildRoom(EntityUid grid, Vector2i cell, List<Vector2i> owned)
    {
        if (!TryComp<MapGridComponent>(grid, out var gridComp))
            return;

        var roof = EnsureComp<RoofComponent>(grid);
        var corner = BunkerExpansionRules.Corner(cell);
        var size = BunkerExpansionRules.Half * 2;
        var floor = new Tile(_tiles[FloorTile].TileId);

        for (var x = 0; x <= size; x++)
        for (var y = 0; y <= size; y++)
        {
            var pos = corner + new Vector2i(x, y);
            if (_maps.GetTileRef(grid, gridComp, pos).Tile.IsEmpty)
                _maps.SetTile(grid, gridComp, pos, floor);
            _roofs.SetRoof((grid, gridComp, roof), pos, true);

            var edge = x == 0 || y == 0 || x == size || y == size;
            if (edge && !HasWall(grid, gridComp, pos))
                Spawn(WallPrototype, new EntityCoordinates(grid, new Vector2(pos.X + .5f, pos.Y + .5f)));
        }

        var middle = corner + new Vector2i(BunkerExpansionRules.Half, BunkerExpansionRules.Half);
        Spawn(LightPrototype, new EntityCoordinates(grid, new Vector2(middle.X + .5f, middle.Y + .5f)));

        // a 3 wide doorway in the middle of each shared wall
        foreach (var step in new[] { Vector2i.Up, Vector2i.Down, Vector2i.Left, Vector2i.Right })
        {
            if (!owned.Contains(cell + step))
                continue;

            var wallLine = middle + step * BunkerExpansionRules.Half;
            var along = step.X != 0 ? Vector2i.Up : Vector2i.Right;
            for (var i = -1; i <= 1; i++)
                RemoveWalls(grid, gridComp, wallLine + along * i);
        }
    }

    private bool HasWall(EntityUid grid, MapGridComponent gridComp, Vector2i pos)
    {
        var anchored = _maps.GetAnchoredEntitiesEnumerator(grid, gridComp, pos);
        while (anchored.MoveNext(out var uid))
        {
            if (MetaData(uid.Value).EntityPrototype?.ID == WallPrototype)
                return true;
        }

        return false;
    }

    private void RemoveWalls(EntityUid grid, MapGridComponent gridComp, Vector2i pos)
    {
        var walls = new List<EntityUid>();
        var anchored = _maps.GetAnchoredEntitiesEnumerator(grid, gridComp, pos);
        while (anchored.MoveNext(out var uid))
        {
            if (MetaData(uid.Value).EntityPrototype?.ID == WallPrototype)
                walls.Add(uid.Value);
        }

        foreach (var wall in walls)
            Del(wall);
    }

    // ---------------------------------------------------------------- terminal

    private Room? RoomOf(EntityUid entity)
    {
        var map = Transform(entity).MapUid;
        return map == null ? null : _rooms.Values.FirstOrDefault(room => room.Map == map);
    }

    private void OnTerminalOpened(Entity<BunkerTerminalComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!args.UiKey.Equals(BunkerTerminalUiKey.Key))
            return;

        UpdateTerminal(ent, args.Actor);
    }

    private void UpdateTerminal(EntityUid terminal, EntityUid user)
    {
        var room = RoomOf(terminal);
        var rooms = room == null ? 1 : RoomCount(room.Grid);
        var state = new BunkerTerminalState(rooms, BunkerExpansionRules.MaxRooms, BunkerExpansionRules.NextPrice(rooms),
            CapsOf(user), room != null && room.Owner == user);
        _ui.SetUiState(terminal, BunkerTerminalUiKey.Key, state);
    }

    private void OnExpandStart(Entity<BunkerTerminalComponent> ent, ref BunkerExpandStartMessage args)
    {
        var user = args.Actor;
        var room = RoomOf(ent);
        if (room == null || room.Owner != user || _planners.ContainsKey(user) || !_mobState.IsAlive(user)
            || !TryComp<ActorComponent>(user, out var actor))
            return;

        if (BunkerExpansionRules.NextPrice(RoomCount(room.Grid)) == null)
        {
            Notice(user, Loc.GetString("bunker-expand-full"));
            return;
        }

        _ui.CloseUi(ent.Owner, BunkerTerminalUiKey.Key, user);

        var eye = Spawn(PlannerEyePrototype, Transform(user).Coordinates);
        EnsureComp<BunkerPlannerUserComponent>(user);
        if (TryComp<EyeComponent>(user, out var eyeComp))
            _eye.SetTarget(user, eye, eyeComp);
        _mover.SetRelay(user, eye);

        _planners[user] = new Planner(room, eye, _xforms.GetWorldPosition(user));
        SendPlannerState(user, actor.PlayerSession);
    }

    // ---------------------------------------------------------------- expand mode

    private void SendPlannerState(EntityUid user, ICommonSession session)
    {
        if (!_planners.TryGetValue(user, out var planner))
        {
            RaiseNetworkEvent(new BunkerPlannerStateEvent(false, NetEntity.Invalid, new(), new(), null, 0, 0), session);
            return;
        }

        var owned = OwnedRooms(planner.Room.Grid);
        RaiseNetworkEvent(new BunkerPlannerStateEvent(true, GetNetEntity(planner.Room.Grid), owned,
            BunkerExpansionRules.Available(owned), BunkerExpansionRules.NextPrice(owned.Count), CapsOf(user),
            BunkerExpansionRules.MaxRooms), session);
    }

    private void StopPlanning(EntityUid user)
    {
        if (!_planners.Remove(user, out var planner))
            return;

        if (Exists(user))
        {
            // deferred, this can run from inside an event raised on them
            RemCompDeferred<RelayInputMoverComponent>(user);
            RemCompDeferred<BunkerPlannerUserComponent>(user);
            if (TryComp<EyeComponent>(user, out var eyeComp))
                _eye.SetTarget(user, null, eyeComp);
            if (TryComp<ActorComponent>(user, out var actor))
                SendPlannerState(user, actor.PlayerSession);
        }

        QueueDel(planner.Eye);
    }

    private void OnPlannerHurt(Entity<BunkerPlannerUserComponent> ent, ref DamageChangedEvent args)
    {
        if (args.DamageIncreased)
            StopPlanning(ent);
    }

    private void OnExitRequest(BunkerPlannerExitRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is { } user)
            StopPlanning(user);
    }

    private void OnBuildRequest(BunkerPlannerBuildRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !_planners.TryGetValue(user, out var planner))
            return;

        var room = planner.Room;
        if (room.Owner != user || !_rooms.ContainsValue(room))
        {
            StopPlanning(user);
            return;
        }

        var owned = OwnedRooms(room.Grid);
        if (!BunkerExpansionRules.Available(owned).Contains(msg.Cell)
            || BunkerExpansionRules.NextPrice(owned.Count) is not { } price)
            return;

        if (!TryChargeCaps(user, price))
        {
            Notice(user, Loc.GetString("bunker-expand-short", ("price", price), ("caps", CapsOf(user))));
            return;
        }

        BuildRoom(room.Grid, msg.Cell, owned);
        var layout = EnsureComp<PersonalBunkerLayoutComponent>(room.Grid);
        layout.Sections = new List<Vector2i>(owned) { msg.Cell };

        Notice(user, Loc.GetString("bunker-expand-built", ("price", price)));

        // save straight away so a crash can't lose a room someone paid for
        SaveAll(includeOccupied: true);

        if (BunkerExpansionRules.NextPrice(layout.Sections.Count) == null)
        {
            StopPlanning(user);
            return;
        }

        SendPlannerState(user, args.SenderSession);
    }

    /// <summary>Every tick. Keeps the camera over the bunker and ends the mode when the body is in trouble.</summary>
    private void UpdatePlanners()
    {
        if (_planners.Count == 0)
            return;

        foreach (var (user, planner) in _planners.ToArray())
        {
            if (!Exists(user) || !Exists(planner.Eye) || !_mobState.IsAlive(user) || !HasComp<ActorComponent>(user)
                || !_rooms.ContainsValue(planner.Room) || Transform(user).MapUid != planner.Room.Map
                || Vector2.Distance(_xforms.GetWorldPosition(user), planner.BodyAt) > .5f)
            {
                StopPlanning(user);
                continue;
            }

            KeepOverBunker(planner);
        }
    }

    private void KeepOverBunker(Planner planner)
    {
        var owned = OwnedRooms(planner.Room.Grid);
        var cells = owned.Concat(BunkerExpansionRules.Available(owned)).ToList();
        var low = BunkerExpansionRules.Corner(new Vector2i(cells.Min(c => c.X), cells.Min(c => c.Y)));
        var high = BunkerExpansionRules.Corner(new Vector2i(cells.Max(c => c.X), cells.Max(c => c.Y)))
                   + new Vector2i(BunkerExpansionRules.Half * 2 + 1, BunkerExpansionRules.Half * 2 + 1);

        var world = _xforms.GetWorldPosition(planner.Eye);
        var local = Vector2.Transform(world, _xforms.GetInvWorldMatrix(planner.Room.Grid));
        var clamped = Vector2.Clamp(local, new Vector2(low.X, low.Y), new Vector2(high.X, high.Y));
        if (clamped == local)
            return;

        _xforms.SetWorldPosition(planner.Eye, Vector2.Transform(clamped, _xforms.GetWorldMatrix(planner.Room.Grid)));
    }
}
