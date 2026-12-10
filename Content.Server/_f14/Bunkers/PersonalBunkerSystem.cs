using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Server.Preferences.Managers;
using Content.Shared._f14.Bunkers;
using Content.Shared.Atmos;
using Content.Shared.Bed.Cryostorage;
using Content.Shared.Interaction;
using Content.Shared.Light.Components;
using Content.Shared.Light.EntitySystems;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.Verbs;
using Robust.Server.GameObjects;
using Robust.Shared.ContentPack;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;
using Robust.Shared.Player;
using Content.Server.Gravity;
using Content.Server.Ghost.Roles.Components;
using Content.Server.Warps;
using Robust.Server.Player;
using Robust.Shared.Enums;
using Content.Shared.Mobs;
using Content.Shared.Ghost;
using Content.Shared.Bed.Sleep;
using Content.Shared.DoAfter; // #Cythisiax Added

namespace Content.Server._f14.Bunkers;

/// <summary>
/// Character-owned, server-side interiors. Reuses cryostorage, grid serialization and normal containers.
/// Character ownership uses the existing DB profile row, never a mutable name or current lobby selection.
/// </summary>
public sealed partial class PersonalBunkerSystem : EntitySystem
{
    [Dependency] private readonly IServerDbManager _db = default!;
    [Dependency] private readonly IServerPreferencesManager _preferences = default!;
    [Dependency] private readonly IResourceManager _resources = default!;
    [Dependency] private readonly IGameTiming _time = default!;
    [Dependency] private readonly IPlayerManager _players = default!;
    [Dependency] private readonly WarperSystem _warper = default!;
    [Dependency] private readonly GravitySystem _gravity = default!;
    [Dependency] private readonly SharedMapSystem _maps = default!;
    [Dependency] private readonly SharedRoofSystem _roofs = default!;
    [Dependency] private readonly ITileDefinitionManager _tiles = default!;
    [Dependency] private readonly MapLoaderSystem _loader = default!;
    [Dependency] private readonly AtmosphereSystem _atmosphere = default!;
    [Dependency] private readonly SharedContainerSystem _containers = default!;
    [Dependency] private readonly UserInterfaceSystem _ui = default!;
    [Dependency] private readonly SharedPopupSystem _popups = default!;
    [Dependency] private readonly MobStateSystem _mobState = default!;
    [Dependency] private readonly SharedDoAfterSystem _doAfter = default!; // #Cythisiax Added
    [Dependency] private readonly BunkerDisplayWeaponSystem _displays = default!;

    private sealed record Identity(string Account, Task<int?> Profile);
    private sealed class Room(string key, EntityUid map, EntityUid grid, EntityUid hatch)
    {
        public readonly string Key = key;
        public readonly EntityUid Map = map;
        public readonly EntityUid Grid = grid;
        public EntityUid Hatch = hatch;
        public EntityUid Owner;
        public string OwnerName = string.Empty;
        public TimeSpan NextVisitRequest;
        public TimeSpan? EmptySince;

        // #Cythisiax Added - upstairs (1) and downstairs (-1), each its own little map
        public readonly Dictionary<int, (EntityUid Map, EntityUid Grid)> Floors = new();

        // #Cythisiax Added - every map that belongs to this bunker, ground floor first
        public IEnumerable<EntityUid> Maps => Floors.Values.Select(floor => floor.Map).Prepend(Map);

        // #Cythisiax Added - floors whose save wouldn't open. Their file is kept as it is and they can't be bought
        // over, so a bad load never turns into a lost floor
        public readonly HashSet<int> UnreadableFloors = new();

