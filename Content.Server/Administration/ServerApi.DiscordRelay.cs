// #Cythisiax Added - Discord to game chat. Codsworth (the Fallout14 discord bot) posts here what staff type in
// #ingame-ooc and #ingame-admin, the game shows it as OOC / admin chat with the (D) mark. Same admin.api_token
// check as the rest of the server API. Ahelp replies use /admin/actions/send_bwoink instead.
// Nothing here goes back out to the Discord relay, the message is already in that channel.
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Content.Server.Chat.Managers;
using Robust.Server.ServerStatus;

namespace Content.Server.Administration;

public sealed partial class ServerApi
{
    [Dependency] private readonly IChatManager _chatManager = default!;

    private const int MaxRelayLength = 1000;

    private void RegisterDiscordRelayHandlers()
    {
        RegisterHandler(HttpMethod.Post, "/admin/actions/ooc_relay", ActionOocRelay);
        RegisterHandler(HttpMethod.Post, "/admin/actions/admin_chat_relay", ActionAdminChatRelay);
    }

    private async Task ActionOocRelay(IStatusHandlerContext context)
    {
        if (await ReadRelay(context) is not { } body)
            return;

        await RunOnMainThread(() => _chatManager.SendHookOOC(body.Sender, body.Text));
        await RespondOk(context);
    }

    private async Task ActionAdminChatRelay(IStatusHandlerContext context)
    {
        if (await ReadRelay(context) is not { } body)
            return;

        await RunOnMainThread(() => _chatManager.SendHookAdmin(body.Sender, body.Text));
        await RespondOk(context);
    }

    // one line, trimmed, never empty
    private async Task<ChatRelayBody?> ReadRelay(IStatusHandlerContext context)
    {
        var body = await ReadJson<ChatRelayBody>(context);
        if (body == null)
            return null;

        var text = body.Text.ReplaceLineEndings(" ").Trim();
        var sender = body.Sender.ReplaceLineEndings(" ").Trim();
        if (text.Length == 0 || sender.Length == 0)
        {
            await context.RespondErrorAsync(HttpStatusCode.BadRequest);
            return null;
        }

        if (text.Length > MaxRelayLength)
            text = text[..MaxRelayLength];
        if (sender.Length > 64)
            sender = sender[..64];

        return new ChatRelayBody { Sender = sender, Text = text };
    }

    private sealed class ChatRelayBody
    {
        public required string Sender { get; init; }
        public required string Text { get; init; }
    }
}
