using Microsoft.AspNetCore.SignalR;
using Novolis.Chat.Abstractions;
using Novolis.Chat.Directory;

namespace Novolis.Chat.Hosting.AspNetCore;

internal static class ChatHubChannelRules
{
    public static string NormalizeChannel(string channel)
    {
        try
        {
            return ChannelId.Parse(channel).NormalizedName;
        }
        catch (ArgumentException exception)
        {
            throw new HubException(exception.Message);
        }
    }

    public static void EnsureKnownChannel(ChatDirectory directory, string channel)
    {
        if (!directory.IsKnownChannel(channel))
            throw new HubException($"Unknown channel '{channel}'.");
    }

    public static void EnsureJoined(ChatDirectory directory, string connectionId, string channel)
    {
        EnsureKnownChannel(directory, channel);
        var current = directory.FindChannelForConnection(connectionId);
        if (!string.Equals(current, channel, StringComparison.OrdinalIgnoreCase))
            throw new HubException("Join the channel before using this operation.");
    }
}