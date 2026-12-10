// #Cythisiax Added - things that can't be kept in a bunker between rounds because they let people stockpile
// an unfair edge. ID cards and access, radio keys and headsets, grenades and throwables, gene injectors and
// event items. They're left out when a bunker saves, and wiped from older saves when a bunker loads.
// Mutated seeds and produce go back to their plain version so rolled chems can't be farmed round after round.
using System.Linq;
using Content.Server.Botany;
using Content.Server.Botany.Components;
using Content.Server.Botany.Systems;
using Content.Server.Nutrition.Components;
using Content.Server.Storage.Components;
using Content.Shared._Misfits.Crafting;
using Content.Shared.Implants.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Paper;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared._f14.Bunkers;
using Content.Shared._Misfits.Genetics.Tools;
using Content.Shared.Access.Components;
using Content.Shared.Ensnaring.Components;
using Content.Shared.Explosion.Components;
using Content.Shared.Explosion.Components.OnTrigger;
using Content.Shared._Misfits.Weapons.Throwable;
using Content.Shared.Item;
using Content.Shared.PDA;
using Content.Shared.Radio.Components;
using Robust.Shared.Placement;
using Robust.Shared.Prototypes;

namespace Content.Server._f14.Bunkers;

public sealed partial class PersonalBunkerSystem
{
    [Dependency] private readonly PlantHolderSystem _plantHolder = default!;
    [Dependency] private readonly IPrototypeManager _bunkerProto = default!;

    private void InitializeBlacklist()
    {
        SubscribeLocalEvent<PlacementEntityEvent>(OnAdminPlaced);
    }

    // any item placed from the admin spawn menu is an event item as far as bunkers care. Furniture and walls
    // admins place aren't items, so fixing up someone's bunker still saves
    private void OnAdminPlaced(PlacementEntityEvent ev)
    {
        if (ev.PlacementEventAction == PlacementEventAction.Create && HasComp<ItemComponent>(ev.EditedEntity))
            EnsureComp<BunkerNoSaveComponent>(ev.EditedEntity);
    }

    // true for anything a bunker should never hold on to
    private bool BannedFromBunker(EntityUid uid)
    {
        if (HasComp<BunkerNoSaveComponent>(uid))
            return true;
        // ID cards and PDAs, plus any carried item that opens doors
        if (HasComp<IdCardComponent>(uid) || HasComp<PdaComponent>(uid)
            || (HasComp<AccessComponent>(uid) && HasComp<ItemComponent>(uid)))
            return true;
        // radio keys, headsets and anything else that holds radio keys
        if (HasComp<EncryptionKeyComponent>(uid) || HasComp<HeadsetComponent>(uid)
            || (HasComp<EncryptionKeyHolderComponent>(uid) && HasComp<ItemComponent>(uid)))
            return true;
        // grenades, bombs, molotovs and bolas you can carry. Explosive on its own is also on power cells and gas
        // tanks, so this goes by what arms or sets them off. Throwing knives and stars carry BunkerNoSave in their yaml
        if (HasComp<ItemComponent>(uid) && (HasComp<OnUseTimerTriggerComponent>(uid) || HasComp<ExplodeOnTriggerComponent>(uid)
            || HasComp<ImpactGrenadeComponent>(uid) || HasComp<EnsnaringComponent>(uid)))
            return true;
        // gene injectors keep their gene, so they could be printed in bulk and stored
        if (HasComp<MutatorComponent>(uid))
            return true;
        // #Cythisiax Added - pt3. loose bullets, magazines, ammo boxes and speed loaders. Guns keep their own
        // ammo part until they turn into displays, so those are left alone. Coconuts count as ammo too, so food is skipped
        if ((HasComp<CartridgeAmmoComponent>(uid) && !HasComp<FoodComponent>(uid))
            || (HasComp<BallisticAmmoProviderComponent>(uid) && HasComp<ItemComponent>(uid) && !HasComp<GunComponent>(uid)))
            return true;
        // implanters for combat upgrades, crafting blueprints and stamps that could forge papers
        if (HasComp<ImplanterComponent>(uid) || HasComp<BlueprintComponent>(uid) || HasComp<StampComponent>(uid))
            return true;
        // sealed kits that open into weapons or armor, which would skip the display rule
        if (TryComp<SpawnItemsOnUseComponent>(uid, out var kit) && KitHoldsGear(kit))
            return true;
        return IsCombatMob(uid);
    }

