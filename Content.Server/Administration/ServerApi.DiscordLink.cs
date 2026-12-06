// #Cythisiax Added - Codsworth (the Fallout14 Discord bot) uses these to link Discord accounts.
// A player presses Link Discord in the lobby and gets a short code, types /link CODE in the Discord,
// and Codsworth posts the code here with their Discord id and roles. Roles also come in whenever they change
// so supporter perks stay in step. Same admin.api_token check as the rest of the server API.
// The role ids also set admin ranks and faction rep whitelists, see DiscordRoleSyncManager.
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Content.Server._Misfits.DiscordLink;
using Robust.Server.ServerStatus;

namespace Content.Server.Administration;

public sealed partial class ServerApi
{
    [Dependency] private readonly MisfitsDiscordLinkManager _discordLink = default!;

    private void RegisterDiscordLinkHandlers()
    {
        RegisterHandler(HttpMethod.Post, "/admin/actions/discord_link", ActionDiscordLink);
        RegisterHandler(HttpMethod.Post, "/admin/actions/discord_roles", ActionDiscordRoles);
    }

    private async Task ActionDiscordLink(IStatusHandlerContext context)
    {
        var body = await ReadJson<DiscordLinkBody>(context);
        if (body == null)
            return;

        if (string.IsNullOrWhiteSpace(body.Code) || !ulong.TryParse(body.DiscordId, out var discordNum))
        {
            await context.RespondJsonAsync(new { Error = "Missing code or Discord id" }, HttpStatusCode.BadRequest);
            return;
        }

        // the same id always saves the same way, so "0123" and "123" can't count as two accounts
        var discordId = discordNum.ToString();

        await RunOnMainThread(async () =>
        {
            var (ok, message, userId) = await _discordLink.TryRedeemCode(body.Code, discordId, body.Roles ?? []);
            if (!ok)
            {
                await context.RespondJsonAsync(new { Error = message }, HttpStatusCode.Conflict);
                return;
            }

            await context.RespondJsonAsync(new { Username = message, UserId = userId?.UserId });
        });
    }

    private async Task ActionDiscordRoles(IStatusHandlerContext context)
    {
        var body = await ReadJson<DiscordRolesBody>(context);
        if (body == null)
            return;

        if (!ulong.TryParse(body.DiscordId, out var discordNum))
        {
            await context.RespondJsonAsync(new { Error = "Missing Discord id" }, HttpStatusCode.BadRequest);
            return;
        }

        var discordId = discordNum.ToString();

        await RunOnMainThread(async () =>
        {
            var result = await _discordLink.SyncRolesForDiscord(discordId, body.Roles ?? []);
            if (result == null)
            {
                await context.RespondJsonAsync(new { Error = "Not linked" }, HttpStatusCode.NotFound);
                return;
            }

            // #Cythisiax Added - the rank sync failed, a 500 tells Codsworth it didn't land so it tries again later
            if (result == false)
            {
                await context.RespondJsonAsync(new { Error = "Role sync failed" }, HttpStatusCode.InternalServerError);
                return;
            }

            await RespondOk(context);
        });
    }

    private sealed class DiscordLinkBody
    {
        public required string Code { get; init; }
        public required string DiscordId { get; init; }
        public List<string>? Roles { get; init; }
    }

    private sealed class DiscordRolesBody
    {
        public required string DiscordId { get; init; }
        public List<string>? Roles { get; init; }
    }
}
