// #Cythisiax Added - Bunker expansion. People pay caps for their first bunker, then buy more rooms from the
// bunker terminal by flying a camera around their bunker and clicking where the next room goes
using System.Numerics;
using Content.Shared.Interaction.Events;
using Robust.Shared.Serialization;

namespace Content.Shared._f14.Bunkers;

/// <summary>
/// Which rooms a bunker has. Lives on the bunker's grid so it saves with everything else in it.
/// Room 0,0 is the first room. An empty list means an older save that only has the first room.
/// </summary>
[RegisterComponent]
public sealed partial class PersonalBunkerLayoutComponent : Component
{
    [DataField]
    public List<Vector2i> Sections = new();

    /// <summary>Extra floors bought, 1 for upstairs and -1 for downstairs. Each is one room over the first one.</summary>
    [DataField]
    public List<int> Floors = new();
}

/// <summary>A ladder or stairs between floors. Offset is 1 to go up a floor and -1 to go down.</summary>
[RegisterComponent]
public sealed partial class BunkerFloorLinkComponent : Component
{
    [DataField]
    public int Offset = 1;
}

/// <summary>The terminal in the first room, the only place to buy more rooms from.</summary>
[RegisterComponent]
public sealed partial class BunkerTerminalComponent : Component;

/// <summary>On someone while they're flying around picking a spot. Their hands are off everything else meanwhile.</summary>
[RegisterComponent]
public sealed partial class BunkerPlannerUserComponent : Component;

public static class BunkerExpansionRules
{
    /// <summary>What each room costs, in order. The first one is the bunker itself, bought at the hatch.</summary>
    public static readonly int[] Prices = { 5000, 10000, 15000, 20000, 25000 };

    public static int MaxRooms => Prices.Length;

    /// <summary>Rooms are 9 tiles across counting their walls, and side by side rooms share a wall, so they sit 8 apart.</summary>
    public const int Stride = 8;
    public const int Half = 4;

    /// <summary>How far from the first room a new room can go, counted in rooms.</summary>
    public const int Reach = 3;

    /// <summary>Lowest corner tile of a room, walls included. The room covers 9 by 9 tiles from here.</summary>
    public static Vector2i Corner(Vector2i cell) => new(cell.X * Stride - Half, cell.Y * Stride - Half);

    /// <summary>The room a spot on the bunker grid falls in.</summary>
    public static Vector2i CellAt(Vector2 local) => new(
        (int) MathF.Floor((local.X + Half) / Stride),
        (int) MathF.Floor((local.Y + Half) / Stride));

    /// <summary>The first room counts even when an older save never wrote it down.</summary>
    public static List<Vector2i> Owned(PersonalBunkerLayoutComponent? layout)
    {
        var owned = layout == null ? new List<Vector2i>() : new List<Vector2i>(layout.Sections);
        if (!owned.Contains(Vector2i.Zero))
            owned.Insert(0, Vector2i.Zero);
        return owned;
    }

    /// <summary>Empty spots touching a room you already have, close enough to the first room.</summary>
    public static List<Vector2i> Available(List<Vector2i> owned)
    {
        var free = new List<Vector2i>();
        if (owned.Count >= MaxRooms)
            return free;

        foreach (var cell in owned)
        {
            foreach (var step in new[] { Vector2i.Up, Vector2i.Down, Vector2i.Left, Vector2i.Right })
            {
                var next = cell + step;
                if (Math.Abs(next.X) > Reach || Math.Abs(next.Y) > Reach || owned.Contains(next) || free.Contains(next))
                    continue;
                free.Add(next);
            }
        }

        return free;
    }

    /// <summary>What the next room costs, or null when the bunker is full.</summary>
    public static int? NextPrice(int owned) => owned < MaxRooms ? Prices[owned] : null;

    /// <summary>An upstairs or downstairs floor, one room right over or under the first room.</summary>
    public const int FloorPrice = 20000;

    public static bool IsFloorDepth(int depth) => depth is 1 or -1;

    /// <summary>Removing something this soon after buying it gives every cap back, for misclicks.</summary>
    public static readonly TimeSpan FullRefundWindow = TimeSpan.FromMinutes(5);

    /// <summary>After that you get half back.</summary>
    public const int LateRefundPercent = 50;

    public static int Refund(int price, bool recent) => recent ? price : price * LateRefundPercent / 100;

    /// <summary>
    /// What removing a room pays back is based on the newest price tier, not the room picked, so buying cheap rooms
    /// and selling back the dear one gets you nothing. Null for the first room, which never comes off.
    /// </summary>
    public static int? RoomRefundTier(int owned) => owned > 1 ? Prices[owned - 1] : null;

