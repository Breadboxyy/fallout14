// #Cythisiax Added - Bunker expansion. Buying the first bunker at the hatch, the bunker terminal in the first
// room, and the Expand Rooms mode where the owner flies a camera around their bunker and clicks where the
// next room goes. Prices live in BunkerExpansionRules
using System.IO;
using System.Numerics;
using Content.Server.Atmos.Components; // #Cythisiax Added - filling new rooms with air
using Content.Server.Database;
using Content.Shared._f14.Bunkers;
using Content.Shared._Misfits.Currency.Components;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components; // #Cythisiax Added
using Content.Shared.Damage;
using Content.Shared.Interaction;
using Content.Shared.Light.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Stacks; // #Cythisiax Added - caps you carry
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Server.GameObjects;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Player;

namespace Content.Server._f14.Bunkers;

public sealed partial class PersonalBunkerSystem
{
    [Dependency] private readonly SharedEyeSystem _eye = default!;
    [Dependency] private readonly SharedMoverController _mover = default!;
    [Dependency] private readonly SharedTransformSystem _xforms = default!;
    [Dependency] private readonly ViewSubscriberSystem _viewSubscriber = default!;
    [Dependency] private readonly SharedStackSystem _stacks = default!; // #Cythisiax Added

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

        // the floor being looked at, 0 is the ground floor
        public int Depth;
    }

    private readonly Dictionary<EntityUid, Planner> _planners = new();

    // when each room and floor was bought this round, for the full refund window. Gone after a restart, which only
    // means an old purchase gets the late refund
    private readonly Dictionary<(string Bunker, Vector2i Cell), TimeSpan> _roomBought = new();
    private readonly Dictionary<(string Bunker, int Depth), TimeSpan> _floorBought = new();

    private void InitializeExpansion()
    {
        SubscribeLocalEvent<BunkerTerminalComponent, BoundUIOpenedEvent>(OnTerminalOpened);
        SubscribeLocalEvent<BunkerTerminalComponent, BunkerExpandStartMessage>(OnExpandStart);
        SubscribeLocalEvent<BunkerPlannerUserComponent, DamageChangedEvent>(OnPlannerHurt);
        SubscribeNetworkEvent<BunkerPlannerBuildRequest>(OnBuildRequest);
        SubscribeNetworkEvent<BunkerPlannerExitRequest>(OnExitRequest);
        SubscribeNetworkEvent<BunkerPlannerFloorRequest>(OnFloorRequest);
        SubscribeNetworkEvent<BunkerPlannerBuildFloorRequest>(OnBuildFloorRequest);
        SubscribeNetworkEvent<BunkerPlannerRemoveRoomRequest>(OnRemoveRoomRequest);
        SubscribeNetworkEvent<BunkerPlannerRemoveFloorRequest>(OnRemoveFloorRequest);
        SubscribeLocalEvent<BunkerFloorLinkComponent, ActivateInWorldEvent>(OnLinkActivate);
        SubscribeLocalEvent<BunkerFloorLinkComponent, InteractHandEvent>(OnLinkHand);
    }

    // ---------------------------------------------------------------- caps

    /// <summary>Takes caps from the character's wallet and saves it, false if they're short or it isn't loaded yet.</summary>
    // #Cythisiax Changed - caps you're carrying count too. They get spent first and the saved wallet covers the rest.
    // People had 5000 caps in hand and got told they had 0
    private bool TryChargeCaps(EntityUid user, int amount)
    {
        if (!TryComp<PersistentCurrencyComponent>(user, out var wallet) || !wallet.Loaded)
            return false;

        var carried = CarriedCaps(user);
        var carriedTotal = 0;
        foreach (var stack in carried)
            carriedTotal += stack.Comp.Count;

        if (carriedTotal + wallet.Bottlecaps < amount)
            return false;

        var left = amount;
        foreach (var stack in carried)
        {
            if (left <= 0)
                break;

            var take = Math.Min(left, stack.Comp.Count);
            left -= take;
            if (take == stack.Comp.Count)
                QueueDel(stack);
            else
                _stacks.SetCount(stack, stack.Comp.Count - take, stack.Comp);
        }

        if (left <= 0)
            return true;

        wallet.Bottlecaps -= left;
        Dirty(user, wallet);
        if (wallet.UserId != null && wallet.CharacterName != null && Guid.TryParse(wallet.UserId, out var player))
        {
            _ = _db.UpsertCharacterCurrencyAsync(player, wallet.CharacterName, wallet.Bottlecaps, wallet.NcrDollars,
                wallet.Silver, wallet.Gold, wallet.LegionDenarii, wallet.PrewarMoney);
        }

        return true;
    }

    /// <summary>Puts caps back in the character's wallet and saves it, false if the wallet isn't loaded.</summary>
    private bool TryGiveCaps(EntityUid user, int amount)
    {
        if (!TryComp<PersistentCurrencyComponent>(user, out var wallet) || !wallet.Loaded)
            return false;

        wallet.Bottlecaps += amount;
        Dirty(user, wallet);
        if (wallet.UserId != null && wallet.CharacterName != null && Guid.TryParse(wallet.UserId, out var player))
        {
            _ = _db.UpsertCharacterCurrencyAsync(player, wallet.CharacterName, wallet.Bottlecaps, wallet.NcrDollars,
                wallet.Silver, wallet.Gold, wallet.LegionDenarii, wallet.PrewarMoney);
        }

        return true;
    }

    // #Cythisiax Changed - the saved wallet plus every cap you're carrying
    private int CapsOf(EntityUid user)
    {
        var total = TryComp<PersistentCurrencyComponent>(user, out var wallet) ? wallet.Bottlecaps : 0;
        foreach (var stack in CarriedCaps(user))
            total += stack.Comp.Count;
        return total;
    }

    // #Cythisiax Added - cap stacks in your hands, pockets, belt and bags, a few layers deep
    private List<Entity<StackComponent>> CarriedCaps(EntityUid user)
    {
        var found = new List<Entity<StackComponent>>();
        FindCaps(user, found, 0);
        return found;
    }

    private void FindCaps(EntityUid holder, List<Entity<StackComponent>> found, int depth)
    {
        if (depth > 4 || !TryComp<ContainerManagerComponent>(holder, out var manager))
            return;

        foreach (var container in manager.Containers.Values)
        {
            foreach (var item in container.ContainedEntities)
            {
                if (TryComp<ConsumableCurrencyComponent>(item, out var currency)
                    && currency.CurrencyType == CurrencyType.Bottlecaps
                    && currency.ValuePerUnit == 1
                    && TryComp<StackComponent>(item, out var stack))
                {
                    found.Add((item, stack));
                    continue;
                }

                FindCaps(item, found, depth + 1);
            }
        }
    }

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

        // #Cythisiax Fixed - the engine checks for a broken up grid every time a floor tile goes down. Rooms to
        // the left or below start laying floor away from the bunker, so each column got split off as its own
        // grid, then never saved. Bunkers never split now
        gridComp.CanSplit = false;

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

        // #Cythisiax Added - new floor starts with no air, so fill the inside once the air system knows the tiles
        var inside = new List<Vector2i>();
        for (var x = 1; x < size; x++)
        for (var y = 1; y < size; y++)
            inside.Add(corner + new Vector2i(x, y));
        _pendingAir.Add((grid, inside, 0));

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
        return map == null ? null : _rooms.Values.FirstOrDefault(room => room.Has(map));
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
            CapsOf(user), room != null && room.Owner == user, room != null && CanExpand(room));
        _ui.SetUiState(terminal, BunkerTerminalUiKey.Key, state);
    }

    private void OnExpandStart(Entity<BunkerTerminalComponent> ent, ref BunkerExpandStartMessage args)
    {
        var user = args.Actor;
        var room = RoomOf(ent);
        if (room == null || room.Owner != user || _planners.ContainsKey(user) || !_mobState.IsAlive(user)
            || !TryComp<ActorComponent>(user, out var actor))
            return;

        if (!CanExpand(room))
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
        // the camera can end up on another floor, so the game has to keep sending what's around it
        _viewSubscriber.AddViewSubscriber(eye, actor.PlayerSession);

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

        var room = planner.Room;
        var owned = OwnedRooms(room.Grid);
        var onGround = planner.Depth == 0;
        RaiseNetworkEvent(new BunkerPlannerStateEvent(true, GetNetEntity(ViewGrid(planner)),
            onGround ? owned : new List<Vector2i> { Vector2i.Zero },
            onGround ? BunkerExpansionRules.Available(owned) : new List<Vector2i>(),
            BunkerExpansionRules.NextPrice(owned.Count), CapsOf(user), BunkerExpansionRules.MaxRooms,
            planner.Depth, room.Floors.ContainsKey(1), room.Floors.ContainsKey(-1),
            onGround ? RoomRefunds(room, owned) : null,
            !onGround && room.Floors.ContainsKey(planner.Depth) ? FloorRefund(room, planner.Depth) : null), session);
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
            {
                _viewSubscriber.RemoveViewSubscriber(planner.Eye, actor.PlayerSession);
                SendPlannerState(user, actor.PlayerSession);
            }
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

        // rooms side by side only go on the ground floor
        if (planner.Depth != 0)
            return;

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
        _roomBought[(room.Key, msg.Cell)] = _time.CurTime;
        var layout = EnsureComp<PersonalBunkerLayoutComponent>(room.Grid);
        layout.Sections = new List<Vector2i>(owned) { msg.Cell };

        Notice(user, Loc.GetString("bunker-expand-built", ("price", price)));

        // save straight away so a crash can't lose a room someone paid for
        SaveAll(includeOccupied: true, only: new[] { room }); // just this bunker

        SendPlannerState(user, args.SenderSession);
    }

    /// <summary>Every tick. Keeps the camera over the bunker and ends the mode when the body is in trouble.</summary>
    // #Cythisiax Added - rooms waiting for their air, with how many ticks we've tried
    private readonly List<(EntityUid Grid, List<Vector2i> Tiles, int Tries)> _pendingAir = new();
    private const int MaxAirTries = 300;

    /// <summary>Fills a new room's tiles with normal air as soon as the air system has set them up.</summary>
    private void FillNewRoomAir()
    {
        for (var i = _pendingAir.Count - 1; i >= 0; i--)
        {
            var (grid, tiles, tries) = _pendingAir[i];
            if (!Exists(grid) || Deleted(grid))
            {
                _pendingAir.RemoveAt(i);
                continue;
            }

            Entity<MapAtmosphereComponent?>? map = Transform(grid).MapUid is { } mapUid
                ? new Entity<MapAtmosphereComponent?>(mapUid, null)
                : null;
            tiles.RemoveAll(pos =>
            {
                // the map's own air is read only, so this also skips tiles the air system hasn't picked up yet
                var air = _atmosphere.GetTileMixture(new Entity<GridAtmosphereComponent?, GasTileOverlayComponent?>(grid, null, null),
                    map, pos, excite: true);
                if (air is not { Immutable: false })
                    return false;

                air.Clear();
                air.AdjustMoles(Gas.Oxygen, Atmospherics.OxygenMolesStandard);
                air.AdjustMoles(Gas.Nitrogen, Atmospherics.NitrogenMolesStandard);
                air.Temperature = Atmospherics.T20C;
                return true;
            });

            if (tiles.Count == 0 || tries >= MaxAirTries)
                _pendingAir.RemoveAt(i);
            else
                _pendingAir[i] = (grid, tiles, tries + 1);
        }
    }

    /// <summary>
    /// #Cythisiax Added - puts back rooms that older saves lost to the grid split bug. A room the bunker owns with
    /// no floor in its middle gets built again for free, since the owner already paid for it
    /// </summary>
    private void RepairLostRooms(EntityUid grid)
    {
        if (!TryComp<MapGridComponent>(grid, out var gridComp))
            return;

        gridComp.CanSplit = false;
        var owned = OwnedRooms(grid);
        foreach (var cell in owned)
        {
            if (cell == Vector2i.Zero)
                continue;

            var middle = BunkerExpansionRules.Corner(cell) + new Vector2i(BunkerExpansionRules.Half, BunkerExpansionRules.Half);
            if (_maps.GetTileRef(grid, gridComp, middle).Tile.IsEmpty)
                BuildRoom(grid, cell, owned);
        }
    }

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
        var grid = ViewGrid(planner);
        var owned = OwnedRooms(planner.Room.Grid);
        // upstairs and downstairs are only ever the one room
        var cells = grid == planner.Room.Grid
            ? owned.Concat(BunkerExpansionRules.Available(owned)).ToList()
            : new List<Vector2i> { Vector2i.Zero };
        var low = BunkerExpansionRules.Corner(new Vector2i(cells.Min(c => c.X), cells.Min(c => c.Y)));
        var high = BunkerExpansionRules.Corner(new Vector2i(cells.Max(c => c.X), cells.Max(c => c.Y)))
                   + new Vector2i(BunkerExpansionRules.Half * 2 + 1, BunkerExpansionRules.Half * 2 + 1);

        if (Transform(planner.Eye).MapUid != Transform(grid).MapUid)
        {
            _xforms.SetCoordinates(planner.Eye, new EntityCoordinates(grid, new Vector2(.5f, .5f)));
            return;
        }

        var world = _xforms.GetWorldPosition(planner.Eye);
        var local = Vector2.Transform(world, _xforms.GetInvWorldMatrix(grid));
        var clamped = Vector2.Clamp(local, new Vector2(low.X, low.Y), new Vector2(high.X, high.Y));
        if (clamped == local)
            return;

        _xforms.SetWorldPosition(planner.Eye, Vector2.Transform(clamped, _xforms.GetWorldMatrix(grid)));
    }

    // ---------------------------------------------------------------- floors

    /// <summary>A room or one of the two floors is still left to buy.</summary>
    private bool CanExpand(Room room) =>
        BunkerExpansionRules.NextPrice(RoomCount(room.Grid)) != null
        || !room.Floors.ContainsKey(1) || !room.Floors.ContainsKey(-1);

    /// <summary>The grid the camera is over. A floor you don't own yet shows the ground floor, to pick the ladder spot.</summary>
    private EntityUid ViewGrid(Planner planner) =>
        planner.Depth != 0 && planner.Room.Floors.TryGetValue(planner.Depth, out var floor)
            ? floor.Grid
            : planner.Room.Grid;

    private static string LinkPrototype(int offset, bool stairs) => stairs
        ? offset > 0 ? "F14BunkerStairsUp" : "F14BunkerStairsDown"
        : offset > 0 ? "F14BunkerLadderUp" : "F14BunkerLadderDown";

    /// <summary>What gets saved for a bunker. The ground floor under its own key, other floors under key:floor.</summary>
    private IEnumerable<(string Key, EntityUid Grid, int Worth)> SaveTargets(Room room)
    {
        yield return (room.Key, room.Grid, RoomCount(room.Grid));
        foreach (var (depth, floor) in room.Floors)
            yield return (room.Key + ":" + depth, floor.Grid, 1);
    }

    /// <summary>One room with walls, roof, a light, air and gravity, on a map of its own.</summary>
    private (EntityUid Map, EntityUid Grid) CreateFloor()
    {
        var map = _maps.CreateMap(out var mapId);
        var created = _maps.CreateGridEntity(mapId);
        var grid = created.Owner;
        BuildRoom(grid, Vector2i.Zero, new List<Vector2i>());
        SetUpFloor(map, grid);
        return (map, grid);
    }

    private void SetUpFloor(EntityUid map, EntityUid grid)
    {
        var air = new GasMixture(Atmospherics.CellVolume) { Temperature = Atmospherics.T20C };
        air.AdjustMoles(Gas.Oxygen, Atmospherics.OxygenMolesStandard);
        air.AdjustMoles(Gas.Nitrogen, Atmospherics.NitrogenMolesStandard);
        _atmosphere.SetMapAtmosphere(map, false, air);
        _gravity.EnableGravity(grid);
    }

    /// <summary>Brings in upstairs and downstairs along with the ground floor. A broken floor never blocks the rest.</summary>
    private void LoadFloors(Room room, Dictionary<string, string> manifest)
    {
        if (CompOrNull<PersonalBunkerLayoutComponent>(room.Grid) is not { } layout)
            return;

        foreach (var depth in layout.Floors.Distinct().ToList())
        {
            if (!BunkerExpansionRules.IsFloorDepth(depth) || room.Floors.ContainsKey(depth))
                continue;

            try
            {
                (EntityUid Map, EntityUid Grid) floor;
                if (manifest.TryGetValue(room.Key + ":" + depth, out var filename))
                {
                    var path = SafeFile(filename);
                    if (!File.Exists(path) || new FileInfo(path).Length > MaxSaveBytes)
                        throw new IOException("Invalid bunker floor save.");
                    using var reader = File.OpenText(path);
                    if (!_loader.TryLoadGrid(reader, filename, out var loadedMap, out var loadedGrid,
                            new DeserializationOptions { InitializeMaps = true }))
                        throw new IOException("Bunker floor could not be loaded.");
                    floor = (loadedMap.Value.Owner, loadedGrid.Value.Owner);
                    SetUpFloor(floor.Map, floor.Grid);
                }
                else
                {
                    // the save went missing, so build it fresh with a way back down where the ground floor's link is
                    floor = CreateFloor();
                    var query = EntityQueryEnumerator<BunkerFloorLinkComponent, TransformComponent>();
                    while (query.MoveNext(out var link, out var linkXform))
                    {
                        if (linkXform.GridUid != room.Grid || link.Offset != depth)
                            continue;
                        Spawn(LinkPrototype(-depth, false), new EntityCoordinates(floor.Grid, linkXform.LocalPosition));
                        break;
                    }
                }

                var loaded = new List<EntityUid>();
                CollectRoomEntities(floor.Grid, loaded, skipLiving: true);
                ScrubLoaded(loaded); // #Cythisiax Added - wipe banned items older saves still have
                foreach (var item in loaded)
                    if (!TerminatingOrDeleted(item)) _displays.Decommission(item);

                room.Floors[depth] = floor;
            }
            catch (Exception e)
            {
                Log.Error($"Could not open floor {depth} of bunker {room.Key}: {e}");
                room.UnreadableFloors.Add(depth);
            }
        }
    }

    /// <summary>Something already on this tile of the first room that a ladder can't share it with.</summary>
    private bool TileTaken(EntityUid grid, Vector2i tile)
    {
        if (!TryComp<MapGridComponent>(grid, out var gridComp))
            return true;

        var anchored = _maps.GetAnchoredEntitiesEnumerator(grid, gridComp, tile);
        while (anchored.MoveNext(out var uid))
        {
            if (HasComp<BunkerFloorLinkComponent>(uid.Value) || HasComp<BunkerTerminalComponent>(uid.Value)
                || HasComp<PersonalBunkerExitComponent>(uid.Value)
                || MetaData(uid.Value).EntityPrototype?.ID == WallPrototype)
                return true;
        }

        return false;
    }

    private void OnFloorRequest(BunkerPlannerFloorRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !_planners.TryGetValue(user, out var planner)
            || msg.Depth is not (0 or 1 or -1))
            return;

        planner.Depth = msg.Depth;
        _xforms.SetCoordinates(planner.Eye, new EntityCoordinates(ViewGrid(planner), new Vector2(.5f, .5f)));
        SendPlannerState(user, args.SenderSession);
    }

    private void OnBuildFloorRequest(BunkerPlannerBuildFloorRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !_planners.TryGetValue(user, out var planner)
            || !BunkerExpansionRules.IsFloorDepth(msg.Depth))
            return;

        var room = planner.Room;
        if (room.Owner != user || !_rooms.ContainsValue(room) || room.Floors.ContainsKey(msg.Depth))
            return;

        // that floor exists but wouldn't load, so building a new one over it would throw the old one away
        if (room.UnreadableFloors.Contains(msg.Depth))
        {
            Notice(user, Loc.GetString("bunker-floor-unreadable"));
            return;
        }

        if (!BunkerExpansionRules.IsInsideFirstRoom(msg.Tile) || TileTaken(room.Grid, msg.Tile))
        {
            Notice(user, Loc.GetString("bunker-floor-spot-taken"));
            return;
        }

        var price = BunkerExpansionRules.FloorPrice;
        if (!TryChargeCaps(user, price))
        {
            Notice(user, Loc.GetString("bunker-expand-short", ("price", price), ("caps", CapsOf(user))));
            return;
        }

        var floor = CreateFloor();
        var spot = new Vector2(msg.Tile.X + .5f, msg.Tile.Y + .5f);
        Spawn(LinkPrototype(msg.Depth, msg.Stairs), new EntityCoordinates(room.Grid, spot));
        Spawn(LinkPrototype(-msg.Depth, msg.Stairs), new EntityCoordinates(floor.Grid, spot));
        room.Floors[msg.Depth] = floor;
        _floorBought[(room.Key, msg.Depth)] = _time.CurTime;

        var layout = EnsureComp<PersonalBunkerLayoutComponent>(room.Grid);
        if (!layout.Floors.Contains(msg.Depth))
            layout.Floors.Add(msg.Depth);

        Notice(user, Loc.GetString(msg.Depth > 0 ? "bunker-floor-built-up" : "bunker-floor-built-down", ("price", price)));

        // save straight away so a crash can't lose a floor someone paid for
        SaveAll(includeOccupied: true, only: new[] { room }); // just this bunker

        _xforms.SetCoordinates(planner.Eye, new EntityCoordinates(ViewGrid(planner), spot));
        SendPlannerState(user, args.SenderSession);
    }

    // ---------------------------------------------------------------- refunds

    private bool Recent(TimeSpan? bought) =>
        bought is { } at && _time.CurTime - at <= BunkerExpansionRules.FullRefundWindow;

    /// <summary>Every room that can come off right now, and what it pays back.</summary>
    private Dictionary<Vector2i, int> RoomRefunds(Room room, List<Vector2i> owned)
    {
        var refunds = new Dictionary<Vector2i, int>();
        if (BunkerExpansionRules.RoomRefundTier(owned.Count) is not { } tier)
            return refunds;

        foreach (var cell in owned)
        {
            if (!BunkerExpansionRules.CanRemove(owned, cell))
                continue;
            var recent = Recent(_roomBought.TryGetValue((room.Key, cell), out var at) ? at : null);
            refunds[cell] = BunkerExpansionRules.Refund(tier, recent);
        }

        return refunds;
    }

    private int FloorRefund(Room room, int depth)
    {
        var recent = Recent(_floorBought.TryGetValue((room.Key, depth), out var at) ? at : null);
        return BunkerExpansionRules.Refund(BunkerExpansionRules.FloorPrice, recent);
    }

    /// <summary>The walls, lights and ladders the bunker puts there itself. Anything else means it isn't empty.</summary>
    private bool IsFixture(EntityUid uid)
    {
        var id = MetaData(uid).EntityPrototype?.ID;
        return id is WallPrototype or LightPrototype || HasComp<BunkerFloorLinkComponent>(uid);
    }

    /// <summary>Nothing of the player's and nobody standing anywhere in that room's square, walls included.</summary>
    private bool CellEmpty(EntityUid grid, Vector2i cell)
    {
        var corner = BunkerExpansionRules.Corner(cell);
        var size = BunkerExpansionRules.Half * 2 + 1;
        var box = new Box2(corner.X, corner.Y, corner.X + size, corner.Y + size);
        var children = Transform(grid).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (box.Contains(Transform(child).LocalPosition) && !IsFixture(child))
                return false;
        }

        return true;
    }

    private bool GridEmpty(EntityUid grid)
    {
        var children = Transform(grid).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (!IsFixture(child))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Takes a room's square away. Tiles shared with a room you keep stay, and the doorway into it gets its wall
    /// back. Everything else goes, floor, roof, walls and the light.
    /// </summary>
    private void TearDownRoom(EntityUid grid, Vector2i cell, List<Vector2i> kept)
    {
        if (!TryComp<MapGridComponent>(grid, out var gridComp))
            return;

        var roof = EnsureComp<RoofComponent>(grid);
        var corner = BunkerExpansionRules.Corner(cell);
        var size = BunkerExpansionRules.Half * 2;

        bool KeptTile(Vector2i pos) => kept.Any(other =>
        {
            var low = BunkerExpansionRules.Corner(other);
            return pos.X >= low.X && pos.Y >= low.Y && pos.X <= low.X + size && pos.Y <= low.Y + size;
        });

        for (var x = 0; x <= size; x++)
        for (var y = 0; y <= size; y++)
        {
            var pos = corner + new Vector2i(x, y);
            if (KeptTile(pos))
                continue;

            var anchored = new List<EntityUid>();
            var enumerator = _maps.GetAnchoredEntitiesEnumerator(grid, gridComp, pos);
            while (enumerator.MoveNext(out var uid))
                anchored.Add(uid.Value);
            foreach (var uid in anchored)
                Del(uid);

            _roofs.SetRoof((grid, gridComp, roof), pos, false);
            _maps.SetTile(grid, gridComp, pos, Tile.Empty);
        }

        // close up the doorway into every room that stays
        var middle = corner + new Vector2i(BunkerExpansionRules.Half, BunkerExpansionRules.Half);
        foreach (var step in new[] { Vector2i.Up, Vector2i.Down, Vector2i.Left, Vector2i.Right })
        {
            if (!kept.Contains(cell + step))
                continue;

            var wallLine = middle + step * BunkerExpansionRules.Half;
            var along = step.X != 0 ? Vector2i.Up : Vector2i.Right;
            for (var i = -BunkerExpansionRules.Half; i <= BunkerExpansionRules.Half; i++)
            {
                var pos = wallLine + along * i;
                if (!HasWall(grid, gridComp, pos))
                    Spawn(WallPrototype, new EntityCoordinates(grid, new Vector2(pos.X + .5f, pos.Y + .5f)));
            }
        }
    }

    private void OnRemoveRoomRequest(BunkerPlannerRemoveRoomRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !_planners.TryGetValue(user, out var planner)
            || planner.Depth != 0)
            return;

        var room = planner.Room;
        if (room.Owner != user || !_rooms.ContainsValue(room))
            return;

        var owned = OwnedRooms(room.Grid);
        if (!RoomRefunds(room, owned).TryGetValue(msg.Cell, out var refund))
            return;

        if (!CellEmpty(room.Grid, msg.Cell))
        {
            Notice(user, Loc.GetString("bunker-remove-not-empty"));
            return;
        }

        // pay first, so a wallet that isn't loaded can't cost someone their room for nothing
        if (!TryGiveCaps(user, refund))
            return;

        var kept = owned.Where(cell => cell != msg.Cell).ToList();
        TearDownRoom(room.Grid, msg.Cell, kept);
        EnsureComp<PersonalBunkerLayoutComponent>(room.Grid).Sections = kept;
        _roomBought.Remove((room.Key, msg.Cell));

        Notice(user, Loc.GetString("bunker-remove-done", ("refund", refund)));
        SaveAll(includeOccupied: true, only: new[] { room }); // just this bunker
        SendPlannerState(user, args.SenderSession);
    }

    private void OnRemoveFloorRequest(BunkerPlannerRemoveFloorRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !_planners.TryGetValue(user, out var planner)
            || !BunkerExpansionRules.IsFloorDepth(msg.Depth))
            return;

        var room = planner.Room;
        if (room.Owner != user || !_rooms.ContainsValue(room) || !room.Floors.TryGetValue(msg.Depth, out var floor))
            return;

        if (!GridEmpty(floor.Grid))
        {
            Notice(user, Loc.GetString("bunker-remove-floor-not-empty"));
            return;
        }

        var refund = FloorRefund(room, msg.Depth);
        if (!TryGiveCaps(user, refund))
            return;

        // the ladder or stairs on the ground floor leading there goes too
        var links = new List<EntityUid>();
        var query = EntityQueryEnumerator<BunkerFloorLinkComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var link, out var xform))
        {
            if (xform.GridUid == room.Grid && link.Offset == msg.Depth)
                links.Add(uid);
        }
        foreach (var uid in links)
            Del(uid);

        room.Floors.Remove(msg.Depth);
        QueueDel(floor.Map);
        EnsureComp<PersonalBunkerLayoutComponent>(room.Grid).Floors.Remove(msg.Depth);
        _floorBought.Remove((room.Key, msg.Depth));

        // anyone else planning in this bunker and looking at that floor goes back to the ground floor
        foreach (var (other, otherPlanner) in _planners)
        {
            if (otherPlanner.Room != room || otherPlanner.Depth != msg.Depth)
                continue;
            otherPlanner.Depth = 0;
            _xforms.SetCoordinates(otherPlanner.Eye, new EntityCoordinates(room.Grid, new Vector2(.5f, .5f)));
            if (TryComp<ActorComponent>(other, out var actor))
                SendPlannerState(other, actor.PlayerSession);
        }

        Notice(user, Loc.GetString("bunker-remove-floor-done", ("refund", refund)));
        SaveAll(includeOccupied: true, only: new[] { room }); // just this bunker
    }

    // ---------------------------------------------------------------- climbing

    private void OnLinkActivate(Entity<BunkerFloorLinkComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled)
            return;
        Climb(ent, args.User);
        args.Handled = true;
    }

    private void OnLinkHand(Entity<BunkerFloorLinkComponent> ent, ref InteractHandEvent args)
    {
        if (args.Handled)
            return;
        Climb(ent, args.User);
        args.Handled = true;
    }

    /// <summary>Takes you to the same spot on the floor above or below, along with whatever you're dragging.</summary>
    private void Climb(Entity<BunkerFloorLinkComponent> link, EntityUid user)
    {
        if (!Transform(user).Coordinates.TryDistance(EntityManager, Transform(link).Coordinates, out var distance)
            || distance > 2)
            return;

        var map = Transform(link).MapUid;
        var room = _rooms.Values.FirstOrDefault(r => r.Has(map));
        if (room == null || !room.Has(Transform(user).MapUid))
            return;

        var depth = room.Map == map ? 0 : room.Floors.FirstOrDefault(f => f.Value.Map == map).Key;
        var target = depth + link.Comp.Offset;
        EntityUid targetGrid;
        if (target == 0)
            targetGrid = room.Grid;
        else if (room.Floors.TryGetValue(target, out var floor))
            targetGrid = floor.Grid;
        else
            return;

        MoveWithDraggedItem(user, new EntityCoordinates(targetGrid, Transform(link).LocalPosition));
    }
}
