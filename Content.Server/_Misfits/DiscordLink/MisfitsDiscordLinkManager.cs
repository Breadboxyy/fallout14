// #Misfits Add - Player-initiated Discord linking for existing accounts.
// #Cythisiax Changed - linking used to open a Discord login website that Fallout14 never got running. Now the game
// hands the player a short code, they type /link CODE in the Fallout14 Discord, and Codsworth passes it back here
// through the server API. Codsworth also sends the player's Discord roles so supporter perks still sync.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Content.Server.Administration.Managers;
using Content.Server.Chat.Managers;
using Content.Server.Database;
using Content.Server._Misfits.Supporter;
using Content.Server._ft14.DiscordLink; // #Cythisiax Added - Discord roles to admin ranks and rep whitelists
using Content.Shared.CCVar;
using Content.Shared._Misfits.DiscordLink;
using Content.Shared._Misfits.Supporter; // #Cythisiax Add - Patreon supporter tier
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Enums;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server._Misfits.DiscordLink;

public sealed class MisfitsDiscordLinkManager
{
    [Dependency] private readonly IServerDbManager _db = default!;
    [Dependency] private readonly IServerNetManager _net = default!;
    [Dependency] private readonly IPlayerManager _player = default!;
    [Dependency] private readonly IConfigurationManager _cfg = default!;
    [Dependency] private readonly ISupporterManager _supporters = default!;
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly IChatManager _chat = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly DiscordRoleSyncManager _roleSync = default!; // #Cythisiax Added - Discord roles to admin ranks and rep whitelists

    private static readonly ResPath SupporterRoleMappingsPath = new("/_Misfits/Supporter/discord_role_mappings.json");

    // no 0 O 1 I so codes are easy to read and type
    private const string CodeLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 6;

    private ISawmill _sawmill = default!;
    private List<DiscordSupporterRoleMapping> _roleMappings = [];

    // who has a linked Discord, filled in when they join so job checks don't need the database
    private readonly HashSet<NetUserId> _linked = new();

    // codes waiting for Codsworth, code to player and when it runs out
    private readonly Dictionary<string, (NetUserId User, TimeSpan Expires)> _codes = new();

    // #Cythisiax Added - wrong code tries per Discord account, so nobody can just guess codes over and over
    private readonly Dictionary<string, (int Count, TimeSpan Since)> _badTries = new();
    private const int MaxBadTries = 5;
    private static readonly TimeSpan BadTryWindow = TimeSpan.FromMinutes(10);

    /// <summary>Fires on the main thread when a player finishes linking.</summary>
    public event Action<NetUserId>? Linked;

    public void Initialize()
    {
        IoCManager.InjectDependencies(this);
        _sawmill = Logger.GetSawmill("misfits.discordLink");

        if (!TryLoadRoleMappingsFromFile())
            _cfg.OnValueChanged(CCVars.MisfitsSupporterDiscordRoleMappings, OnRoleMappingsChanged, true);

        _net.RegisterNetMessage<MsgMisfitsDiscordLinkStatusRequest>(OnStatusRequest);
        _net.RegisterNetMessage<MsgMisfitsDiscordLinkBegin>(OnBegin);
        _net.RegisterNetMessage<MsgMisfitsDiscordLinkCheck>(OnStatusCheck);
        _net.RegisterNetMessage<MsgMisfitsDiscordLinkStatus>();

        _player.PlayerStatusChanged += OnPlayerStatusChanged;
        _roleSync.Initialize(); // #Cythisiax Added - Discord roles to admin ranks and rep whitelists
    }

    /// <summary>True when this player has a Discord account linked. Only known for players who joined this round.</summary>
    public bool IsLinked(NetUserId userId)
    {
        return _linked.Contains(userId);
    }

    private void OnStatusRequest(MsgMisfitsDiscordLinkStatusRequest msg)
    {
        Send(msg.MsgChannel.UserId, IsLinked(msg.MsgChannel.UserId));
    }

    private void OnStatusCheck(MsgMisfitsDiscordLinkCheck msg)
    {
        Send(msg.MsgChannel.UserId, IsLinked(msg.MsgChannel.UserId));
    }

    // the player pressed Link Discord, hand them a code
    private void OnBegin(MsgMisfitsDiscordLinkBegin msg)
    {
        var userId = msg.MsgChannel.UserId;
        if (IsLinked(userId))
        {
            Send(userId, linked: true);
            return;
        }

        var code = MakeCode(userId);
        Send(userId, linked: false, link: code);

        if (_player.TryGetSessionById(userId, out var session))
            _chat.DispatchServerMessage(session, Loc.GetString("discord-link-code-message", ("code", code), ("invite", InviteText())));
    }