        public bool Has(EntityUid? map) => map != null && (map == Map || Floors.Values.Any(floor => floor.Map == map));
    }
    private readonly Dictionary<EntityUid, Identity> _identities = new();
    private readonly Dictionary<string, Room> _rooms = new();
    private readonly Queue<(EntityUid Hatch, EntityUid User)> _loads = new();
    private readonly HashSet<EntityUid> _queued = new();
    private readonly HashSet<EntityUid> _cryoBypass = new();
    private readonly HashSet<EntityUid> _forcedExits = new();
    private EntityUid? _savingGrid;
    // #Cythisiax Added - the animals and bodies picked to be kept in the save going on right now
    private HashSet<EntityUid>? _savingMobs;
    private const int MaxMobs = 10;
    private TimeSpan _nextScan;
    private bool _stopping;
    private const int MaxRooms = 32;
    private const int MaxEntities = 1000;
    private const int MaxSaveBytes = 4 * 1024 * 1024;
    private static readonly Vector2 BunkerEntryOffset = new(.5f, -1.5f);

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PlayerSpawnCompleteEvent>(OnSpawn);
        InitializeBlacklist(); // #Cythisiax Added - items bunkers won't keep
        SubscribeLocalEvent<MobStateChangedEvent>(OnMobStateChanged);
        SubscribeLocalEvent<PlayerDetachedEvent>(OnPlayerDetached);
        _players.PlayerStatusChanged += OnPlayerStatusChanged;
        // #Cythisiax Changed - the hatch works like a normal cryo pod again, so you can drag people in to cryo them.
        // Your bunker is behind right click > Interact > Bunker UI now instead of every click and drag
        SubscribeLocalEvent<PersonalBunkerEntranceComponent, GetVerbsEvent<AlternativeVerb>>(OnGetVerbs);
        SubscribeLocalEvent<PersonalBunkerEntranceComponent, PersonalBunkerOpenDoAfterEvent>(OnOpenDoAfter); // #Cythisiax Added
        SubscribeLocalEvent<PersonalBunkerEntranceComponent, PersonalBunkerChoiceMessage>(OnChoice);
        SubscribeLocalEvent<PersonalBunkerEntranceComponent, ListBunkerVisitorsMessage>(OnListVisits);
        SubscribeLocalEvent<PersonalBunkerEntranceComponent, RequestBunkerVisitMessage>(OnRequestVisit);
        SubscribeLocalEvent<PersonalBunkerExitComponent, ActivateInWorldEvent>(OnExit);
        SubscribeLocalEvent<PersonalBunkerExitComponent, InteractHandEvent>(OnExitHand);
        SubscribeLocalEvent<RoundEndedEvent>(OnRoundEnd);
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(OnCleanup);
        _loader.OnIsSerializable += FilterSave;
        InitializeExpansion(); // #Cythisiax Added - buying rooms and the bunker terminal
    }

    public override void Shutdown()
    {
        if (!_stopping) SaveAll();
        _loader.OnIsSerializable -= FilterSave;
        _players.PlayerStatusChanged -= OnPlayerStatusChanged;
        base.Shutdown();
    }

    private void OnSpawn(PlayerSpawnCompleteEvent args)
    {
        var prefs = _preferences.GetPreferences(args.Player.UserId);
        _identities[args.Mob] = new Identity(args.Player.UserId.UserId.ToString("N"),
            _db.GetBunkerProfileIdAsync(args.Player.UserId, prefs.SelectedCharacterIndex, args.Profile.Name));
    }

    private bool CanUse(EntityUid hatch, EntityUid user)
    {
        return !_stopping && Exists(hatch) && Exists(user) && HasComp<ActorComponent>(user)
            && HasComp<CanEnterCryostorageComponent>(user) && !_mobState.IsIncapacitated(user)
            && Transform(user).Coordinates.TryDistance(EntityManager, Transform(hatch).Coordinates, out var distance)
            && distance <= 2f;
    }

    private void Open(EntityUid hatch, EntityUid user)
    {
        if (CanUse(hatch, user))
            _ui.TryOpenUi(hatch, PersonalBunkerUiKey.Key, user);
    }
    // #Cythisiax Added - right click > Interact > Bunker UI opens the bunker menu
    private void OnGetVerbs(Entity<PersonalBunkerEntranceComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || !CanUse(ent, args.User))
            return;

        var user = args.User;
        var hatch = ent.Owner;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("bunker-hatch-verb"),
            Act = () => StartOpen(hatch, user), // #Cythisiax Changed - takes 5 seconds now
            Category = VerbCategory.Interaction,
            Priority = 2,
        });
    }
    // #Cythisiax Added - you have to stand at the hatch for 5 seconds before the bunker menu opens, moving or
    // getting hurt stops it
    private static readonly TimeSpan BunkerOpenDelay = TimeSpan.FromSeconds(5);

    private void StartOpen(EntityUid hatch, EntityUid user)
    {
        if (!CanUse(hatch, user))
            return;

        _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, user, BunkerOpenDelay,
            new PersonalBunkerOpenDoAfterEvent(), hatch, target: hatch)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            NeedHand = false,
            DistanceThreshold = 2f,
        });
    }

    private void OnOpenDoAfter(Entity<PersonalBunkerEntranceComponent> ent, ref PersonalBunkerOpenDoAfterEvent args)
    {
        if (args.Cancelled || args.Handled)
            return;

        args.Handled = true;
        Open(ent.Owner, args.User);
    }

    private void OnChoice(Entity<PersonalBunkerEntranceComponent> ent, ref PersonalBunkerChoiceMessage args)
    {
        var user = args.Actor;
        if (!CanUse(ent, user)) return;
        _ui.CloseUi(ent.Owner, PersonalBunkerUiKey.Key, user);
        if (!args.Room)
        {
            if (!TryComp<CryostorageComponent>(ent, out var cryo)
                || !_containers.TryGetContainer(ent, cryo.ContainerId, out var container)) return;
            _cryoBypass.Add(user);
            try { _containers.Insert(user, container); }
            finally { _cryoBypass.Remove(user); }
            return;
        }
        if (_queued.Add(user)) _loads.Enqueue((ent, user));
    }

    private void Notice(EntityUid user, string text) => _popups.PopupEntity(text, user, user);

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        UpdatePlanners(); // #Cythisiax Added - Expand Rooms mode
        FillNewRoomAir(); // #Cythisiax Added - new rooms get air
        // At most one room is loaded per update, with duplicate requests coalesced.
        if (_loads.TryDequeue(out var request))
        {
            _queued.Remove(request.User);
            if (CanUse(request.Hatch, request.User)) Enter(request.Hatch, request.User);
        }
        if (_time.CurTime < _nextScan || _stopping) return;
        _nextScan = _time.CurTime + TimeSpan.FromSeconds(2);
        ProcessForcedExits();
        UpdateVisitRequests();
        EvictUnattendedGhosts();
        foreach (var uid in _identities.Keys.Where(uid => !Exists(uid)).ToArray()) _identities.Remove(uid);
        foreach (var room in _rooms.Values)
        {
            if (Occupied(room)) room.EmptySince = null;
            else room.EmptySince ??= _time.CurTime;
        }
        var empty = _rooms.Values.Where(r => r.EmptySince is {} since && _time.CurTime - since >= TimeSpan.FromSeconds(10)).ToArray();
        if (empty.Length > 0)
        {
            if (!SaveAll(includeOccupied: false, only: empty)) return; // #Cythisiax Changed - only the bunkers about to unload
            foreach (var room in empty)
            {
                // Recheck after saving. Never delete an occupied room or its bodies.
                if (Occupied(room)) continue;
                _rooms.Remove(room.Key);
                // #Cythisiax Changed - the other floors go with it
                foreach (var floorMap in room.Maps.ToArray())
                    QueueDel(floorMap);
            }
        }
    }

    private void Enter(EntityUid hatch, EntityUid user)
    {
        if (!_identities.TryGetValue(user, out var identity) || !identity.Profile.IsCompletedSuccessfully)
        {
            Notice(user, "Your character's room record is not ready. Please try again shortly.");
            return;
        }
#pragma warning disable RA0004 // IsCompletedSuccessfully above guarantees this read cannot block or deadlock.
        var completedProfile = identity.Profile.Result;
#pragma warning restore RA0004
        if (completedProfile is not {} profile)
        {
            Notice(user, "This character has no saved server profile yet.");
            return;
        }
        var bought = false; // #Cythisiax Added
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.Account + ":" + profile))).ToLowerInvariant();
        try
        {
            if (!_rooms.TryGetValue(key, out var room))
            {
                if (_rooms.Count >= MaxRooms) { Notice(user, "All bunker rooms are currently occupied. Please try later."); return; }
                var manifest = ReadManifest();
                EntityUid map;
                EntityUid grid;
                if (manifest.TryGetValue(key, out var filename))
                {
                    var path = SafeFile(filename);
                    // #Cythisiax Changed - bigger bunkers make bigger saves
                    if (!File.Exists(path) || new FileInfo(path).Length > MaxSaveBytes * BunkerExpansionRules.MaxRooms) throw new IOException("Invalid bunker save.");
                    using var reader = File.OpenText(path);
                    if (!_loader.TryLoadGrid(reader, filename, out var loadedMap, out var loadedGrid,
                        new DeserializationOptions { InitializeMaps = true })) throw new IOException("Bunker grid could not be loaded.");
                    map = loadedMap.Value.Owner;
                    grid = loadedGrid.Value.Owner;
                }
                else
                {
                    // #Cythisiax Added - your first bunker has to be bought now. Rooms people already had stay free
                    var price = BunkerExpansionRules.Prices[0];
                    if (!TryChargeCaps(user, price))
                    {
                        Notice(user, Loc.GetString("bunker-buy-short", ("price", price), ("caps", CapsOf(user))));
                        return;
                    }
                    bought = true;
                    map = _maps.CreateMap(out var mapId);
                    var created = _maps.CreateGridEntity(mapId);
                    grid = created.Owner;
                    var roof = EnsureComp<RoofComponent>(grid);
                    for (var x = -4; x <= 4; x++)
                    for (var y = -4; y <= 4; y++)
                    {
                        var pos = new Vector2i(x, y);
                        _maps.SetTile(created, pos, new Tile(_tiles["N14FloorConcrete"].TileId));
                        _roofs.SetRoof((grid, created.Comp, roof), pos, true);
                        if (Math.Abs(x) == 4 || Math.Abs(y) == 4)
                            Spawn("F14PersonalBunkerWall", new EntityCoordinates(grid, new Vector2(x + .5f, y + .5f)));
                    }
                    Spawn("F14PersonalBunkerExit", new EntityCoordinates(grid, new Vector2(.5f, -2.5f)));
                }
                EnsureTerminal(grid); // #Cythisiax Added - new rooms and older saves both get the bunker terminal
                RepairLostRooms(grid); // #Cythisiax Added - bring back rooms lost to the old grid split bug
                // #Cythisiax Fixed - every weapon and armor piece in a loaded room becomes a display now. It used
                // to only redo ones already marked, so guns saved while the owner stood inside at round end came
                // back fully working next round. This also only walks the room instead of the whole game
                var loaded = new List<EntityUid>();
                CollectRoomEntities(grid, loaded, skipLiving: true);
                ScrubLoaded(loaded); // #Cythisiax Added - wipe banned items older saves still have
                foreach (var item in loaded)
                    if (!TerminatingOrDeleted(item)) _displays.Decommission(item);
                var air = new GasMixture(Atmospherics.CellVolume) { Temperature = Atmospherics.T20C };
                air.AdjustMoles(Gas.Oxygen, Atmospherics.OxygenMolesStandard);
                air.AdjustMoles(Gas.Nitrogen, Atmospherics.NitrogenMolesStandard);
                _atmosphere.SetMapAtmosphere(map, false, air);
                _gravity.EnableGravity(grid);
                room = new Room(key, map, grid, hatch);
                _rooms.Add(key, room);
                LoadFloors(room, manifest); // #Cythisiax Added - upstairs and downstairs
            }
            room.Hatch = hatch;
            _visitorHatches.Remove(user);
            room.Owner = user;
            room.OwnerName = Name(user);
            room.EmptySince = null;
            MoveWithDraggedItem(user, new EntityCoordinates(room.Grid, BunkerEntryOffset));
            // #Cythisiax Added - save a bought bunker right away so a crash can't lose it
            if (bought)
            {
                Notice(user, Loc.GetString("bunker-buy-done", ("price", BunkerExpansionRules.Prices[0])));
                SaveAll(includeOccupied: true, only: new[] { room }); // #Cythisiax Changed - just this bunker
            }
        }
        catch (Exception e)
        {
            Log.Error($"Could not open bunker {key}: {e}");
            Notice(user, "Your room could not be loaded. Your previous save has been preserved.");
        }
    }

    private void OnExit(Entity<PersonalBunkerExitComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled) return;
        Exit(ent, args.User);
        args.Handled = true;
    }
    private void OnExitHand(Entity<PersonalBunkerExitComponent> ent, ref InteractHandEvent args)
    {
        if (args.Handled) return;
        Exit(ent, args.User);
        args.Handled = true;
    }
    private void Exit(EntityUid ladder, EntityUid user)
    {
        if (!Transform(user).Coordinates.TryDistance(EntityManager, Transform(ladder).Coordinates, out var distance) || distance > 2) return;
        var grid = Transform(ladder).GridUid;
        var room = _rooms.Values.FirstOrDefault(r => r.Grid == grid);
        if (room == null || Transform(user).GridUid != grid) return;
        ReturnToHatch(room, user);
    }

    /// <summary>Resolve the real-world hatch for computer maps inside instanced rooms.</summary>
    public EntityCoordinates GetExteriorCoordinates(EntityUid entity)
    {
        var room=_rooms.Values.FirstOrDefault(r=>r.Has(Transform(entity).MapUid)); // #Cythisiax Changed - any floor
        return room!=null && Exists(room.Hatch)?Transform(room.Hatch).Coordinates:Transform(entity).Coordinates;
    }

    private bool ReturnToHatch(Room room, EntityUid user)
    {
        var hatch = room.Hatch;
        if (_visitorHatches.TryGetValue(user, out var origin) && origin.Map == room.Map && Exists(origin.Hatch))
            hatch = origin.Hatch;
        if (!Exists(hatch))
        {
            var query = EntityQueryEnumerator<PersonalBunkerEntranceComponent>();
            if (!query.MoveNext(out hatch, out _)) { Notice(user, "No safe return hatch exists. Ask an administrator for help."); return false; }
        }
        MoveWithDraggedItem(user, Transform(hatch).Coordinates);
        if (room.Has(Transform(user).MapUid)) return false; // #Cythisiax Changed - any floor
        _visitorHatches.Remove(user);
        if (!Occupied(room)) SaveAll(includeOccupied: false, only: new[] { room }); // #Cythisiax Changed - just this bunker
        return true;
    }

    private void OnMobStateChanged(MobStateChangedEvent args)
    {
        if (args.NewMobState is MobState.Critical or MobState.SoftCritical or MobState.Dead)
            QueueForcedExit(args.Target);
    }

    private void OnPlayerDetached(PlayerDetachedEvent args) => QueueForcedExit(args.Entity);

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus is SessionStatus.Disconnected or SessionStatus.Zombie
            && args.Session.AttachedEntity is {} body)
            QueueForcedExit(body);
    }

    private void QueueForcedExit(EntityUid body)
    {
        if (Exists(body) && _rooms.Values.Any(room => room.Has(Transform(body).MapUid))) // #Cythisiax Changed - any floor
            _forcedExits.Add(body);
    }

    private void ProcessForcedExits()
    {
        // Moving bodies from here avoids changing maps during mob-state or session event dispatch.
        foreach (var body in _forcedExits.ToArray())
        {
            _forcedExits.Remove(body);
            if (!Exists(body)) continue;
            if (_mobState.IsAlive(body) && TryComp<ActorComponent>(body, out var actor)
                && actor.PlayerSession.Status == SessionStatus.InGame) continue;
            var room = _rooms.Values.FirstOrDefault(room => room.Has(Transform(body).MapUid)); // #Cythisiax Changed
            if (room != null && !ReturnToHatch(room, body)) _forcedExits.Add(body);
        }
    }

    private bool HasActivePlayer(Room room, bool requireAwake)
    {
        var players = EntityQueryEnumerator<ActorComponent, TransformComponent>();
        while (players.MoveNext(out var uid, out var actor, out var transform))
            if (room.Has(transform.MapUid) && actor.PlayerSession.Status // #Cythisiax Changed - any floor
                == SessionStatus.InGame
                && !HasComp<GhostComponent>(uid) && _mobState.IsAlive(uid)
                && (!requireAwake || !HasComp<SleepingComponent>(uid)))
                return true;
        return false;
    }

    private void EvictUnattendedGhosts()
    {
        foreach (var room in _rooms.Values.ToArray())
        {
            if (HasActivePlayer(room, requireAwake: true)) continue;
            // #Cythisiax Changed - there are only ever a few ghosts, so checking them beats walking the whole bunker
            var ghosts = new List<EntityUid>();
            var query = EntityQueryEnumerator<GhostComponent, TransformComponent>();
            while (query.MoveNext(out var ghost, out _, out var xform))
                if (room.Has(xform.MapUid)) ghosts.Add(ghost);
            foreach (var ghost in ghosts) ReturnToHatch(room, ghost);
        }
    }

    private void MoveWithDraggedItem(EntityUid user, EntityCoordinates destination)
    {
        // Reuse normal teleport handling for pulling, velocity and followers.
        var marker = Spawn(null, destination);
        try
        {
            if (!_warper.WarpEntityTo(user, marker))
                Notice(user, "The bunker destination is unavailable. Please try again.");
        }
        finally { QueueDel(marker); }
    }

    // #Cythisiax Fixed - only players, ghosts and bodies with a mind keep a room loaded. Any mob used to count,
    // so a pet or NPC left inside kept the room loaded all round and ate one of the 32 room spots. It also only
    // walks the room now, it used to check every entity in the whole game for every room every 2 seconds
    // #Cythisiax Changed - checks the few players, ghosts and minds in the game instead of walking every item in
    // the bunker. Bunkers can be 5 rooms and 2 floors now, so walking them every 2 seconds got expensive
    private bool Occupied(Room room)
    {
        var actors = EntityQueryEnumerator<ActorComponent, TransformComponent>();
        while (actors.MoveNext(out _, out var xform))
            if (room.Has(xform.MapUid)) return true;

        var ghosts = EntityQueryEnumerator<GhostComponent, TransformComponent>();
        while (ghosts.MoveNext(out _, out var xform))
            if (room.Has(xform.MapUid)) return true;

        // a body someone's mind is still in, like a disconnected player
        var minds = EntityQueryEnumerator<MindComponent>();
        while (minds.MoveNext(out var mind))
            if (mind.OwnedEntity is { } body && Exists(body) && room.Has(Transform(body).MapUid)) return true;

        return false;
    }

    // #Cythisiax Added - everything under a room's map or grid, found by walking down from it instead of
    // checking every entity in the game. With skipLiving it stops at mobs, so their worn and held gear is left out
    private void CollectRoomEntities(EntityUid root, List<EntityUid> into, bool skipLiving)
    {
        var stack = new Stack<EntityUid>();
        stack.Push(root);
        while (stack.TryPop(out var current))
        {
            var children = Transform(current).ChildEnumerator;
            while (children.MoveNext(out var child))
            {
                if (skipLiving && IsPlayerPossessed(child)) continue; // #Cythisiax Changed - only players are skipped now
                into.Add(child);
                stack.Push(child);
            }
        }
    }

    // #Cythisiax Added - for the bunker computer, true if this person owns the room the entity is in
    public bool IsRoomOwner(EntityUid entity, EntityUid user)
    {
        var map = Transform(entity).MapUid;
        return _rooms.Values.Any(room => room.Has(map) && room.Owner == user); // #Cythisiax Changed - any floor
    }
    // #Cythisiax Changed - animals and bodies get saved now, only something a player is in never is. A dead
    // player's body still has their mind in it, so that's left out too
    private bool IsPlayerPossessed(EntityUid uid) =>
        HasComp<GhostComponent>(uid) || HasComp<ActorComponent>(uid)
        || (TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind);

    /// <summary>Leaves out players and everything on them, and any mob past the 10 a bunker keeps.</summary>
    public bool IsRoomBelonging(EntityUid uid, EntityUid grid)
    {
        if (uid == grid) return true;
        var current = uid;
        for (var depth = 0; depth < 128; depth++)
        {
            if (IsPlayerPossessed(current)) return false;
            // #Cythisiax Added - mobs past the cap are left out, along with what they carry
            if (_savingMobs != null && HasComp<MobStateComponent>(current) && !_savingMobs.Contains(current)) return false;
            var parent = Transform(current).ParentUid;
            if (parent == grid) return true;
            if (!parent.IsValid() || !Exists(parent)) return false;
            current = parent;
        }
        return false;
    }
    // #Cythisiax Added - the first 10 animals or bodies in the bunker, any floor. The rest aren't saved, and the
    // owner gets told if they're inside. Kept ones lose any ghost role, so nobody can jump into a mob in
    // someone's bunker and keep it loaded all round
    private List<EntityUid> MobsToKeep(Room room)
    {
        var inside = new List<EntityUid>();
        foreach (var floorMap in room.Maps)
            CollectRoomEntities(floorMap, inside, skipLiving: true);

        var mobs = inside.Where(uid => HasComp<MobStateComponent>(uid)).OrderBy(uid => uid).ToList();
        var kept = mobs.Take(MaxMobs).ToList();
        foreach (var mob in kept)
        {
            RemComp<GhostRoleComponent>(mob);
            RemComp<GhostTakeoverAvailableComponent>(mob);
        }

        if (mobs.Count > MaxMobs && Exists(room.Owner) && room.Has(Transform(room.Owner).MapUid))
            Notice(room.Owner, Loc.GetString("bunker-mobs-over-cap", ("max", MaxMobs), ("lost", mobs.Count - MaxMobs)));

        return kept;
    }

    private void FilterSave(Entity<MetaDataComponent> ent, ref bool serializable)
    {
        if (_savingGrid is {} grid && !IsRoomBelonging(ent, grid)) serializable = false;
        // #Cythisiax Added - banned items and whatever is inside them are left out of the save
        else if (_savingGrid is {} saving && BannedOrInsideBanned(ent, saving)) serializable = false;
    }

    private string Folder => Path.Combine(_resources.UserData.RootDir ?? throw new IOException("Server storage unavailable."), "f14_bunkers");
    private string SafeFile(string filename)
    {
        if (filename.Length != 101 || filename[64] != '_' || !filename.EndsWith(".yml", StringComparison.Ordinal)
            || filename.Take(64).Concat(filename.Skip(65).Take(32)).Any(c => !Uri.IsHexDigit(c)))
            throw new IOException("Invalid bunker snapshot filename.");
        return Path.Combine(Folder, filename);
    }
    private Dictionary<string, string> ReadManifest()
    {
        var path = Path.Combine(Folder, "manifest.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
            ?? throw new IOException("Invalid bunker manifest.") : new();
    }

    /// <summary>Publish all active rooms in one manifest transaction, avoiding cross-room snapshot duplication.</summary>
    // #Cythisiax Changed - only can name the bunkers to save. Buying a room or leaving used to save every loaded
    // bunker in the game at once, which is a big hitch for everyone with a lot of full bunkers loaded
    public bool SaveAll(bool includeOccupied = false) => SaveAll(includeOccupied, null);

    private bool SaveAll(bool includeOccupied, IEnumerable<Room>? only)
    {
        var roomsToSave = (only ?? _rooms.Values).Where(room => _rooms.ContainsValue(room))
            .Where(room => includeOccupied || !Occupied(room)).ToArray();
        if (roomsToSave.Length == 0) return true;
        try
        {
            Directory.CreateDirectory(Folder);
            var manifest = ReadManifest();
            // #Cythisiax Added - a floor that was taken off drops out of the list, so its old file gets cleaned up
            foreach (var room in roomsToSave)
            foreach (var depth in new[] { 1, -1 })
                if (!room.Floors.ContainsKey(depth) && !room.UnreadableFloors.Contains(depth))
                    manifest.Remove(room.Key + ":" + depth);
            // #Cythisiax Added - pick which animals and bodies each bunker keeps, 10 at most
            _savingMobs = new HashSet<EntityUid>();
            foreach (var room in roomsToSave)
                _savingMobs.UnionWith(MobsToKeep(room));
            foreach (var room in roomsToSave)
            // #Cythisiax Changed - every floor saves to its own file, listed under the bunker's key plus the floor
            foreach (var (manifestKey, saveGrid, worth) in SaveTargets(room))
            {
                // #Cythisiax Fixed - walk the room instead of every entity in the game
                var belongings = new List<EntityUid> { saveGrid };
                CollectRoomEntities(saveGrid, belongings, skipLiving: true);
                // #Cythisiax Changed - each room you buy adds to how much the bunker can hold
                if (belongings.Count > MaxEntities * worth) throw new IOException("Bunker entity limit exceeded.");
                // Autosaving an occupied room must never change weapons being used inside it.
                // Only abandoned room belongings become decorations after the last occupant leaves.
                if (!Occupied(room))
                    foreach (var uid in belongings) _displays.Decommission(uid);
                EntityManager.CullRemovedComponents();
                _savingGrid = saveGrid;
                using var writer = new StringWriter();
                if (!_loader.TrySaveGrid(saveGrid, writer, new SerializationOptions
                    { MissingEntityBehaviour = MissingEntityBehaviour.Ignore, ExpectPreInit = false }))
                    throw new IOException("Bunker serialization failed.");
                _savingGrid = null;
                var yaml = writer.ToString();
                if (Encoding.UTF8.GetByteCount(yaml) > MaxSaveBytes * worth) throw new IOException("Bunker save size limit exceeded.");
                var filename = room.Key + "_" + Guid.NewGuid().ToString("N") + ".yml";
                var path = SafeFile(filename);
                File.WriteAllText(path, yaml, Encoding.UTF8);
                manifest[manifestKey] = filename;
            }
            var target = Path.Combine(Folder, "manifest.json");
            var temporary = Path.Combine(Folder, "manifest.tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest), Encoding.UTF8);
            if (File.Exists(target)) File.Copy(target, Path.Combine(Folder, "manifest.previous.json"), true);
            File.Move(temporary, target, true);
            // Keep the current and previous generation; remove only our own validated snapshots.
            var retained = manifest.Values.ToHashSet();
            var backup = Path.Combine(Folder, "manifest.previous.json");
            if (File.Exists(backup)) retained.UnionWith(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(backup))!.Values);
            foreach (var file in Directory.EnumerateFiles(Folder, "*.yml"))
            {
                var name = Path.GetFileName(file);
                if (!retained.Contains(name) && SafeFile(name) == file) File.Delete(file);
            }
            return true;
        }
        catch (Exception e)
        {
            Log.Error($"Bunker save failed; rooms remain loaded and prior manifest is preserved: {e}");
            return false;
        }
        finally { _savingGrid = null; _savingMobs = null; }
    }
    public void SaveBeforeShutdown()
    {
        SaveAll(includeOccupied: true);
        _stopping = true;
    }

    private void OnRoundEnd(RoundEndedEvent args) => SaveAll(includeOccupied: true);
    private void OnCleanup(Content.Shared.GameTicking.RoundRestartCleanupEvent args)
    {
        SaveAll(includeOccupied: true);
        ClearVisits();
        _planners.Clear(); // #Cythisiax Added
        _roomBought.Clear(); // #Cythisiax Added - refund timers start fresh each round
        _floorBought.Clear();
        _rooms.Clear();
        _identities.Clear();
        _loads.Clear();
        _queued.Clear();
        _forcedExits.Clear();
        _stopping = false;
    }
}
