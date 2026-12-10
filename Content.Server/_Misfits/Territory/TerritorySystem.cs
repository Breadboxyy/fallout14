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
/// region and drops the states to where they belong. Banner capture circles are checked every second.
/// #Cythisiax Changed - captures run on the circle around the banner now, see UpdateCaptures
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

    // #Cythisiax Added - a placed banner draws a circle this many tiles out. Your faction holds it with 3 or more
    // inside for the full capture time. Dropping below 3 starts the timer over, enemies matching you pause it
    public const float CaptureRadius = 9f;
    private const float HoldTick = 1f;
    private static readonly TimeSpan HoldStep = TimeSpan.FromSeconds(HoldTick);

    // #Cythisiax Added - a banner nobody stands at for this long gives up, so one person can't lock an area forever
    private static readonly TimeSpan AbandonTime = TimeSpan.FromMinutes(5);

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
        // #Cythisiax Changed - how long the faction has held the circle so far, and how long it has stood empty
        public TimeSpan Held;
        public TimeSpan Empty;
        // #Cythisiax Added - enemies in the banner circle match the holders, so the area shows grey
        public bool Fought;
    }

    private readonly Dictionary<(MapId Map, int Index), Region> _regions = new();
    private readonly Dictionary<EntityUid, (MapId Map, int Index)> _banners = new();

    private readonly Dictionary<MapId, string> _gameMapByMapId = new();
    private readonly Dictionary<(MapId Map, int Index, string Faction), int> _counts = new();

    // #F14 Add - the Enclave has no home region. Their first banner becomes the anchor they chain from.
    // #Cythisiax Changed - kept per faction now so the Great Khans get an anchor of their own
    private readonly Dictionary<(MapId Map, string Faction), int> _anchors = new();

    private float _accumulator;
    private float _holdAccumulator; // #Cythisiax Added
    private float _noticeAccumulator;

    // what each player was last told they were standing in, so the warning only fires on entry
    private readonly Dictionary<EntityUid, string?> _lastTerritoryNotice = new();

    // #Cythisiax Added - when each player was last warned about each faction. Walking along a border flipped
    // them in and out and spammed the warning, so the same faction only warns you once every few minutes
    private readonly Dictionary<(EntityUid, string), TimeSpan> _territoryNoticeSent = new();
    private static readonly TimeSpan TerritoryNoticeCooldown = TimeSpan.FromMinutes(5);

    // #Cythisiax Added - same idea for leaving, so you also know when you are back out of someone's ground
    private readonly Dictionary<(EntityUid, string), TimeSpan> _territoryLeaveSent = new();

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
        _counts.Clear();
        _anchors.Clear();
        _lastTerritoryNotice.Clear();
        _territoryNoticeSent.Clear(); // #Cythisiax Added
        _territoryLeaveSent.Clear(); // #Cythisiax Added
        _gameMapByMapId.Clear();
        Version++;
    }

    private void OnMapLoad(PostGameMapLoad ev)
    {
        _gameMapByMapId[ev.Map] = ev.GameMap.ID;

        // #Cythisiax Changed - flags the mappers placed no longer start captures here. They are decoration,
        // only banners players place during the round claim ground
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

        // #Cythisiax Added - banner circles are checked every second so the capture bar moves smoothly
        _holdAccumulator += frameTime;
        if (_holdAccumulator >= HoldTick)
        {
            _holdAccumulator -= HoldTick;
            UpdateCaptures();
        }

        if (_accumulator < ScanInterval)
            return;

        _accumulator = 0f;
        Scan();
        Version++;
    }

    // ---------------------------------------------------------------- public reads

    public TerritoryState GetState(MapId map, int index)
    {
        return _regions.TryGetValue((map, index), out var region) ? region.State : TerritoryState.Neutral;
    }

    // #Cythisiax Added - grey and striped on the war map. Either a held area with enemies in it, or a banner
    // capture with enemies in its circle
    public bool IsContested(MapId map, int index)
    {
        return _regions.TryGetValue((map, index), out var region)
            && (region.State == TerritoryState.Contested || region.State == TerritoryState.Contesting && region.Fought);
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
            TerritoryState.Contested => TerritoryColors.Contested, // #Cythisiax Changed - darker grey, light grey vanished on the sand
            // #Cythisiax Changed - a capture being fought over shows the contested grey too
            TerritoryState.Contesting => _regions.TryGetValue((map, index), out var region)
                ? region.Fought ? TerritoryColors.Contested : palette.GetValueOrDefault(region.Claimant ?? string.Empty, Color.White)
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

            var now = _timing.CurTime;

            // #Cythisiax Added - one line when you walk back out of another faction's ground
            if (last != null && owner != last
                && (!_territoryLeaveSent.TryGetValue((uid, last), out var leftAt) || now >= leftAt + TerritoryNoticeCooldown))
            {
                _territoryLeaveSent[(uid, last)] = now;
                _chat.DispatchServerMessage(actor.PlayerSession,
                    Loc.GetString("territory-leave-notice", ("faction", FactionName(last))));
            }

            if (owner == null || owner == last)
                continue;

            // #Cythisiax Added - already warned about this faction a moment ago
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

    // #Cythisiax Added - runs every second for each banner circle. 3 or more of the faction inside fills the
    // timer, fewer starts it over, enemies matching them pause it. A full timer takes the area
    private void UpdateCaptures()
    {
        foreach (var ((map, index), region) in _regions)
        {
            if (region.State != TerritoryState.Contesting || region.Claimant is not { } faction)
                continue;

            if (region.Banner == EntityUid.Invalid || TerminatingOrDeleted(region.Banner))
            {
                Reset(map, index, region);
                continue;
            }

            var bannerXform = Transform(region.Banner);
            var center = _transform.GetMapCoordinates(region.Banner, bannerXform);
            CountAround(center, faction, out var friends, out var enemies);

            TerritoryCaptureStatus status;
            if (friends < MinForce)
            {
                region.Held = TimeSpan.Zero;
                status = TerritoryCaptureStatus.Short;
            }
            else if (enemies >= friends)
            {
                status = TerritoryCaptureStatus.Paused;
            }
            else
            {
                region.Held += HoldStep;
                status = TerritoryCaptureStatus.Holding;
            }

            region.Empty = friends == 0 ? region.Empty + HoldStep : TimeSpan.Zero;

            // #Cythisiax Added - flip the map area grey while the circle is being fought over
            var fought = status == TerritoryCaptureStatus.Paused;
            if (fought != region.Fought)
            {
                region.Fought = fought;
                Version++;
            }

            if (!TryGetConfig(map, out var config) || index >= config.Regions.Count)
                continue;

            var areaName = config.Regions[index].Name;

            if (region.Empty >= AbandonTime)
            {
                _popup.PopupEntity(Loc.GetString("territory-capture-abandoned"), region.Banner, PopupType.MediumCaution);
                TellFaction(faction, Loc.GetString("territory-radio-abandoned", ("area", areaName)));
                var abandoned = region.Banner;
                RemComp<TerritoryCaptureComponent>(abandoned);
                _banners.Remove(abandoned);
                Reset(map, index, region);
                continue;
            }

            if (region.Held >= CaptureTime)
            {
                region.Owner = faction;
                region.State = TerritoryState.Captured;
                region.Held = TimeSpan.Zero;
                region.Empty = TimeSpan.Zero;
                region.Fought = false;
                RemComp<TerritoryCaptureComponent>(region.Banner);
                TellFaction(faction, Loc.GetString("territory-radio-captured", ("faction", FactionName(faction)), ("area", areaName)));
                Version++;
                continue;
            }

            if (!TryComp<TerritoryCaptureComponent>(region.Banner, out var capture))
                continue;

            capture.Progress = (float) (region.Held.TotalSeconds / CaptureTime.TotalSeconds);
            capture.Count = friends;
            capture.Status = status;
            Dirty(region.Banner, capture);
        }
    }

    // #Cythisiax Added - counts who stands inside a banner circle. Same rules as the area count, alive, not cuffed
    // and not stealthed. Enemies are anyone from another faction that can hold ground
    private void CountAround(MapCoordinates center, string faction, out int friends, out int enemies)
    {
        friends = 0;
        enemies = 0;
        const float rangeSquared = CaptureRadius * CaptureRadius;

        var query = EntityQueryEnumerator<ActorComponent, NpcFactionMemberComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out _, out var xform))
        {
            if (xform.MapID != center.MapId || !_mobState.IsAlive(uid))
                continue;

            if (TryComp<CuffableComponent>(uid, out var cuffs) && cuffs.CuffedHandCount > 0)
                continue;

            if (HasComp<StealthBoyActiveComponent>(uid))
                continue;

            if ((_transform.GetMapCoordinates(uid, xform).Position - center.Position).LengthSquared() > rangeSquared)
                continue;

            var theirs = GetFaction(uid);
            if (theirs == null)
                continue;

            if (theirs == faction)
                friends++;
            else
                enemies++;
        }
    }

    // #Cythisiax Added - a chat line to every online member of a faction, like a radio call
    private void TellFaction(string faction, string message)
    {
        var query = EntityQueryEnumerator<ActorComponent, NpcFactionMemberComponent>();
        while (query.MoveNext(out var uid, out var actor, out _))
        {
            if (GetFaction(uid) == faction)
                _chat.DispatchServerMessage(actor.PlayerSession, message);
        }
    }

    // ---------------------------------------------------------------- banners

    // #Cythisiax Changed - a banner placed during the round either starts a capture circle right away or says
    // why it won't count. Mapped flags spawn before the map is known and stay decoration
    private void OnBannerStartup(Entity<TerritoryBannerComponent> ent, ref ComponentStartup args)
    {
        if (!TryGetConfig(Transform(ent).MapID, out _))
            return;

        if (TryStartCapture(ent) is { } reason)
            _popup.PopupEntity(reason, ent, PopupType.MediumCaution);
    }

    /// <summary>
    /// Starts a capture circle on this banner, or returns the reason it can't.
    /// </summary>
    // #Cythisiax Changed - no longer needs 3 people to start. The circle goes up and the timer only runs while
    // 3 or more stand in it. Every rule that stops a banner now gives a reason
    private string? TryStartCapture(Entity<TerritoryBannerComponent> ent)
    {
        var faction = ent.Comp.Faction;
        if (Array.IndexOf(MajorFactions, faction) < 0)
            return null;

        var xform = Transform(ent);
        if (!TryGetConfig(xform.MapID, out var config))
            return null;

        var index = FindRegion(config, _transform.GetMapCoordinates(ent, xform).Position);
        if (index < 0)
            return Loc.GetString("territory-banner-no-area");

        var region = GetOrCreateRegion(xform.MapID, index);
        var home = BaseFactionOf(xform.MapID, index);

        if (home != null && home != faction)
            return Loc.GetString("territory-banner-base", ("faction", FactionName(home)));

        if (region.Owner == faction || home == faction)
            return Loc.GetString("territory-banner-own");

        if (region.State is TerritoryState.Contesting)
            return Loc.GetString("territory-banner-already-here");

        if ((region.State is TerritoryState.Captured or TerritoryState.Contested) && region.Owner != null)
            return Loc.GetString("territory-banner-held", ("faction", FactionName(region.Owner)));

        // #F14 Add - banners go next to ground you already hold, except the Enclave's very first one
        if (!CanPlantHere(faction, xform.MapID, config, index))
            return Loc.GetString("territory-banner-not-touching", ("faction", FactionName(faction)));

        // the Enclave's first banner is the base connection for everything they take after it
        // #Cythisiax Changed - same for the Great Khans
        if (NoHomeFactions.Contains(faction) && !_anchors.ContainsKey((xform.MapID, faction)))
            _anchors[(xform.MapID, faction)] = index;

        region.State = TerritoryState.Contesting;
        region.Claimant = faction;
        region.Banner = ent;
        region.Held = TimeSpan.Zero;
        region.Empty = TimeSpan.Zero;
        _banners[ent] = (xform.MapID, index);
        Version++;

        // #Cythisiax Added - the circle and capture bar everyone sees
        var capture = EnsureComp<TerritoryCaptureComponent>(ent);
        capture.Radius = CaptureRadius;
        capture.Color = config.FactionColors.GetValueOrDefault(faction, Color.White);
        capture.Needed = MinForce;
        capture.FactionName = FactionName(faction);
        capture.Progress = 0f;
        capture.Count = 0;
        capture.Status = TerritoryCaptureStatus.Short;
        Dirty(ent, capture);

        var areaName = config.Regions[index].Name;
        _popup.PopupEntity(Loc.GetString("territory-capture-started", ("needed", MinForce), ("faction", FactionName(faction)),
            ("minutes", (int) CaptureTime.TotalMinutes)), ent, PopupType.Medium);
        TellFaction(faction, Loc.GetString("territory-radio-started", ("faction", FactionName(faction)), ("area", areaName)));
        return null;
    }

    private void OnBannerShutdown(Entity<TerritoryBannerComponent> ent, ref ComponentShutdown args)
    {
        if (!_banners.Remove(ent, out var key))
            return;

        if (!_regions.TryGetValue(key, out var region))
            return;

        if (region.Banner != ent.Owner)
            return;

        // #Cythisiax Added - let the faction know their capture fell
        if (region.State == TerritoryState.Contesting && region.Claimant is { } claimant
            && TryGetConfig(key.Map, out var config) && key.Index < config.Regions.Count)
        {
            TellFaction(claimant, Loc.GetString("territory-radio-broken", ("area", config.Regions[key.Index].Name)));
        }

        Reset(key.Map, key.Index, region);
    }

    private void Reset(MapId map, int index, Region region)
    {
        region.State = TerritoryState.Neutral;
        region.Owner = null;
        region.Claimant = null;
        region.Banner = EntityUid.Invalid;
        region.Held = TimeSpan.Zero; // #Cythisiax Changed
        region.Empty = TimeSpan.Zero;
        region.Fought = false;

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
