// #Cythisiax Changed - Link Discord now gives you a short code to type in the Fallout14 Discord (/link CODE)
// instead of opening a website. The code gets copied for you and the server tells us the moment it's done.
using System;
using Content.Client.Players.PlayTimeTracking;
using Content.Shared._Misfits.DiscordLink;
using Robust.Client.UserInterface;
using Robust.Shared.Network;

namespace Content.Client._Misfits.DiscordLink;

public sealed class MisfitsDiscordLinkManager
{
    [Dependency] private readonly INetManager _net = default!;
    [Dependency] private readonly IClipboardManager _clipboard = default!;

    public event Action<bool, string?>? LinkStatusChanged;

    public bool IsLinked { get; private set; }

    public void Initialize()
    {
        IoCManager.InjectDependencies(this);

        _net.RegisterNetMessage<MsgMisfitsDiscordLinkStatus>(OnStatus);
        _net.RegisterNetMessage<MsgMisfitsDiscordLinkStatusRequest>();
        _net.RegisterNetMessage<MsgMisfitsDiscordLinkBegin>();
        _net.RegisterNetMessage<MsgMisfitsDiscordLinkCheck>();
    }

    public void RequestStatus()
    {
        if (!_net.IsConnected)
            return;

        _net.ClientSendMessage(new MsgMisfitsDiscordLinkStatusRequest());
    }

    public void BeginLink()
    {
        if (IsLinked)
            return;

        if (!_net.IsConnected)
        {
            LinkStatusChanged?.Invoke(false, Loc.GetString("discord-link-not-connected"));
            return;
        }

        _net.ClientSendMessage(new MsgMisfitsDiscordLinkBegin());
    }

    private void OnStatus(MsgMisfitsDiscordLinkStatus msg)
    {
        var changed = IsLinked != msg.IsLinked;
        IsLinked = msg.IsLinked;

        // leader jobs unlock or lock with the link, so redraw the job lists
        if (changed)
            IoCManager.Resolve<JobRequirementsManager>().RefreshFromDiscordLink();

        if (!IsLinked && !string.IsNullOrWhiteSpace(msg.Link))
        {
            _clipboard.SetText($"/link {msg.Link}");
            LinkStatusChanged?.Invoke(false, Loc.GetString("discord-link-code-button", ("code", msg.Link)));
            return;
        }

        LinkStatusChanged?.Invoke(IsLinked, string.IsNullOrWhiteSpace(msg.Error) ? null : msg.Error);
    }
}