    // #Cythisiax Added - pt3. how hard a living mob is. Pets like faction dogs, brahmin and cats stay, anything
    // past a dog's bite or health like deathclaws, yao guai, super mutants or gun robots is left out. Bodies still save
    private const float CombatMobBite = 20f;
    private const float CombatMobHealth = 150f;

    private bool IsCombatMob(EntityUid uid)
    {
        if (!TryComp<MobStateComponent>(uid, out var state) || state.CurrentState == MobState.Dead)
            return false;
        if (HasComp<GunComponent>(uid))
            return true;
        if (TryComp<MeleeWeaponComponent>(uid, out var bite) && bite.Damage.GetTotal() > CombatMobBite)
            return true;
        if (TryComp<MobThresholdsComponent>(uid, out var thresholds))
            foreach (var (health, at) in thresholds.Thresholds)
                if (at == MobState.Critical && health > CombatMobHealth)
                    return true;
        return false;
    }

    // which kit types hand out real weapons or armor, worked out once per kit
    private readonly Dictionary<string, bool> _kitHoldsGear = new();
    private static readonly string[] GearParts = { "Gun", "Armor", "PowerArmorIntegrity" };

    private bool KitHoldsGear(SpawnItemsOnUseComponent kit)
    {
        foreach (var entry in kit.Items)
        {
            if (entry.PrototypeId is not { } id)
                continue;
            if (!_kitHoldsGear.TryGetValue(id, out var gear))
            {
                gear = _bunkerProto.TryIndex<EntityPrototype>(id, out var proto)
                    && (GearParts.Any(proto.Components.ContainsKey)
                        || (proto.Components.ContainsKey("MeleeWeapon") && !proto.Components.ContainsKey("Tool")));
                _kitHoldsGear[id] = gear;
            }
            if (gear)
                return true;
        }
        return false;
    }

    // true if the thing or anything it sits inside is banned, so a headset in a backpack is left out too
    private bool BannedOrInsideBanned(EntityUid uid, EntityUid grid)
    {
        var current = uid;
        for (var depth = 0; depth < 128 && current.IsValid() && current != grid; depth++)
        {
            if (BannedFromBunker(current))
                return true;
            current = Transform(current).ParentUid;
        }
        return false;
    }

    // runs on everything a bunker just loaded. Wipes banned things older saves still have and
    // turns mutated plants back into the normal kind
    private void ScrubLoaded(List<EntityUid> loaded)
    {
        var wiped = 0;
        foreach (var uid in loaded)
        {
            if (TerminatingOrDeleted(uid))
                continue;
            if (BannedFromBunker(uid))
            {
                QueueDel(uid);
                wiped++;
                continue;
            }
            if (TryComp<SeedComponent>(uid, out var seed) && seed.Seed != null)
            {
                if (seed.SeedId == null) { QueueDel(uid); continue; }
                seed.Seed = null;
            }
            if (TryComp<ProduceComponent>(uid, out var produce) && produce.Seed != null)
            {
                if (produce.SeedId == null) { QueueDel(uid); continue; }
                produce.Seed = null;
            }
            // a tray growing a changed plant goes back to the plain plant of the same name. A brand new
            // kind made by crossing has no plain version, so that one gets pulled up
            if (TryComp<PlantHolderComponent>(uid, out var tray) && tray.Seed is { Unique: true } grown)
            {
                var plain = _bunkerProto.EnumeratePrototypes<SeedPrototype>().FirstOrDefault(p => p.Name == grown.Name);
                if (plain != null)
                    tray.Seed = plain;
                else
                    _plantHolder.RemovePlant(uid, tray);
            }
        }
        if (wiped > 0)
            Log.Info($"Removed {wiped} banned items from a loaded bunker.");
    }
}
