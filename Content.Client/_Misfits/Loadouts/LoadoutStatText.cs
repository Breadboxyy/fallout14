// #Cythisiax Added - stats for the loadout hover box, so you can see what armor blocks and what a weapon does
// before picking it. Everything is read off the preview item the loadout screen already spawns.
using System.Linq;
using System.Text;
using Content.Shared.Armor;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Prototypes;

namespace Content.Client._Misfits.Loadouts;

public static class LoadoutStatText
{
    // the slot guns keep their magazine in
    private const string MagazineSlot = "gun_magazine";

    /// <summary>
    /// Builds the stat lines for one loadout item, or an empty string if it has nothing worth showing.
    /// </summary>
    public static string Build(EntityUid item, IEntityManager entities, IPrototypeManager prototypes)
    {
        var text = new StringBuilder();
        AddArmor(item, entities, prototypes, text);
        AddGun(item, entities, prototypes, text);
        AddMelee(item, entities, prototypes, text);
        return text.ToString();
    }

    // how much of each damage type the armor takes off, plus any flat amount
    private static void AddArmor(EntityUid item, IEntityManager entities, IPrototypeManager prototypes, StringBuilder text)
    {
        if (!entities.TryGetComponent<ArmorComponent>(item, out var armor) || armor.Modifiers == null)
            return;

        var lines = new List<string>();
        foreach (var (type, coefficient) in armor.Modifiers.Coefficients.OrderBy(pair => pair.Key.Id))
        {
            var percent = (int) MathF.Round((1f - coefficient) * 100f);
            if (percent == 0)
                continue;

            lines.Add(Loc.GetString("loadout-stats-armor-percent",
                ("type", TypeName(type, prototypes)), ("percent", percent)));
        }

        foreach (var (type, flat) in armor.Modifiers.FlatReduction.OrderBy(pair => pair.Key.Id))
        {
            if (flat == 0f)
                continue;

            lines.Add(Loc.GetString("loadout-stats-armor-flat",
                ("type", TypeName(type, prototypes)), ("amount", flat)));
        }

        if (lines.Count == 0)
            return;

        text.Append('\n').Append(Loc.GetString("loadout-stats-armor-header"));
        foreach (var line in lines)
            text.Append('\n').Append(line);
    }

    // fire rate, how many rounds it holds and what one shot does
    private static void AddGun(EntityUid item, IEntityManager entities, IPrototypeManager prototypes, StringBuilder text)
    {
        if (!entities.TryGetComponent<GunComponent>(item, out var gun))
            return;

        text.Append('\n').Append(Loc.GetString("loadout-stats-gun-header"));
        text.Append('\n').Append(Loc.GetString("loadout-stats-fire-rate", ("rate", MathF.Round(gun.FireRate, 1))));

        var factory = entities.ComponentFactory;
        DamageSpecifier? shot = null;
        int? capacity = null;

        if (entities.TryGetComponent<BallisticAmmoProviderComponent>(item, out var ballistic))
        {
            // revolvers, shotguns and other guns that load rounds straight in
            capacity = ballistic.Capacity;
            shot = CartridgeDamage(ballistic.Proto, prototypes, factory);
        }
        else if (entities.TryGetComponent<ItemSlotsComponent>(item, out var slots)
                 && ReadSlots(slots).TryGetValue(MagazineSlot, out var slot)
                 && slot.StartingItem is { } magazineId
                 && prototypes.TryIndex(magazineId, out var magazine)
                 && magazine.TryGetComponent<BallisticAmmoProviderComponent>(out var magazineAmmo, factory))
        {
            // guns that take a magazine, read off the magazine it comes with
            capacity = magazineAmmo.Capacity;
            shot = CartridgeDamage(magazineAmmo.Proto, prototypes, factory);
        }
        else if (entities.TryGetComponent<HitscanBatteryAmmoProviderComponent>(item, out var hitscan)
                 && prototypes.TryIndex(hitscan.Prototype, out var beam))
        {
            // laser style guns
            shot = beam.Damage;
        }
        else if (entities.TryGetComponent<ProjectileBatteryAmmoProviderComponent>(item, out var bolt))
        {
            // plasma style guns that shoot a projectile off a battery
            shot = ProjectileDamage(bolt.Prototype, prototypes, factory);
        }

        if (capacity is { } rounds)
            text.Append('\n').Append(Loc.GetString("loadout-stats-capacity", ("rounds", rounds)));

        if (shot != null && shot.GetTotal() > 0)
            text.Append('\n').Append(Loc.GetString("loadout-stats-shot-damage", ("damage", DamageText(shot, prototypes))));
    }

    // the slot list can only be read from out here, so grab it first and look things up in the copy we hold
    private static Dictionary<string, ItemSlot> ReadSlots(ItemSlotsComponent slots)
    {
        var list = slots.Slots;
        return list;
    }

    // hit damage and swings per second
    private static void AddMelee(EntityUid item, IEntityManager entities, IPrototypeManager prototypes, StringBuilder text)
    {
        if (!entities.TryGetComponent<MeleeWeaponComponent>(item, out var melee) || melee.Damage == null
            || melee.Damage.GetTotal() <= 0)
            return;

        text.Append('\n').Append(Loc.GetString("loadout-stats-melee-header"));
        text.Append('\n').Append(Loc.GetString("loadout-stats-melee-damage", ("damage", DamageText(melee.Damage, prototypes))));
        text.Append('\n').Append(Loc.GetString("loadout-stats-attack-rate", ("rate", MathF.Round(melee.AttackRate, 2))));
    }

    // a round's bullet damage, by way of the cartridge it fires
    private static DamageSpecifier? CartridgeDamage(EntProtoId? cartridgeId, IPrototypeManager prototypes, IComponentFactory factory)
    {
        if (cartridgeId is not { } id
            || !prototypes.TryIndex(id, out var cartridge)
            || !cartridge.TryGetComponent<CartridgeAmmoComponent>(out var ammo, factory))
            return null;

        return ProjectileDamage(ammo.Prototype, prototypes, factory);
    }

    private static DamageSpecifier? ProjectileDamage(string projectileId, IPrototypeManager prototypes, IComponentFactory factory)
    {
        if (!prototypes.TryIndex<EntityPrototype>(projectileId, out var projectile)
            || !projectile.TryGetComponent<ProjectileComponent>(out var bullet, factory))
            return null;

        return bullet.Damage;
    }

    // "12 Piercing, 3 Heat" style list
    private static string DamageText(DamageSpecifier damage, IPrototypeManager prototypes)
    {
        return string.Join(", ", damage.DamageDict
            .Where(pair => pair.Value > 0)
            .OrderByDescending(pair => pair.Value)
            .Select(pair => $"{pair.Value} {TypeName(pair.Key, prototypes)}"));
    }

    private static string TypeName(string type, IPrototypeManager prototypes)
    {
        return prototypes.TryIndex<DamageTypePrototype>(type, out var proto) ? proto.LocalizedName : type;
    }
}
