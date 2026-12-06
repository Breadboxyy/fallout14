// #Cythisiax Added - faction leader jobs (the ones with requiresDiscordLink) need a linked Discord.
// Works the same way as job whitelists, so round start skips these jobs and late join refuses them.
// Players who already have enough hours in that job (misfits.discord_link_grandfather_hours) are let through.
using System;
using System.Collections.Immutable;
using Content.Server.GameTicking.Events;
using Content.Server.Players.PlayTimeTracking;
using Content.Shared.CCVar;
using Content.Server.Station.Events;
using Content.Shared.Roles;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Misfits.DiscordLink;

public sealed class DiscordLinkJobGateSystem : EntitySystem
{
    [Dependency] private readonly MisfitsDiscordLinkManager _link = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly PlayTimeTrackingManager _playTime = default!;
    [Dependency] private readonly IPlayerManager _player = default!;
    [Dependency] private readonly IConfigurationManager _cfg = default!;

    private ImmutableHashSet<ProtoId<JobPrototype>> _gatedJobs = ImmutableHashSet<ProtoId<JobPrototype>>.Empty;

    public override void Initialize()
    {
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);
        SubscribeLocalEvent<StationJobsGetCandidatesEvent>(OnGetCandidates);
        SubscribeLocalEvent<IsJobAllowedEvent>(OnIsJobAllowed);
        SubscribeLocalEvent<GetDisallowedJobsEvent>(OnGetDisallowedJobs);

        CacheJobs();
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs ev)
    {
        if (ev.WasModified<JobPrototype>())
            CacheJobs();
    }

    private void OnGetCandidates(ref StationJobsGetCandidatesEvent ev)
    {
        if (_link.IsLinked(ev.Player))
            return;

        _player.TryGetSessionById(ev.Player, out var session);
        for (var i = ev.Jobs.Count - 1; i >= 0; i--)
        {
            if (IsBlocked(session, ev.Jobs[i]))
                ev.Jobs.RemoveSwap(i);
        }
    }

    private void OnIsJobAllowed(ref IsJobAllowedEvent ev)
    {
        if (!_link.IsLinked(ev.Player.UserId) && IsBlocked(ev.Player, ev.JobId))
            ev.Cancelled = true;
    }

    private void OnGetDisallowedJobs(ref GetDisallowedJobsEvent ev)
    {
        if (_link.IsLinked(ev.Player.UserId))
            return;

        foreach (var job in _gatedJobs)
        {
            if (IsBlocked(ev.Player, job))
                ev.Jobs.Add(job);
        }
    }

    // a leader job is blocked for an unlinked player unless they already put enough hours into it
    private bool IsBlocked(ICommonSession? session, ProtoId<JobPrototype> job)
    {
        if (!_gatedJobs.Contains(job))
            return false;

        var hours = _cfg.GetCVar(CCVars.MisfitsDiscordLinkGrandfatherHours);
        if (hours <= 0 || session == null || !_prototypes.TryIndex(job, out var proto))
            return true;

        if (!_playTime.TryGetTrackerTimes(session, out var times)
            || !times.TryGetValue(proto.PlayTimeTracker, out var played))
            return true;

        return played < TimeSpan.FromHours(hours);
    }

    private void CacheJobs()
    {
        var builder = ImmutableHashSet.CreateBuilder<ProtoId<JobPrototype>>();
        foreach (var job in _prototypes.EnumeratePrototypes<JobPrototype>())
        {
            if (job.RequiresDiscordLink)
                builder.Add(job.ID);
        }

        _gatedJobs = builder.ToImmutable();
    }
}