    /// <summary>
    /// A room can come off when it isn't the first one and everything else still joins up to the first room without it.
    /// </summary>
    public static bool CanRemove(List<Vector2i> owned, Vector2i cell)
    {
        if (cell == Vector2i.Zero || !owned.Contains(cell))
            return false;

        var left = owned.Where(c => c != cell).ToHashSet();
        var reached = new HashSet<Vector2i> { Vector2i.Zero };
        var queue = new Queue<Vector2i>();
        queue.Enqueue(Vector2i.Zero);
        while (queue.TryDequeue(out var current))
        {
            foreach (var step in new[] { Vector2i.Up, Vector2i.Down, Vector2i.Left, Vector2i.Right })
            {
                var next = current + step;
                if (left.Contains(next) && reached.Add(next))
                    queue.Enqueue(next);
            }
        }

        return reached.Count == left.Count;
    }

    /// <summary>A tile inside the first room's walls, where a ladder or stairs can go.</summary>
    public static bool IsInsideFirstRoom(Vector2i tile) =>
        Math.Abs(tile.X) < Half && Math.Abs(tile.Y) < Half;
}

[Serializable, NetSerializable]
public enum BunkerTerminalUiKey : byte { Key }

[Serializable, NetSerializable]
public sealed class BunkerTerminalState(int rooms, int maxRooms, int? nextCost, int caps, bool owner, bool canExpand)
    : BoundUserInterfaceState
{
    /// <summary>A room or a floor is still left to buy</summary>
    public readonly bool CanExpand = canExpand;

    public readonly int Rooms = rooms;
    public readonly int MaxRooms = maxRooms;
    public readonly int? NextCost = nextCost;
    public readonly int Caps = caps;
    public readonly bool Owner = owner;
}

/// <summary>The Expand Rooms button.</summary>
[Serializable, NetSerializable]
public sealed class BunkerExpandStartMessage : BoundUserInterfaceMessage;

/// <summary>Tells the client what to draw while flying around. Inactive means the mode is over.</summary>
[Serializable, NetSerializable]
public sealed class BunkerPlannerStateEvent(bool active, NetEntity grid, List<Vector2i> owned, List<Vector2i> available,
    int? nextCost, int caps, int maxRooms, int depth = 0, bool upOwned = false, bool downOwned = false,
    Dictionary<Vector2i, int>? roomRefunds = null, int? floorRefund = null) : EntityEventArgs
{
    /// <summary>Rooms that can come off right now, and what each would pay back</summary>
    public readonly Dictionary<Vector2i, int> RoomRefunds = roomRefunds ?? new();

    /// <summary>What removing the floor being looked at would pay back, null when it can't be removed</summary>
    public readonly int? FloorRefund = floorRefund;

    /// <summary>Which floor you're looking at, 0 is the ground floor</summary>
    public readonly int Depth = depth;
    public readonly bool UpOwned = upOwned;
    public readonly bool DownOwned = downOwned;

    /// <summary>Looking at a floor you don't have yet, so clicks pick where its ladder or stairs go</summary>
    public bool PickingFloor => Depth != 0 && !(Depth > 0 ? UpOwned : DownOwned);

    public readonly bool Active = active;
    public readonly NetEntity Grid = grid;
    public readonly List<Vector2i> Owned = owned;
    public readonly List<Vector2i> Available = available;
    public readonly int? NextCost = nextCost;
    public readonly int Caps = caps;
    public readonly int MaxRooms = maxRooms;
}

[Serializable, NetSerializable]
public sealed class BunkerPlannerBuildRequest(Vector2i cell) : EntityEventArgs
{
    public readonly Vector2i Cell = cell;
}

[Serializable, NetSerializable]
public sealed class BunkerPlannerExitRequest : EntityEventArgs;

/// <summary>Take a room off and get caps back.</summary>
[Serializable, NetSerializable]
public sealed class BunkerPlannerRemoveRoomRequest(Vector2i cell) : EntityEventArgs
{
    public readonly Vector2i Cell = cell;
}

/// <summary>Take the upstairs or downstairs off and get caps back.</summary>
[Serializable, NetSerializable]
public sealed class BunkerPlannerRemoveFloorRequest(int depth) : EntityEventArgs
{
    public readonly int Depth = depth;
}

/// <summary>The Ground floor, Upstairs and Downstairs buttons.</summary>
[Serializable, NetSerializable]
public sealed class BunkerPlannerFloorRequest(int depth) : EntityEventArgs
{
    public readonly int Depth = depth;
}

/// <summary>Buy an upstairs or downstairs floor, with its ladder or stairs on this tile of the first room.</summary>
[Serializable, NetSerializable]
public sealed class BunkerPlannerBuildFloorRequest(int depth, Vector2i tile, bool stairs) : EntityEventArgs
{
    public readonly int Depth = depth;
    public readonly Vector2i Tile = tile;
    public readonly bool Stairs = stairs;
}

public sealed class BunkerPlannerBlockSystem : EntitySystem
{
    public override void Initialize()
    {
        base.Initialize();
        // the body stays put at the terminal while you fly around, so it shouldn't be grabbing things either
        SubscribeLocalEvent<BunkerPlannerUserComponent, InteractionAttemptEvent>(OnInteractionAttempt);
    }

    private void OnInteractionAttempt(Entity<BunkerPlannerUserComponent> ent, ref InteractionAttemptEvent args)
    {
        args.Cancelled = true;
    }
}
