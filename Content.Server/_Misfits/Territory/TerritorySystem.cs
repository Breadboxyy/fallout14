// #F14 Add - Region territory. Captures run on a placed faction banner, contested regions wait for
// that banner to be broken, base regions never change owner and only go Contested to open /raid.
// This replaces war ownership on the Wasteland map, no /war check is used anywhere in here.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq; // #Cythisiax Added
using System.Numerics;
using Content.Server.Chat.Managers; // #F14 Add - entering territory warning
using Content.Server.GameTicking;
using Content.Server.Maps;
using Content.Shared._Misfits.StealthBoy;
using Content.Shared._Misfits.Territory;
using Content.Shared._Misfits.WastelandMap;
using Content.Shared.Cuffs.Components;
using Content.Shared.GameTicking; // #F14 Add - clear territory between rounds
using Content.Shared.Mobs.Systems;
using Content.Shared.NPC.Components;
using Content.Shared.NPC.Systems;
using Content.Shared.Popups; // #Cythisiax Added - tells people a spare banner won't count
using Robust.Server.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Localization; // #F14 Add - territory entry warning text
using Robust.Shared.Timing;

namespace Content.Server._Misfits.Territory;

/// <summary>
/// Owns every region on every Wasteland map. One scan a minute counts the major factions in each
/// region, drops the states to where they belong and finishes any capture whose banner is still up.
/// </summary>
public sealed class TerritorySystem : EntitySystem
{
    [Dependency] private readonly IPrototypeManager _prototypeManager = default!;
    [Dependency] private readonly NpcFactionSystem _npcFaction = default!;
    [Dependency] private readonly MobStateSystem _mobState = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly IChatManager _chat = default!;
    [Dependency] private readonly SharedPopupSystem _popup = default!; // #Cythisiax Added

    public const int MinForce = 3;
    public const float ScanInterval = 60f;
    public static readonly TimeSpan CaptureTime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The only factions that can hold ground. Everything else is a spectator.
    /// </summary>
    // #Cythisiax Changed - the Tribe and the Great Khans can hold ground with their banners too
    public static readonly string[] MajorFactions = { "NCR", "CaesarLegion", "Enclave", "BrotherhoodOfSteel", "Tribal", "GreatKhans" };

    // #Cythisiax Added - factions with no home region. Their first banner becomes the anchor they chain from
    private static readonly HashSet<string> NoHomeFactions = new() { "Enclave", "GreatKhans" };

    // #Cythisiax Added - Rangers fight under the NCR banner, so their station and their people count as NCR
    private static string? Canon(string? faction)
    {
        return faction == "Rangers" ? "NCR" : faction;
    }

    private sealed class Region
    {
        public TerritoryState State = TerritoryState.Neutral;
        public string? Owner;
        public string? Claimant;
        public EntityUid Banner;
        public TimeSpan CaptureEnd;
    }

    private readonly Dictionary<(MapId Map, int Index), Region> _regions = new();
    private readonly Dictionary<EntityUid, (MapId Map, int Index)> _banners = new();

    // #Cythisiax Added - banners players planted that couldn't start yet. Only these get retried, so
    // flags the mappers placed around Wendover stay as decoration and never claim ground on their own
    private readonly HashSet<EntityUid> _waitingBanners = new();
    private readonly Dictionary<MapId, string> _gameMapByMapId = new();
    private readonly Dictionary<(MapId Map, int Index, string Faction), int> _counts = new();

    // #F14 Add - the Enclave has no home region. Their first banner becomes the anchor they chain from.
    // #Cythisiax Changed - kept per faction now so the Great Khans get an anchor of their own
    private readonly Dictionary<(MapId Map, string Faction), int> _anchors = new();

    private float _accumulator;
    private float _noticeAccumulator;

    // what each player was last told they were standing in, so the warning only fires on entry
    private readonly Dictionary<EntityUid, string?> _lastTerritoryNotice = new();

