// #Cythisiax Added - faction leader jobs (the ones with requiresDiscordLink) need a linked Discord.
// Works the same way as job whitelists, so round start skips these jobs and late join refuses them.
using System.Collections.Immutable;
using Content.Server.GameTicking.Events;
using Content.Server.Station.Events;
using Content.Shared.Roles;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Misfits.DiscordLink;

public sealed class DiscordLinkJobGateSystem : EntitySystem
{
    [Dependency] private readonly MisfitsDiscordLinkManager _link = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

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

        for (var i = ev.Jobs.Count - 1; i >= 0; i--)
        {
            if (_gatedJobs.Contains(ev.Jobs[i]))
                ev.Jobs.RemoveSwap(i);
        }
    }

    private void OnIsJobAllowed(ref IsJobAllowedEvent ev)
    {
        if (_gatedJobs.Contains(ev.JobId) && !_link.IsLinked(ev.Player.UserId))
            ev.Cancelled = true;
    }

    private void OnGetDisallowedJobs(ref GetDisallowedJobsEvent ev)
    {
        if (_link.IsLinked(ev.Player.UserId))
            return;

        foreach (var job in _gatedJobs)
        {
            ev.Jobs.Add(job);
        }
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
