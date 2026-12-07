using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Server.Spawners.Components;

[RegisterComponent]
public sealed partial class SpawnPointComponent : Component, ISpawnPoint
{
    [Dependency] private readonly IPrototypeManager _prototypeManager = default!;

    [ViewVariables(VVAccess.ReadWrite)]
    [DataField("job_id")]
    private string? _jobId;

    /// <summary>
    /// The type of spawn point
    /// </summary>
    [DataField("spawn_type"), ViewVariables(VVAccess.ReadWrite)]
    public SpawnPointType SpawnType { get; set; } = SpawnPointType.Unset;

    public JobPrototype? Job => string.IsNullOrEmpty(_jobId) ? null : _prototypeManager.Index<JobPrototype>(_jobId);

    // #Cythisiax Added - other jobs that can spawn on this same point, so a new job can share an
    // existing spawn spot without anyone having to edit the map
    [DataField("extra_jobs")]
    public List<ProtoId<JobPrototype>> ExtraJobs = new();

    // #Cythisiax Added - true if this point is for that job, either as its main job or one of the extras
    public bool IsForJob(ProtoId<JobPrototype>? jobId)
    {
        if (jobId is not { } id)
            return false;

        return _jobId == id.Id || ExtraJobs.Contains(id);
    }

    public override string ToString()
    {
        return $"{_jobId} {SpawnType}";
    }
}

public enum SpawnPointType
{
    Unset = 0,
    LateJoin,
    Job,
    Observer,
}
