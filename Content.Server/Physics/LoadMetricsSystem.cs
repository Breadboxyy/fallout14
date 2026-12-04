// #Cythisiax Added - counts what keeps the server busy (moving physics objects and awake mobs) for the Grafana dashboard.
using System.Linq;
using Content.Server.NPC.HTN;
using Content.Shared.NPC;
using Prometheus;
using Robust.Server.DataMetrics;
using Robust.Shared.Physics.Systems;

namespace Content.Server.Physics;

/// <summary>
/// Physics only costs time for things that are moving or haven't settled yet, and mobs only cost
/// time while they're awake. This tells Grafana how many of each there are, and which kinds of
/// things there are the most of, so we can see what's eating the tick instead of guessing.
/// Only runs when Prometheus asks for numbers (about every 15 seconds), not every tick.
/// </summary>
public sealed class LoadMetricsSystem : EntitySystem
{
    [Dependency] private readonly IMetricsManager _metrics = default!;
    [Dependency] private readonly SharedPhysicsSystem _physics = default!;

    // how many kinds of thing to list by name, the rest just count toward the totals
    private const int TopKinds = 15;

    private static readonly Gauge AwakeBodies = Metrics.CreateGauge(
        "ss14_physics_awake_bodies",
        "Physics objects that are moving or haven't gone to sleep yet.");

    private static readonly Gauge AwakeBodiesByKind = Metrics.CreateGauge(
        "ss14_physics_awake_bodies_by_kind",
        "Awake physics objects for the most common kinds of thing.",
        "kind");

    private static readonly Gauge NpcCount = Metrics.CreateGauge(
        "ss14_npc_count",
        "Mobs run by the AI, split into awake and asleep.",
        "state");

    private static readonly Gauge AwakeNpcsByKind = Metrics.CreateGauge(
        "ss14_npc_awake_by_kind",
        "Awake AI mobs for the most common kinds of mob.",
        "kind");

    // remembers which names we listed last time so ones that dropped out get cleared
    private readonly HashSet<string> _shownBodyKinds = new();
    private readonly HashSet<string> _shownNpcKinds = new();
    private readonly Dictionary<string, int> _tally = new();

    public override void Initialize()
    {
        base.Initialize();
        _metrics.UpdateMetrics += UpdateLoadMetrics;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _metrics.UpdateMetrics -= UpdateLoadMetrics;
    }

    private void UpdateLoadMetrics()
    {
        // physics objects that are awake right now
        _tally.Clear();
        foreach (var body in _physics.AwakeBodies)
        {
            Bump(KindOf(body.Owner));
        }
        AwakeBodies.Set(_physics.AwakeBodies.Count);
        Publish(AwakeBodiesByKind, _shownBodyKinds);

        // AI mobs, awake ones have ActiveNPCComponent
        var total = 0;
        var htnQuery = EntityQueryEnumerator<HTNComponent>();
        while (htnQuery.MoveNext(out _, out _))
        {
            total++;
        }

        _tally.Clear();
        var awake = 0;
        var activeQuery = EntityQueryEnumerator<ActiveNPCComponent>();
        while (activeQuery.MoveNext(out var uid, out _))
        {
            awake++;
            Bump(KindOf(uid));
        }

        NpcCount.WithLabels("awake").Set(awake);
        NpcCount.WithLabels("asleep").Set(Math.Max(0, total - awake));
        Publish(AwakeNpcsByKind, _shownNpcKinds);
    }

    private string KindOf(EntityUid uid)
    {
        return MetaData(uid).EntityPrototype?.ID ?? "(no prototype)";
    }

    private void Bump(string kind)
    {
        _tally[kind] = _tally.GetValueOrDefault(kind) + 1;
    }

    // puts the biggest few kinds on the graph and takes off any that aren't in the top anymore
    private void Publish(Gauge gauge, HashSet<string> shown)
    {
        var top = _tally.OrderByDescending(kv => kv.Value).Take(TopKinds).ToList();

        foreach (var old in shown)
        {
            if (top.All(kv => kv.Key != old))
                gauge.RemoveLabelled(old);
        }

        shown.Clear();
        foreach (var (kind, count) in top)
        {
            gauge.WithLabels(kind).Set(count);
            shown.Add(kind);
        }
    }
}
