// #Cythisiax Added - turns settings down a step at a time when the server can't keep up, and back up when it calms down.
using Content.Shared._Misfits.CCVar;
using Prometheus;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;

namespace Content.Server.Physics;

/// <summary>
/// Watches how long each tick takes. If it stays close to the 33 ms limit, it turns one thing down.
/// If it stays well under for a few minutes, it turns the last thing back up.
///
/// The steps, from least to most noticeable, are
///   1. physics runs once per tick instead of twice
///   2. mob AI re-plans 3 times a second instead of 5
///   3. mobs wake at 75% of their normal distance
///   4. mob AI re-plans twice a second and mobs wake at 60% distance
/// #Cythisiax Changed - none of the steps are on by default now (governor.max_level 0), since step 1 made bullets skip through people.
/// It still watches and reports tick time. The steps are there if we ever need them.
///
/// Everything goes back to what the config had when the governor is turned off. None of it is saved,
/// so a restart always starts from the config again.
/// Turn it off with governor.enabled false if you want to set these by hand.
/// </summary>
public sealed class LoadGovernorSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _cfg = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    // how often we take a reading
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(5);

    // this is the engine's own "how long did the tick take" timer, the same one Grafana shows
    private static readonly Histogram TickTime = Metrics.CreateHistogram(
        "robust_game_loop_frametime",
        "Histogram of frametimes in ms",
        new HistogramConfiguration
        {
            Buckets = Histogram.ExponentialBuckets(.001, 1.5, 10)
        });

    private static readonly Gauge LevelGauge = Metrics.CreateGauge(
        "ss14_load_governor_level",
        "How many steps the load governor has turned things down. 0 is normal.");

    private static readonly Gauge AverageGauge = Metrics.CreateGauge(
        "ss14_load_governor_tick_ms",
        "Average time per tick over the last reading, as the load governor sees it.");

    private sealed record Step(int PhysicsTickrate, float ReplanRate, float WakeScale);

    // what the config had before we touched anything
    private int _basePhysics;
    private float _baseReplan;
    private float _baseWake;
    private bool _haveBase;

    private bool _enabled;
    private float _highMs;
    private float _lowMs;
    private float _stepDownSeconds;
    private float _stepUpSeconds;
    private int _maxLevel;

    private int _level;
    private TimeSpan _nextSample;
    private TimeSpan _lastChange;
    private double _lastSum;
    private long _lastCount;

    // rolling run of readings that were too busy or calm
    private float _busyFor;
    private float _calmFor;

    public override void Initialize()
    {
        base.Initialize();

        Subs.CVar(_cfg, LoadGovernorCVars.Enabled, OnEnabledChanged, true);
        Subs.CVar(_cfg, LoadGovernorCVars.HighMs, v => _highMs = v, true);
        Subs.CVar(_cfg, LoadGovernorCVars.LowMs, v => _lowMs = v, true);
        Subs.CVar(_cfg, LoadGovernorCVars.StepDownSeconds, v => _stepDownSeconds = v, true);
        Subs.CVar(_cfg, LoadGovernorCVars.StepUpSeconds, v => _stepUpSeconds = v, true);
        Subs.CVar(_cfg, LoadGovernorCVars.MaxLevel, v => _maxLevel = Math.Clamp(v, 0, 4), true);
    }

    private void OnEnabledChanged(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
            SetLevel(0, "governor turned off");
    }

    private void TakeBaseline()
    {
        if (_haveBase)
            return;

        _basePhysics = _cfg.GetCVar(CVars.TargetMinimumTickrate);
        _baseReplan = _cfg.GetCVar(PerformanceCVars.HTNReplanRate);
        _baseWake = _cfg.GetCVar(LoadGovernorCVars.NpcWakeRangeScale);
        _haveBase = true;
    }

    // what each level should look like, built from the config's own values
    private Step StepFor(int level)
    {
        var tickrate = _cfg.GetCVar(CVars.NetTickrate);
        return level switch
        {
            <= 0 => new Step(_basePhysics, _baseReplan, _baseWake),
            1 => new Step(Math.Min(_basePhysics, tickrate), _baseReplan, _baseWake),
            2 => new Step(Math.Min(_basePhysics, tickrate), Math.Min(_baseReplan, 3f), _baseWake),
            3 => new Step(Math.Min(_basePhysics, tickrate), Math.Min(_baseReplan, 3f), Math.Min(_baseWake, 0.75f)),
            _ => new Step(Math.Min(_basePhysics, tickrate), Math.Min(_baseReplan, 2f), Math.Min(_baseWake, 0.6f)),
        };
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var now = _timing.RealTime;
        if (now < _nextSample)
            return;
        _nextSample = now + SampleEvery;

        // average tick time since the last reading
        var sum = TickTime.Sum;
        var count = TickTime.Count;
        var ticks = count - _lastCount;
        var seconds = sum - _lastSum;
        _lastSum = sum;
        _lastCount = count;

        if (ticks <= 0)
            return;

        var avgMs = (float) (seconds / ticks * 1000.0);
        AverageGauge.Set(avgMs);

        if (!_enabled)
            return;

        TakeBaseline();

        // a reading with way fewer ticks than normal is a map load or a hitch, not steady load, so skip it
        var expected = SampleEvery.TotalSeconds * _cfg.GetCVar(CVars.NetTickrate);
        if (ticks < expected * 0.5)
        {
            _busyFor = 0;
            _calmFor = 0;
            return;
        }

        var step = (float) SampleEvery.TotalSeconds;
        if (avgMs > _highMs)
        {
            _busyFor += step;
            _calmFor = 0;
        }
        else if (avgMs < _lowMs)
        {
            _calmFor += step;
            _busyFor = 0;
        }
        else
        {
            // in between, hold where we are
            _busyFor = 0;
            _calmFor = 0;
        }

        // give the last change time to show up before judging again
        if (now - _lastChange < TimeSpan.FromSeconds(_stepDownSeconds))
            return;

        if (_busyFor >= _stepDownSeconds && _level < _maxLevel)
        {
            SetLevel(_level + 1, $"ticks averaging {avgMs:F1} ms for {_busyFor:F0}s");
        }
        else if (_calmFor >= _stepUpSeconds && _level > 0)
        {
            SetLevel(_level - 1, $"ticks averaging {avgMs:F1} ms for {_calmFor:F0}s");
        }
        else if (_level > _maxLevel)
        {
            SetLevel(_maxLevel, "max level lowered");
        }
    }

    private void SetLevel(int level, string why)
    {
        if (!_haveBase)
        {
            LevelGauge.Set(0);
            return;
        }

        level = Math.Max(0, level);
        if (level == _level)
            return;

        var step = StepFor(level);
        _cfg.SetCVar(CVars.TargetMinimumTickrate, step.PhysicsTickrate);
        _cfg.SetCVar(PerformanceCVars.HTNReplanRate, step.ReplanRate);
        _cfg.SetCVar(LoadGovernorCVars.NpcWakeRangeScale, step.WakeScale);

        Log.Info($"Load governor {_level} -> {level} ({why}). Physics {step.PhysicsTickrate}, AI replan {step.ReplanRate}/s, wake distance x{step.WakeScale}");

        _level = level;
        _lastChange = _timing.RealTime;
        _busyFor = 0;
        _calmFor = 0;
        LevelGauge.Set(level);
    }
}