    // #Cythisiax Added - when each player was last warned about each faction. Walking along a border flipped
    // them in and out and spammed the warning, so the same faction only warns you once every few minutes
    private readonly Dictionary<(EntityUid, string), TimeSpan> _territoryNoticeSent = new();
    private static readonly TimeSpan TerritoryNoticeCooldown = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Bumped whenever a region changes state. The tacmap caches its region boxes against this.
    /// </summary>
    public int Version { get; private set; }

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PostGameMapLoad>(OnMapLoad);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnRoundRestart);
        SubscribeLocalEvent<TerritoryBannerComponent, ComponentStartup>(OnBannerStartup);
        SubscribeLocalEvent<TerritoryBannerComponent, ComponentShutdown>(OnBannerShutdown);
    }

    private void OnRoundRestart(RoundRestartCleanupEvent ev)
    {
        _regions.Clear();
        _banners.Clear();
        _waitingBanners.Clear(); // #Cythisiax Added
        _counts.Clear();
        _anchors.Clear();
        _lastTerritoryNotice.Clear();
        _territoryNoticeSent.Clear(); // #Cythisiax Added
        _gameMapByMapId.Clear();
        Version++;
    }

    private void OnMapLoad(PostGameMapLoad ev)
    {
        _gameMapByMapId[ev.Map] = ev.GameMap.ID;

        // #F14 Add - flags that spawned during map load start their capture now that the map is known
        var query = EntityQueryEnumerator<TerritoryBannerComponent>();
        while (query.MoveNext(out var uid, out var banner))
        {
            if (_banners.ContainsKey(uid))
                continue;

            var xform = Transform(uid);
            if (xform.MapID != ev.Map)
                continue;

            TryStartCapture((uid, banner));
        }
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _accumulator += frameTime;
        _noticeAccumulator += frameTime;

        if (_noticeAccumulator >= 2f)
        {
            _noticeAccumulator = 0f;
            CheckTerritoryEntry();
        }

        if (_accumulator < ScanInterval)
            return;

        _accumulator = 0f;
        Scan();
        RetryIdleBanners(); // #Cythisiax Added
        FinishCaptures();
        Version++;
    }

    // ---------------------------------------------------------------- public reads

    public TerritoryState GetState(MapId map, int index)
    {
        return _regions.TryGetValue((map, index), out var region) ? region.State : TerritoryState.Neutral;
    }

    public string? GetOwner(MapId map, int index)
    {
        if (_regions.TryGetValue((map, index), out var region))
            return region.Owner;

        return TryGetConfig(map, out var config) && index >= 0 && index < config.Regions.Count
            ? Canon(config.Regions[index].HomeOf) // #Cythisiax Changed
            : null;
    }

    public bool IsBase(MapId map, int index)
    {
        return BaseFactionOf(map, index) != null;
    }

    // #F14 Add - a base is a home region, or the region the Enclave planted their first banner in
    private string? BaseFactionOf(MapId map, int index)
    {
        if (!TryGetConfig(map, out var config) || index < 0 || index >= config.Regions.Count)
            return null;

        if (config.Regions[index].HomeOf is { } home)
            return Canon(home); // #Cythisiax Changed

        // #Cythisiax Changed - any faction anchored here, not just the Enclave
        foreach (var ((anchorMap, faction), anchor) in _anchors)
        {
            if (anchorMap == map && anchor == index)
                return faction;
        }

        return null;
    }

    public int GetCount(MapId map, int index)
    {
        var total = 0;
        foreach (var ((countMap, countIndex, _), count) in _counts)
        {
            if (countMap == map && countIndex == index)
                total += count;
        }

        return total;
    }

    /// <summary>
    /// Colour for the tacmap box. Neutral is transparent, contesting uses the claimant, contested is grey.
    /// </summary>
    public Color GetColor(MapId map, int index, IReadOnlyDictionary<string, Color> palette)
    {
        var state = GetState(map, index);
        var owner = GetOwner(map, index);

        return state switch
        {
            TerritoryState.Contested => new Color(0.18f, 0.18f, 0.18f), // #Cythisiax Changed - darker grey, light grey vanished on the sand
            TerritoryState.Contesting => _regions.TryGetValue((map, index), out var region)
                ? palette.GetValueOrDefault(region.Claimant ?? string.Empty, Color.White)
                : Color.White,
            TerritoryState.Captured => palette.GetValueOrDefault(owner ?? string.Empty, Color.White),
            _ => Color.Transparent,
        };
    }

    // #F14 Add - one chat line when a player walks into ground another major faction holds
    private void CheckTerritoryEntry()
    {
        var query = EntityQueryEnumerator<ActorComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var actor, out var xform))
        {
            if (!TryGetConfig(xform.MapID, out var config))
                continue;

            var index = FindRegion(config, _transform.GetMapCoordinates(uid, xform).Position);
            var owner = index < 0 ? null : GetOwner(xform.MapID, index);
            if (owner == GetFaction(uid))
                owner = null;

            _lastTerritoryNotice.TryGetValue(uid, out var last);
            _lastTerritoryNotice[uid] = owner;

            if (owner == null || owner == last)
                continue;

            // #Cythisiax Added - already warned about this faction a moment ago
            var now = _timing.CurTime;
            if (_territoryNoticeSent.TryGetValue((uid, owner), out var sent) && now < sent + TerritoryNoticeCooldown)
                continue;

            _territoryNoticeSent[(uid, owner)] = now;
            _chat.DispatchServerMessage(actor.PlayerSession,
                Loc.GetString("territory-enter-notice", ("faction", FactionName(owner))));
        }
    }

    private string FactionName(string faction)
    {
        return faction switch
        {
            "NCR" => Loc.GetString("scout-faction-ncr"),
            "CaesarLegion" => Loc.GetString("scout-faction-legion"),
            "BrotherhoodOfSteel" => Loc.GetString("scout-faction-brotherhood"),
            "Enclave" => Loc.GetString("scout-faction-enclave"),
            "Tribal" => Loc.GetString("scout-faction-tribal"), // #Cythisiax Added
            "GreatKhans" => Loc.GetString("scout-faction-khans"), // #Cythisiax Added
            _ => faction,
        };
    }

    /// <summary>
    /// True when this faction may press /raid on the target. The base region must be Contested by the
    /// attacker right now and the attacker must still own a region that touches that base.
    /// </summary>
    public bool CanRaid(string attacker, string defender)
    {
        if (attacker == defender)
            return false;

        foreach (var ((map, index), region) in _regions)
        {
            if (!IsBase(map, index) || region.Owner != defender || region.State != TerritoryState.Contested)
                continue;

            if (region.Claimant != attacker)
                continue;

            if (OwnsBorderingRegion(attacker, map, index))
                return true;
        }

        return false;
    }

    // ---------------------------------------------------------------- scan

    private void Scan()
    {
        _counts.Clear();

        // make sure every region on every loaded map exists, so base regions are Captured from the start
        foreach (var loadedMap in _gameMapByMapId.Keys)
        {
            if (!TryGetConfig(loadedMap, out var loadedConfig))
                continue;

            for (var i = 0; i < loadedConfig.Regions.Count; i++)
                GetOrCreateRegion(loadedMap, i);
        }

        var query = EntityQueryEnumerator<ActorComponent, NpcFactionMemberComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out _, out var xform))
        {
            var faction = GetFaction(uid);
            if (faction == null || !_mobState.IsAlive(uid))
                continue;

            if (TryComp<CuffableComponent>(uid, out var cuffs) && cuffs.CuffedHandCount > 0)
                continue;

            if (HasComp<StealthBoyActiveComponent>(uid))
                continue;

            if (!TryGetConfig(xform.MapID, out var config))
                continue;

            var index = FindRegion(config, _transform.GetMapCoordinates(uid, xform).Position);
            if (index < 0)
                continue;

            if (GetRegion(xform.MapID, index) is not { } region)
                region = GetOrCreateRegion(xform.MapID, index);

            // the faction that already holds it is not an intruder
            if (region.Owner != faction)
            {
                var key = (xform.MapID, index, faction);
                _counts[key] = _counts.GetValueOrDefault(key) + 1;
            }
        }

        foreach (var ((map, index), region) in _regions)
        {
            if (!TryGetConfig(map, out var config) || index < 0 || index >= config.Regions.Count)
                continue;

            var home = BaseFactionOf(map, index);

            if (region.State == TerritoryState.Contesting)
            {
                // a banner that was destroyed without a shutdown event should not keep counting down
                if (region.Banner == EntityUid.Invalid || Deleted(region.Banner))
                    Reset(map, index, region);

                continue;
            }

            if (region.State == TerritoryState.Contested)
            {
                // #F14 Add - a base has no banner to break, so it clears when the attacker lets go
                if (home != null && region.Claimant is { } holder
                    && (!OwnsBorderingRegion(holder, map, index)
                        || _counts.GetValueOrDefault((map, index, holder)) < MinForce))
                {
                    region.State = TerritoryState.Captured;
                    region.Claimant = null;
                    Version++;
                }
                // #Cythisiax Fixed - normal ground used to stay grey forever once enemies had walked in.
                // Now it goes back to the owner's colour when no enemy force of 3 or more is left inside
                else if (home == null && StrongestIntruder(map, index, region.Owner) == null)
                {
                    region.State = TerritoryState.Captured;
                    region.Claimant = null;
                    Version++;
                }

                continue;
            }

            if (home != null)
            {
                // a base never changes hands. A bordering owner with a force inside only turns it grey.
                var baseAttacker = StrongestIntruder(map, index, home);
                if (baseAttacker == null || !OwnsBorderingRegion(baseAttacker, map, index))
                    continue;

                region.State = TerritoryState.Contested;
                region.Claimant = baseAttacker;
                continue;
            }

            if (region.State != TerritoryState.Captured)
                continue;

            var intruder = StrongestIntruder(map, index, region.Owner);
            if (intruder == null)
                continue;

            // captured ground goes grey while the owner banner stands, only breaking it clears that
            region.State = TerritoryState.Contested;
            region.Claimant = intruder;
        }
    }

    private void FinishCaptures()
    {
        var now = _timing.CurTime;

        foreach (var ((map, index), region) in _regions)
        {
            if (region.State != TerritoryState.Contesting)
                continue;

            if (now < region.CaptureEnd)
                continue;

            if (region.Banner == EntityUid.Invalid || Deleted(region.Banner))
            {
                Reset(map, index, region);
                continue;
            }

            region.Owner = region.Claimant;
            region.State = TerritoryState.Captured;
        }
    }

    // ---------------------------------------------------------------- banners

    // #Cythisiax Added - a banner planted before 3 members were in the region used to just sit there doing
    // nothing forever. Now every scan tries again, so it starts once enough people show up
    private void RetryIdleBanners()
    {
        foreach (var uid in _waitingBanners.ToArray())
        {
            if (_banners.ContainsKey(uid) || !TryComp<TerritoryBannerComponent>(uid, out var banner))
            {
                _waitingBanners.Remove(uid);
                continue;
            }

            TryStartCapture((uid, banner));
            if (_banners.ContainsKey(uid))
                _waitingBanners.Remove(uid);
        }
    }

    private void OnBannerStartup(Entity<TerritoryBannerComponent> ent, ref ComponentStartup args)
    {
        // #Cythisiax Added - one banner per region. People were stacking spares so a new one took over the
        // moment the first was broken. A banner planted where one already stands never counts, and it says so
        if (RegionHasOtherBanner(ent))
        {
            _popup.PopupEntity(Loc.GetString("territory-banner-already-here"), ent, PopupType.MediumCaution);
            return;
        }

        TryStartCapture(ent);

        // #Cythisiax Added - if the map is already known this was planted during the round, so keep
        // trying it. Mapped flags start before the map is known and never get added here
        if (!_banners.ContainsKey(ent) && TryGetConfig(Transform(ent).MapID, out _))
            _waitingBanners.Add(ent);
    }

    // #Cythisiax Added - true when the region this banner is in already has a banner that counts or is waiting
    // to start, so this one would only be a spare. Banners from before the map is known are left alone
    private bool RegionHasOtherBanner(EntityUid banner)
    {
        var xform = Transform(banner);
        if (!TryGetConfig(xform.MapID, out var config))
            return false;

        var index = FindRegion(config, _transform.GetMapCoordinates(banner, xform).Position);
        if (index < 0)
            return false;

        foreach (var (other, key) in _banners)
        {
            if (other != banner && key.Map == xform.MapID && key.Index == index && !TerminatingOrDeleted(other))
                return true;
        }

        foreach (var other in _waitingBanners)
        {
            if (other == banner || TerminatingOrDeleted(other))
                continue;

            var otherXform = Transform(other);
            if (otherXform.MapID == xform.MapID
                && FindRegion(config, _transform.GetMapCoordinates(other, otherXform).Position) == index)
                return true;
        }

        return false;
    }

    private void TryStartCapture(Entity<TerritoryBannerComponent> ent)
    {
        var faction = ent.Comp.Faction;
        if (Array.IndexOf(MajorFactions, faction) < 0)
            return;

        var xform = Transform(ent);
        if (!TryGetConfig(xform.MapID, out var config))
            return;

        var index = FindRegion(config, _transform.GetMapCoordinates(ent, xform).Position);
        if (index < 0)
            return;

        var region = GetOrCreateRegion(xform.MapID, index);

        // the owner cannot capture their own ground, and an enemy banner blocks a new one
        if (region.Owner == faction && region.State is TerritoryState.Captured or TerritoryState.Contested)
            return;

        if (region.State is TerritoryState.Contesting or TerritoryState.Contested)
            return;

        if (region.State == TerritoryState.Captured)
            return; // the defending banner has to be broken first

        if (CountFactionInRegion(faction, xform.MapID, config, index) < MinForce)
            return;

        // #F14 Add - banners go next to ground you already hold, except the Enclave's very first one
        if (!CanPlantHere(faction, xform.MapID, config, index))
            return;

        // the Enclave's first banner is the base connection for everything they take after it
        // #Cythisiax Changed - same for the Great Khans
        if (NoHomeFactions.Contains(faction) && !_anchors.ContainsKey((xform.MapID, faction)))
            _anchors[(xform.MapID, faction)] = index;

        region.State = TerritoryState.Contesting;
        region.Claimant = faction;
        region.Banner = ent;
        region.CaptureEnd = _timing.CurTime + CaptureTime;
        _banners[ent] = (xform.MapID, index);
        Version++;
    }

    private void OnBannerShutdown(Entity<TerritoryBannerComponent> ent, ref ComponentShutdown args)
    {
        _waitingBanners.Remove(ent); // #Cythisiax Added

        if (!_banners.Remove(ent, out var key))
            return;

        if (!_regions.TryGetValue(key, out var region))
            return;

        if (region.Banner != ent.Owner)
            return;

        Reset(key.Map, key.Index, region);
    }

    private void Reset(MapId map, int index, Region region)
    {
        region.State = TerritoryState.Neutral;
        region.Owner = null;
        region.Claimant = null;
        region.Banner = EntityUid.Invalid;
        region.CaptureEnd = TimeSpan.Zero;

        // #F14 Add - losing the anchor banner means the Enclave has to start over somewhere
        // #Cythisiax Changed - works for every faction without a home
        foreach (var faction in NoHomeFactions)
        {
            if (_anchors.TryGetValue((map, faction), out var anchor) && anchor == index)
                _anchors.Remove((map, faction));
        }

        Version++;
    }

    // ---------------------------------------------------------------- helpers

    private Region GetOrCreateRegion(MapId map, int index)
    {
        if (_regions.TryGetValue((map, index), out var region))
            return region;

        TryGetConfig(map, out var config);
        region = new Region
        {
            Owner = config != null && index >= 0 && index < config.Regions.Count
                ? Canon(config.Regions[index].HomeOf) // #Cythisiax Changed
                : null,
        };

        if (region.Owner != null)
            region.State = TerritoryState.Captured;

        _regions[(map, index)] = region;
        return region;
    }

    private Region? GetRegion(MapId map, int index)
    {
        return _regions.GetValueOrDefault((map, index));
    }

    private string? StrongestIntruder(MapId map, int index, string? owner)
    {
        foreach (var faction in MajorFactions)
        {
            if (faction == owner)
                continue;

            if (_counts.GetValueOrDefault((map, index, faction)) >= MinForce)
                return faction;
        }

        return null;
    }

    private bool OwnsBorderingRegion(string faction, MapId map, int baseIndex)
    {
        if (!TryGetConfig(map, out var config) || baseIndex < 0 || baseIndex >= config.Regions.Count)
            return false;

        var baseBounds = config.Regions[baseIndex].Bounds;

        for (var i = 0; i < config.Regions.Count; i++)
        {
            if (i == baseIndex || GetOwner(map, i) != faction)
                continue;

            // #F14 Add - the bordering ground has to trace back to the attacker's own base
            if (Touches(baseBounds, config.Regions[i].Bounds) && IsConnected(faction, map, i))
                return true;
        }

        return false;
    }

    // #F14 Add - a region can only be planted next to a connected region the faction already holds
    private bool CanPlantHere(string faction, MapId map, WastelandMapConfigPrototype config, int index)
    {
        // the Enclave starts with no home, so the first banner may go anywhere
        if (HomeRegionIndex(map, faction) < 0)
            return NoHomeFactions.Contains(faction); // #Cythisiax Changed - Khans too

        var bounds = config.Regions[index].Bounds;

        for (var i = 0; i < config.Regions.Count; i++)
        {
            if (i == index || GetOwner(map, i) != faction)
                continue;

            if (Touches(bounds, config.Regions[i].Bounds) && IsConnected(faction, map, i))
                return true;
        }

        return false;
    }

    // #F14 Add - the home region, or the Enclave anchor once their first banner is down
    private int HomeRegionIndex(MapId map, string faction)
    {
        if (!TryGetConfig(map, out var config))
            return -1;

        for (var i = 0; i < config.Regions.Count; i++)
        {
            if (config.Regions[i].HomeOf == faction)
                return i;
        }

        // #Cythisiax Changed - every faction without a home uses its own anchor
        return NoHomeFactions.Contains(faction) && _anchors.TryGetValue((map, faction), out var anchor) ? anchor : -1;
    }

    // #F14 Add - walks owned regions outward from the home or anchor
    private bool IsConnected(string faction, MapId map, int index)
    {
        var anchor = HomeRegionIndex(map, faction);
        if (anchor < 0 || !TryGetConfig(map, out var config))
            return false;

        var visited = new HashSet<int> { anchor };
        var queue = new Queue<int>();
        queue.Enqueue(anchor);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current == index)
                return true;

            for (var i = 0; i < config.Regions.Count; i++)
            {
                if (visited.Contains(i) || GetOwner(map, i) != faction)
                    continue;

                if (!Touches(config.Regions[current].Bounds, config.Regions[i].Bounds))
                    continue;

                visited.Add(i);
                queue.Enqueue(i);
            }
        }

        return false;
    }

    private static bool Touches(Box2 a, Box2 b)
    {
        const float margin = 1f;
        return a.Left - margin <= b.Right
            && b.Left - margin <= a.Right
            && a.Bottom - margin <= b.Top
            && b.Bottom - margin <= a.Top;
    }

    private int CountFactionInRegion(string faction, MapId map, WastelandMapConfigPrototype config, int index)
    {
        var count = 0;
        var bounds = config.Regions[index].Bounds;

        var query = EntityQueryEnumerator<ActorComponent, NpcFactionMemberComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out _, out var xform))
        {
            if (xform.MapID != map || !_mobState.IsAlive(uid))
                continue;

            if (!_npcFaction.IsMember(uid, faction))
                continue;

            if (!bounds.Contains(_transform.GetMapCoordinates(uid, xform).Position))
                continue;

            count++;
        }

        return count;
    }

    private string? GetFaction(EntityUid uid)
    {
        // #Cythisiax Added - Rangers count as NCR
        if (_npcFaction.IsMember(uid, "Rangers"))
            return "NCR";

        foreach (var faction in MajorFactions)
        {
            if (_npcFaction.IsMember(uid, faction))
                return faction;
        }

        return null;
    }

    private bool TryGetConfig(MapId mapId, [NotNullWhen(true)] out WastelandMapConfigPrototype? config)
    {
        config = null;
        return _gameMapByMapId.TryGetValue(mapId, out var gameMapId)
            && _prototypeManager.TryIndex(gameMapId, out config)
            && config.Regions.Count > 0;
    }

    private static int FindRegion(WastelandMapConfigPrototype config, Vector2 pos)
    {
        for (var i = 0; i < config.Regions.Count; i++)
        {
            if (config.Regions[i].Bounds.Contains(pos))
                return i;
        }

        return -1;
    }
}
