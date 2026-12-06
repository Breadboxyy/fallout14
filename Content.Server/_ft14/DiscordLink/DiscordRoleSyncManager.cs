// #Cythisiax Added - keeps in game admin ranks and faction rep whitelists in step with Discord roles.
// Codsworth sends a linked member's Discord role ids, and this works out what rank they should have.
// This only handles rank NAMES. What each rank can do is set by hand in the permissions panel.
// Staff roles like Head Administrator give the rank with the same name. Faction rep roles like
// "Legion Representative" give the Faction Representative rank and every whitelisted job in that faction.
// The Host rank only ever goes to one game account, Cythisia, no matter who holds the role on Discord.
// Discord is the only way in. Any rank that isn't in the rules gets deleted, and so does any admin spot not on one.
// The rules are NOT in the repo on purpose, so nobody can sneak a rank or HOST in through a PR.
// They live only on the game server, in its data folder at ft14/discord_role_sync.json.
// No file there means the sync does nothing at all.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Administration.Managers;
using Content.Server.Database;
using Content.Server.Players.JobWhitelist;
using Content.Shared.Administration;
using Content.Shared.Roles;
using Robust.Server.Player;
using Robust.Shared.ContentPack;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._ft14.DiscordLink;

public sealed class DiscordRoleSyncManager
{
    [Dependency] private readonly IServerDbManager _db = default!;
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly IPlayerManager _player = default!;
    [Dependency] private readonly IAdminManager _admin = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly JobWhitelistManager _jobWhitelist = default!;

    private const string HostFlag = "HOST";

    // in the server's own data folder, never in the game files
    private static readonly ResPath ConfigDir = new("/ft14");
    private static readonly ResPath ConfigPath = new("/ft14/discord_role_sync.json");

    // which whitelists this sync handed out, so taking a rep role away only takes back what we gave
    // and never touches a whitelist someone earned another way
    private static readonly ResPath GrantedPath = new("/ft14/rep_whitelists.json");
    private static readonly ResPath GrantedTempPath = new("/ft14/rep_whitelists.json.tmp"); // #Cythisiax Added - saves go here first

    private ISawmill _sawmill = default!;
    private SyncConfig _config = new();
    private bool _enabled;
    private Guid _hostUser;
    private Dictionary<Guid, HashSet<string>> _granted = new();

    // only one sync or clean up runs at a time, so two of them can't trip over each other
    private readonly SemaphoreSlim _lock = new(1, 1);

    // #Cythisiax Added - the clean up also runs on a timer, so a rank changed by hand in the panel gets put back
    // within a few minutes instead of waiting for someone's Discord roles to change
    private static readonly TimeSpan CleanUpEvery = TimeSpan.FromMinutes(5);
    private readonly CancellationTokenSource _cleanUpTimer = new();
    private bool _cleanUpRunning;

    /// <summary>True when the sync is running with a valid rules file.</summary>
    public bool Enabled => _enabled;

    /// <summary>
    /// #Cythisiax Added - true for the one host account. The host always keeps the Host rank and never
    /// needs a Discord link to get their powers, so they can always fix things from inside the game.
    /// </summary>
    public bool IsHost(NetUserId userId)
    {
        return _enabled && userId.UserId == _hostUser;
    }

    public void Initialize()
    {
        IoCManager.InjectDependencies(this);
        _sawmill = Logger.GetSawmill("ft14.discordRoleSync");

        LoadConfig();
        if (!_enabled)
            return;

        LoadGranted();

        // tidy the ranks right away so the panel shows the right ones from the start
        CleanUpAtStartup();

        // #Cythisiax Added - and again every few minutes after that
        Robust.Shared.Timing.Timer.SpawnRepeating(CleanUpEvery, CleanUpAtStartup, _cleanUpTimer.Token);
    }

