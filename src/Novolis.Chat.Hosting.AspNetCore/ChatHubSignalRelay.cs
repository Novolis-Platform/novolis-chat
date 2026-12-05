using Microsoft.AspNetCore.SignalR;
using Novolis.Chat.Abstractions;
using Novolis.Chat.Directory;

namespace Novolis.Chat.Hosting.AspNetCore;

internal static class ChatHubSignalRelay
{
    public static async Task RelayAsync(
        IHubCallerClients clients,
        ChatDirectory directory,
        string connectionId,
        string channel,
        string kind,
        string payload,
        string? toNick,
        string conversationKey,
        string fromNick)
    {
        ApplyVideoMembership(directory, connectionId, channel, kind, conversationKey);

        var envelope = new ChatSignalEnvelope(
            channel,
            fromNick,
            kind,
            payload,
            toNick,
            conversationKey);

        if (toNick is not null)
        {
            await SendDirected(clients, directory, channel, toNick, envelope).ConfigureAwait(false);
            return;
        }

        await clients.OthersInGroup(channel).SendAsync("Signal", envelope).ConfigureAwait(false);
    }

    public static string NormalizeKind(string kind)
    {
        kind = (kind ?? string.Empty).Trim().ToLowerInvariant();
        if (kind.Length == 0)
            throw new HubException("Signal kind required.");
        return kind;
    }

    static void ApplyVideoMembership(
        ChatDirectory directory,
        string connectionId,
        string channel,
        string kind,
        string conversationKey)
    {
        switch (kind)
        {
            case "video-join":
                if (!directory.TryJoinVideo(channel, connectionId, conversationKey))
                {
                    throw new HubException(
                        $"Video mesh full (max {directory.VideoParticipantLimit}).");
                }
                break;
            case "video-part":
                directory.TryPartVideo(channel, connectionId, conversationKey);
                break;
            case "offer":
            case "answer":
            case "ice":
                break;
            default:
                throw new HubException($"Unknown signal kind '{kind}'.");
        }
    }

    static async Task SendDirected(
        IHubCallerClients clients,
        ChatDirectory directory,
        string channel,
        string toNick,
        ChatSignalEnvelope envelope)
    {
        var targetConnection = directory.FindConnectionForNick(channel, toNick);
        if (targetConnection is null)
            throw new HubException($"Unknown nick '{toNick}'.");
        await clients.Client(targetConnection).SendAsync("Signal", envelope).ConfigureAwait(false);
    }
}