    private string MakeCode(NetUserId userId)
    {
        var now = _timing.RealTime;

        // throw out old codes, and any earlier code this player had
        foreach (var (oldCode, entry) in _codes.ToList())
        {
            if (entry.Expires <= now || entry.User == userId)
                _codes.Remove(oldCode);
        }

        string code;
        do
        {
            code = new string(Enumerable.Range(0, CodeLength)
                .Select(_ => CodeLetters[RandomNumberGenerator.GetInt32(CodeLetters.Length)])
                .ToArray());
        } while (_codes.ContainsKey(code));

        var minutes = Math.Max(1, _cfg.GetCVar(CCVars.MisfitsDiscordLinkCodeMinutes));
        _codes[code] = (userId, now + TimeSpan.FromMinutes(minutes));
        return code;
    }

    /// <summary>
    /// Codsworth sends a code someone typed in the Discord. Run on the main thread.
    /// Gives back the linked player's name, or an error the bot can show them.
    /// </summary>
    public async Task<(bool Ok, string Message, NetUserId? UserId)> TryRedeemCode(string code, string discordId, IReadOnlyCollection<string> roles)
    {
        var now = _timing.RealTime;

        // #Cythisiax Added - forget old wrong tries so the list doesn't keep growing
        foreach (var (oldId, old) in _badTries.ToList())
        {
            if (now - old.Since > BadTryWindow)
                _badTries.Remove(oldId);
        }

        // #Cythisiax Added - too many wrong codes from this Discord account lately, make them wait
        if (_badTries.TryGetValue(discordId, out var tries))
        {
            if (now - tries.Since > BadTryWindow)
                _badTries.Remove(discordId);
            else if (tries.Count >= MaxBadTries)
                return (false, "Too many wrong codes. Wait a few minutes and try again.", null);
        }

        code = code.Trim().ToUpperInvariant();
        if (!_codes.TryGetValue(code, out var entry) || entry.Expires <= now)
        {
            _codes.Remove(code);
            var bad = _badTries.TryGetValue(discordId, out var seen) ? seen : (Count: 0, Since: now);
            _badTries[discordId] = (bad.Count + 1, bad.Since);
            return (false, "That code is wrong or ran out. Press Link Discord in the game lobby for a new one.", null);
        }

        // #Cythisiax Fixed - take the code out before waiting on the database, so the same code can't be used twice at once
        _codes.Remove(code);

        var userId = entry.User;
        try
        {
            // #Cythisiax Added - a game account already linked to a different Discord can't quietly move over,
            // or the old Discord's rank would stay stuck on this account. Staff unlink it first
            var current = await _db.GetPlayerDiscordIdAsync(userId);
            if (!string.IsNullOrWhiteSpace(current) && current != discordId)
            {
                _codes[code] = entry; // give the code back, it's still good once staff unlink the old one
                return (false, "That game account is already linked to a different Discord. Ask staff to unlink it first.", null);
            }

            await _db.SetPlayerDiscordIdAsync(userId, discordId);
        }
        catch (InvalidOperationException)
        {
            return (false, "That Discord account is already linked to another game account. Ask staff if this is wrong.", null);
        }
        catch
        {
            // something else went wrong, give the code back so they can try again
            _codes[code] = entry;
            throw;
        }

        _badTries.Remove(discordId);
        _linked.Add(userId);

        var name = await NameOf(userId);
        _sawmill.Info($"Linked Discord {discordId} to {name} ({userId}).");

        await SyncSupporterFromRoles(userId, roles, name);

        // #Cythisiax Added - their Discord staff or rep role sets their admin rank right away, that also reloads their powers
        var (_, rankChanged) = await _roleSync.SyncAsync(userId, roles);

        if (_player.TryGetSessionById(userId, out var session))
        {
            Send(userId, linked: true);
            _chat.DispatchServerMessage(session, Loc.GetString("discord-link-done-message"));

            // admins waiting on a link get their powers now
            if (!rankChanged) // #Cythisiax Edited - the role sync already reloaded them
                IoCManager.Resolve<IAdminManager>().ReloadAdmin(session);
        }

        Linked?.Invoke(userId);
        return (true, name, userId);
    }

    /// <summary>
    /// Codsworth sends a linked member's Discord roles whenever they change, so supporter perks stay right.
    /// Null when that Discord account isn't linked to anyone, false when the rank sync failed.
    /// </summary>
    // #Cythisiax Changed - says when the sync failed, so Codsworth can try again instead of thinking it worked
    public async Task<bool?> SyncRolesForDiscord(string discordId, IReadOnlyCollection<string> roles)
    {
        if (await _db.GetUserIdByDiscordIdAsync(discordId) is not { } userId)
            return null;

        await SyncSupporterFromRoles(userId, roles, await NameOf(userId));

        // #Cythisiax Added - keeps their admin rank and rep whitelists right too
        var (ok, _) = await _roleSync.SyncAsync(userId, roles);

        return ok;
    }