    private async void CleanUpAtStartup()
    {
        // #Cythisiax Added - if the last one is still going, skip this tick instead of piling them up
        if (_cleanUpRunning)
            return;

        _cleanUpRunning = true;
        await _lock.WaitAsync();
        try
        {
            await CleanUp();
        }
        catch (Exception ex)
        {
            _sawmill.Error($"Couldn't tidy the admin ranks at startup, will try again on the next sync: {ex}");
        }
        finally
        {
            _lock.Release();
            _cleanUpRunning = false;
        }
    }

    /// <summary>
    /// Sets a linked player's admin rank and rep whitelists from their Discord role ids.
    /// Runs on the main thread. Ok is false when the sync failed, so Codsworth knows to try again.
    /// Changed is true when their admin rank changed.
    /// </summary>
    // #Cythisiax Changed - gives back whether it worked too, it used to only say if the rank changed
    public async Task<(bool Ok, bool Changed)> SyncAsync(NetUserId userId, IReadOnlyCollection<string> roleIds)
    {
        if (!_enabled)
            return (true, false);

        await _lock.WaitAsync();
        try
        {
            // the ranks get checked every time, so a rank deleted or made in the panel gets put right
            var rankIds = await CleanUp();

            var roles = roleIds.Select(r => r.Trim()).ToHashSet();

            // staff ranks go top to bottom in the rules, the first one they have wins.
            // The Host rank is skipped for everyone but the host account.
            // #Cythisiax Changed - the host always gets the Host rank, whatever their Discord roles say
            var staff = userId.UserId == _hostUser
                ? _config.StaffRanks.First(s => IsHostRank(s.Name))
                : _config.StaffRanks.FirstOrDefault(s => roles.Contains(s.RoleId) && !IsHostRank(s.Name));

            var reps = _config.RepFactions.Where(f => roles.Contains(f.RoleId)).ToList();

            var changed = await SyncAdminRow(userId, staff, reps, rankIds);
            await SyncRepWhitelists(userId, reps);

            if (changed && _player.TryGetSessionById(userId, out var session))
                _admin.ReloadAdmin(session);

            return (true, changed);
        }
        catch (Exception ex)
        {
            // never let a sync problem break linking, just log it. Codsworth tries again on its next resync
            _sawmill.Error($"Discord role sync failed for {userId}: {ex}");
            return (false, false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<bool> SyncAdminRow(NetUserId userId, StaffRank? staff, List<RepFaction> reps, Dictionary<string, int> rankIds)
    {
        var existing = await _db.GetAdminDataForAsync(userId);

        int? rankId = null;
        string? title = null;

        if (staff != null)
        {
            rankId = rankIds[staff.Name];
        }
        else if (reps.Count > 0)
        {
            rankId = rankIds[_config.RepRank];
            title = string.Join(", ", reps.Select(r => r.Name));
        }

        if (rankId == null)
        {
            // no staff or rep role left, so no admin spot
            if (existing == null)
                return false;

            await _db.RemoveAdminAsync(userId);
            _sawmill.Info($"Removed admin rank {existing.AdminRank?.Name} from {userId}, no staff or rep role on Discord anymore.");
            return true;
        }

        if (existing == null)
        {
            await _db.AddAdminAsync(new Admin
            {
                UserId = userId.UserId,
                AdminRankId = rankId,
                Title = title,
                Flags = new List<AdminFlag>(),
            });
            _sawmill.Info($"Gave {userId} the {RankName(rankIds, rankId.Value)} rank from Discord.");
            return true;
        }

        // nothing to do when they already match
        if (existing.AdminRankId == rankId && existing.Title == title && existing.Flags.Count == 0)
            return false;

        // the rank decides their powers, so any extra flags set on just this person get cleared too
        existing.AdminRankId = rankId;
        existing.Title = title;
        existing.Flags = new List<AdminFlag>();
        await _db.UpdateAdminAsync(existing);
        _sawmill.Info($"Moved {userId} to the {RankName(rankIds, rankId.Value)} rank from Discord.");
        return true;
    }

    /// <summary>
    /// Makes the database match the rules. Every rank in the rules exists, nothing else does,
    /// only the Host rank can have HOST, and only the host account can be on it or hold HOST.
    /// Gives back rank name to id. Call it while holding the lock.
    /// </summary>
    private async Task<Dictionary<string, int>> CleanUp()
    {
        var (admins, ranks) = await _db.GetAllAdminAndRanksAsync();
        var rankIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var reload = new HashSet<Guid>();

        var wanted = _config.StaffRanks.Select(s => s.Name).Append(_config.RepRank).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in wanted)
        {
            // oldest one wins if the same name shows up twice, the extras get deleted below
            var rank = ranks
                .Where(r => string.Equals(r.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Id)
                .FirstOrDefault();

            if (rank == null)
            {
                // made with no powers, set them in the permissions panel. The Host rank starts with everything
                var flags = IsHostRank(name)
                    ? AdminFlagsHelper.FlagsToNames(AdminFlagsHelper.Everything).Select(f => new AdminRankFlag { Flag = f }).ToList()
                    : new List<AdminRankFlag>();
                rank = new AdminRank { Name = name, Flags = flags };
                await _db.AddAdminRankAsync(rank);
                _sawmill.Info($"Made the {name} admin rank, set its powers in the permissions panel.");
            }
            else if (rank.Name != name)
            {
                await _db.UpdateAdminRankAsync(new AdminRank { Id = rank.Id, Name = name, Flags = CopyFlags(rank.Flags) });
                _sawmill.Info($"Renamed the {rank.Name} admin rank to {name}.");
            }

            rankIds[name] = rank.Id;
        }

        var keep = rankIds.Values.ToHashSet();
        var hostRankId = rankIds.GetValueOrDefault(_config.HostRank, -1);

        foreach (var rank in ranks)
        {
            if (!keep.Contains(rank.Id))
            {
                // hand made rank, Discord is the only way to get a rank now. Admins on it just lose the rank.
                // #Cythisiax Changed - one failed delete doesn't stop the rest of the clean up
                try
                {
                    await _db.RemoveAdminRankAsync(rank.Id);
                    _sawmill.Info($"Deleted the {rank.Name} admin rank, it isn't a Discord rank.");
                }
                catch (Exception ex)
                {
                    _sawmill.Error($"Couldn't delete the {rank.Name} admin rank: {ex.Message}");
                }

                continue;
            }

            // the Host rank always has everything, so the host can always get into the permissions panel
            // to set the other ranks. Nobody else can ever be on it
            if (rank.Id == hostRankId)
            {
                var all = AdminFlagsHelper.FlagsToNames(AdminFlagsHelper.Everything);
                if (!all.All(f => rank.Flags.Any(rf => rf.Flag == f)))
                {
                    await _db.UpdateAdminRankAsync(new AdminRank
                    {
                        Id = rank.Id,
                        Name = _config.HostRank,
                        Flags = all.Select(f => new AdminRankFlag { Flag = f }).ToList(),
                    });
                    _admin.ReloadAdminsWithRank(rank.Id);
                    _sawmill.Info($"Gave the {_config.HostRank} rank every power.");
                }

                continue;
            }

            // only the Host rank can hold HOST
            if (rank.Flags.Any(f => f.Flag == HostFlag))
            {
                await _db.UpdateAdminRankAsync(new AdminRank
                {
                    Id = rank.Id,
                    Name = rankIds.First(kv => kv.Value == rank.Id).Key,
                    Flags = CopyFlags(rank.Flags.Where(f => f.Flag != HostFlag)),
                });
                _admin.ReloadAdminsWithRank(rank.Id);
                _sawmill.Warning($"Took HOST off the {rank.Name} rank, only {_config.HostRank} gets it.");
            }
        }

        var hostSeen = false;
        foreach (var (admin, lastName) in admins)
        {
            var isHost = admin.UserId == _hostUser;

            // #Cythisiax Added - the host's spot is never deleted. If it's on some other rank it gets moved to Host
            if (isHost)
            {
                hostSeen = true;
                if (admin.AdminRankId != hostRankId)
                {
                    await _db.UpdateAdminAsync(new Admin
                    {
                        UserId = admin.UserId,
                        Title = admin.Title,
                        AdminRankId = hostRankId,
                        Flags = admin.Flags.Select(f => new AdminFlag { Flag = f.Flag, Negative = f.Negative }).ToList(),
                    });
                    reload.Add(admin.UserId);
                    _sawmill.Info($"Put the host account on the {_config.HostRank} rank.");
                }

                continue;
            }

            // not on a Discord rank, or on the Host rank without being the host, so no admin spot at all
            if (admin.AdminRankId is not { } id || !keep.Contains(id) || id == hostRankId)
            {
                // #Cythisiax Changed - one failed removal doesn't stop the rest of the clean up
                try
                {
                    await _db.RemoveAdminAsync(new NetUserId(admin.UserId));
                    reload.Add(admin.UserId);
                    _sawmill.Info($"Removed the admin spot of {lastName ?? admin.UserId.ToString()}, it didn't come from Discord.");
                }
                catch (Exception ex)
                {
                    _sawmill.Error($"Couldn't remove the admin spot of {lastName ?? admin.UserId.ToString()}: {ex.Message}");
                }

                continue;
            }

            // HOST set on just one person, only the host keeps that
            if (!isHost && admin.Flags.Any(f => f.Flag == HostFlag && !f.Negative))
            {
                await _db.UpdateAdminAsync(new Admin
                {
                    UserId = admin.UserId,
                    Title = admin.Title,
                    AdminRankId = admin.AdminRankId,
                    Flags = admin.Flags
                        .Where(f => !(f.Flag == HostFlag && !f.Negative))
                        .Select(f => new AdminFlag { Flag = f.Flag, Negative = f.Negative })
                        .ToList(),
                });
                reload.Add(admin.UserId);
                _sawmill.Warning($"Took HOST off {lastName ?? admin.UserId.ToString()}, only the host account gets it.");
            }
        }

        // #Cythisiax Added - the host always has a spot on the Host rank, even before they link
        if (!hostSeen)
        {
            await _db.AddAdminAsync(new Admin
            {
                UserId = _hostUser,
                AdminRankId = hostRankId,
                Flags = new List<AdminFlag>(),
            });
            reload.Add(_hostUser);
            _sawmill.Info($"Gave the host account the {_config.HostRank} rank.");
        }

        foreach (var user in reload)
        {
            if (_player.TryGetSessionById(new NetUserId(user), out var session))
                _admin.ReloadAdmin(session);
        }

        return rankIds;
    }

    private async Task SyncRepWhitelists(NetUserId userId, List<RepFaction> reps)
    {
        var wanted = new HashSet<string>();
        foreach (var faction in reps)
        {
            wanted.UnionWith(JobsFor(faction));
        }

        var granted = _granted.GetValueOrDefault(userId.UserId) ?? new HashSet<string>();
        var dirty = false;

        try
        {
            foreach (var job in wanted)
            {
                if (granted.Contains(job))
                    continue;

                // they already had it from somewhere else, leave it off our list so we never take it back
                if (await _db.IsJobWhitelisted(userId.UserId, job))
                    continue;

                // #Cythisiax Changed - write it down as ours BEFORE giving it, so a crash halfway can't leave a
                // whitelist we gave but forgot about. If giving it fails we only cross it off when it really isn't there
                granted.Add(job);
                StoreGranted(userId, granted);
                dirty = true;
                try
                {
                    await _jobWhitelist.AddWhitelistAsync(userId, job);
                }
                catch
                {
                    if (!await _db.IsJobWhitelisted(userId.UserId, job))
                    {
                        granted.Remove(job);
                        StoreGranted(userId, granted);
                    }

                    throw;
                }
            }

            foreach (var job in granted.Where(j => !wanted.Contains(j)).ToList())
            {
                // taken off the database first, crossed off our list after, so a failure keeps it on the list to retry
                await _jobWhitelist.RemoveWhitelistAsync(userId, job);
                granted.Remove(job);
                StoreGranted(userId, granted);
                dirty = true;
            }
        }
        finally
        {
            if (dirty)
                _sawmill.Info($"Rep whitelists for {userId} are now {string.Join(", ", granted)}.");
        }
    }

    // #Cythisiax Added - updates our list of given whitelists for one player and saves it straight away
    private void StoreGranted(NetUserId userId, HashSet<string> granted)
    {
        if (granted.Count == 0)
            _granted.Remove(userId.UserId);
        else
            _granted[userId.UserId] = granted;

        SaveGranted();
    }

    // every whitelisted job in that faction's departments. Super mutant and robot jobs show up in lots of
    // departments, so those only count for the reps whose own departments list them
    private IEnumerable<string> JobsFor(RepFaction faction)
    {
        var shared = _config.SharedDepartments
            .Where(d => !faction.Departments.Contains(d))
            .SelectMany(d => _proto.TryIndex<DepartmentPrototype>(d, out var dep) ? dep.Roles.Select(r => r.Id) : Enumerable.Empty<string>())
            .ToHashSet();

        foreach (var depId in faction.Departments)
        {
            if (!_proto.TryIndex<DepartmentPrototype>(depId, out var dep))
            {
                _sawmill.Warning($"Rep role {faction.Name} lists a department {depId} that doesn't exist.");
                continue;
            }

            foreach (var job in dep.Roles)
            {
                if (shared.Contains(job.Id))
                    continue;

                if (_proto.TryIndex(job, out var jobProto) && jobProto.Whitelisted)
                    yield return job.Id;
            }
        }
    }

    private bool IsHostRank(string name)
    {
        return string.Equals(name, _config.HostRank, StringComparison.OrdinalIgnoreCase);
    }

    private static string RankName(Dictionary<string, int> rankIds, int id)
    {
        return rankIds.FirstOrDefault(kv => kv.Value == id).Key ?? id.ToString();
    }

    private static List<AdminRankFlag> CopyFlags(IEnumerable<AdminRankFlag> flags)
    {
        return flags.Select(f => new AdminRankFlag { Flag = f.Flag }).ToList();
    }

    private void LoadConfig()
    {
        // only ever read from the server's data folder, a copy shipped in the game files is ignored
        if (!_res.UserData.Exists(ConfigPath))
        {
            _sawmill.Warning($"No {ConfigPath} in the server data folder, Discord role sync is off.");
            return;
        }

        try
        {
            using var reader = _res.UserData.OpenText(ConfigPath);
            var config = JsonSerializer.Deserialize<SyncConfig>(reader.ReadToEnd(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new SyncConfig();

            // tidy stray spaces so a typo in the file doesn't quietly break a match
            config.HostRank = config.HostRank.Trim();
            config.RepRank = config.RepRank.Trim();
            foreach (var s in config.StaffRanks)
            {
                s.Name = s.Name.Trim();
                s.RoleId = s.RoleId.Trim();
            }

            foreach (var r in config.RepFactions)
            {
                r.Name = r.Name.Trim();
                r.RoleId = r.RoleId.Trim();
            }

            // a rule with no Discord role id can never match, say so instead of silently doing nothing
            foreach (var s in config.StaffRanks.Where(s => !ulong.TryParse(s.RoleId, out _)))
                _sawmill.Warning($"Staff rank {s.Name} has no Discord role id, nobody can get it until one is set.");
            foreach (var r in config.RepFactions.Where(r => !ulong.TryParse(r.RoleId, out _)))
                _sawmill.Warning($"Rep role {r.Name} has no Discord role id, nobody can get it until one is set.");

            if (!Guid.TryParse(config.HostUserId, out var host))
            {
                // refuse to run without knowing who the host is, otherwise the cleanup could hand HOST to the wrong person
                _sawmill.Error($"{ConfigPath} has no valid hostUserId, Discord role sync is off.");
                return;
            }

            if (string.IsNullOrWhiteSpace(config.RepRank) || config.StaffRanks.Any(s => s.Name.Length == 0))
            {
                _sawmill.Error($"{ConfigPath} has a rank with no name, Discord role sync is off.");
                return;
            }

            // #Cythisiax Added - an empty or broken rank list would make the clean up delete every rank and admin,
            // so refuse to run unless the list has ranks and the Host rank is one of them
            if (config.StaffRanks.Count == 0)
            {
                _sawmill.Error($"{ConfigPath} has no staff ranks, Discord role sync is off.");
                return;
            }

            if (!config.StaffRanks.Any(s => string.Equals(s.Name, config.HostRank, StringComparison.OrdinalIgnoreCase)))
            {
                _sawmill.Error($"{ConfigPath} doesn't list the {config.HostRank} rank in its staff ranks, Discord role sync is off.");
                return;
            }

            if (string.Equals(config.RepRank, config.HostRank, StringComparison.OrdinalIgnoreCase))
            {
                _sawmill.Error($"{ConfigPath} uses the {config.HostRank} rank as the rep rank, Discord role sync is off.");
                return;
            }

            _config = config;
            _hostUser = host;
            _enabled = true;
            _sawmill.Info($"Loaded {_config.StaffRanks.Count} staff ranks and {_config.RepFactions.Count} rep roles.");
        }
        catch (Exception ex)
        {
            // a broken file turns the sync off rather than guessing
            _sawmill.Error($"Couldn't read {ConfigPath}, Discord role sync is off: {ex.Message}");
        }
    }

    private void LoadGranted()
    {
        // #Cythisiax Added - a crash in the middle of a save can leave only the spare copy, read that instead
        var path = GrantedPath;
        if (!_res.UserData.Exists(path))
        {
            path = GrantedTempPath;
            if (!_res.UserData.Exists(path))
                return;
        }

        try
        {
            using var reader = _res.UserData.OpenText(path);
            _granted = JsonSerializer.Deserialize<Dictionary<Guid, HashSet<string>>>(reader.ReadToEnd()) ?? new();
        }
        catch (Exception ex)
        {
            _sawmill.Error($"Couldn't read {GrantedPath}, rep whitelists given before won't be taken back: {ex.Message}");
        }
    }

    private void SaveGranted()
    {
        try
        {
            _res.UserData.CreateDir(ConfigDir);

            // #Cythisiax Changed - written to a spare file first and swapped in, so a crash mid save can't wipe the list
            var temp = GrantedTempPath;
            using (var writer = _res.UserData.OpenWriteText(temp))
            {
                writer.Write(JsonSerializer.Serialize(_granted, new JsonSerializerOptions { WriteIndented = true }));
            }

            if (_res.UserData.Exists(GrantedPath))
                _res.UserData.Delete(GrantedPath);
            _res.UserData.Rename(temp, GrantedPath);
        }
        catch (Exception ex)
        {
            _sawmill.Error($"Couldn't save {GrantedPath}: {ex.Message}");
        }
    }

    private sealed class SyncConfig
    {
        // the one game account allowed on the Host rank or to hold HOST
        [JsonPropertyName("hostUserId")]
        public string HostUserId { get; set; } = string.Empty;

        [JsonPropertyName("hostRank")]
        public string HostRank { get; set; } = "Host";

        [JsonPropertyName("staffRanks")]
        public List<StaffRank> StaffRanks { get; set; } = new();

        [JsonPropertyName("repRank")]
        public string RepRank { get; set; } = "Faction Representative";

        [JsonPropertyName("repRoles")]
        public List<RepFaction> RepFactions { get; set; } = new();

        [JsonPropertyName("sharedDepartments")]
        public List<string> SharedDepartments { get; set; } = new();
    }

    private sealed class StaffRank
    {
        // the rank name in game, same as the Discord role name
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        // matched by id, so a look alike role made on Discord gets nothing
        [JsonPropertyName("roleId")]
        public string RoleId { get; set; } = string.Empty;
    }

    private sealed class RepFaction
    {
        // the Discord role name, shown as their title in game
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("roleId")]
        public string RoleId { get; set; } = string.Empty;

        [JsonPropertyName("departments")]
        public List<string> Departments { get; set; } = new();
    }
}