    private async void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        try
        {
            if (args.NewStatus == SessionStatus.Disconnected)
            {
                _linked.Remove(args.Session.UserId);
                return;
            }

            if (args.NewStatus == SessionStatus.Connected)
            {
                var discordId = await _db.GetPlayerDiscordIdAsync(args.Session.UserId);
                // #Cythisiax Changed - skip it if they already left while the database was answering
                if (!string.IsNullOrWhiteSpace(discordId) && args.Session.Status != SessionStatus.Disconnected)
                    _linked.Add(args.Session.UserId);

                Send(args.Session.UserId, IsLinked(args.Session.UserId));
                return;
            }

            // a gentle reminder once they're in the lobby, until they link
            if (args.NewStatus == SessionStatus.InGame && !IsLinked(args.Session.UserId))
                _chat.DispatchServerMessage(args.Session, Loc.GetString("discord-link-reminder-message", ("invite", InviteText())));
        }
        catch (Exception ex)
        {
            _sawmill.Error($"Failed to load Discord link for {args.Session.Name} ({args.Session.UserId}): {ex}");
        }
    }

    private string InviteText()
    {
        var invite = _cfg.GetCVar(CCVars.MisfitsDiscordLinkInvite).Trim();
        return string.IsNullOrEmpty(invite) ? string.Empty : $" ({invite})";
    }

    private async Task<string> NameOf(NetUserId userId)
    {
        if (_player.TryGetSessionById(userId, out var session))
            return session.Name;

        var record = await _db.GetPlayerRecordByUserId(userId);
        return record?.LastSeenUserName ?? userId.ToString();
    }

    private async Task SyncSupporterFromRoles(NetUserId userId, IReadOnlyCollection<string> roles, string username)
    {
        if (_roleMappings.Count == 0)
            return;

        var roleSet = roles.ToHashSet(StringComparer.Ordinal);
        var match = _roleMappings
            .Where(mapping => roleSet.Contains(mapping.Role))
            .OrderByDescending(mapping => mapping.Priority)
            .FirstOrDefault();

        if (match == null)
        {
            if (_supporters.TryGetSupporter(userId, out var existing))
            {
                await _supporters.RemoveSupporterAsync(userId.UserId);
                _sawmill.Info($"Removed Discord supporter data for {existing.Username} ({userId}), no supporter role on Discord anymore.");
            }

            return;
        }

        // #Cythisiax Edited - pass the Patreon tier from the matched role mapping
        await _supporters.SetSupporterAsync(userId.UserId, username, match.Title, match.Color, (SupporterTier) match.Tier);
        _sawmill.Info($"Synced Discord supporter data for {username} ({userId}) from role {match.Role} with priority {match.Priority}, tier {match.Tier}.");
    }

    private void Send(NetUserId userId, bool linked, string link = "", string error = "")
    {
        if (!_player.TryGetSessionById(userId, out var session))
            return;

        _net.ServerSendMessage(new MsgMisfitsDiscordLinkStatus
        {
            IsLinked = linked,
            Link = link,
            Error = error,
        }, session.Channel);
    }

    private void OnRoleMappingsChanged(string value)
    {
        LoadRoleMappings(value, CCVars.MisfitsSupporterDiscordRoleMappings.Name);
    }

    private bool TryLoadRoleMappingsFromFile()
    {
        if (!_res.TryContentFileRead(SupporterRoleMappingsPath, out var file))
            return false;

        using var reader = new System.IO.StreamReader(file);
        LoadRoleMappings(reader.ReadToEnd(), SupporterRoleMappingsPath.ToString());
        return true;
    }

    private void LoadRoleMappings(string value, string source)
    {
        try
        {
            var mappings = JsonSerializer.Deserialize<List<DiscordSupporterRoleMapping>>(value,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

            _roleMappings = mappings
                .Where(mapping => !string.IsNullOrWhiteSpace(mapping.Role))
                .Select(mapping => mapping with
                {
                    Role = mapping.Role.Trim(),
                    Title = string.IsNullOrWhiteSpace(mapping.Title) ? null : mapping.Title.Trim(),
                    Color = string.IsNullOrWhiteSpace(mapping.Color) ? null : mapping.Color.Trim(),
                })
                .ToList();

            _sawmill.Info($"Loaded {_roleMappings.Count} Discord supporter role mapping(s) from {source}.");
        }
        catch (Exception ex)
        {
            _roleMappings = [];
            _sawmill.Error($"Failed to parse Discord supporter role mappings from {source}: {ex.Message}");
        }
    }

    private sealed record DiscordSupporterRoleMapping
    {
        [JsonPropertyName("role")]
        public string Role { get; init; } = string.Empty;

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("color")]
        public string? Color { get; init; }

        [JsonPropertyName("priority")]
        public int Priority { get; init; }

        // #Cythisiax Added - Patreon tier granted by this role (1=Silver, 2=Gold, 3=Nuclear).
        // Defaults to 1 so any supporter role unlocks at least the Silver tier.
        [JsonPropertyName("tier")]
        public int Tier { get; init; } = 1;
    }
}
