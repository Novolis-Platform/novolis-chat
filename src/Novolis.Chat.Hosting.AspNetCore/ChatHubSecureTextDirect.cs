using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Novolis.Chat.Abstractions;
using Novolis.Chat.Directory;
using Novolis.Messaging.SecureText;
using Novolis.Security.SecureText;

namespace Novolis.Chat.Hosting.AspNetCore;

internal static class ChatHubSecureTextDirect
{
    public static async Task SendAsync(
        IHubCallerClients clients,
        ChatDirectory directory,
        IChatHistoryStore store,
        ILogger logger,
        string channel,
        string toNick,
        byte[] envelope,
        ChatFrameAnnotations? annotations,
        string fromNick,
        Func<byte[], string, SecureTextEnvelope> deserializeEnvelope)
    {
        channel = ChatHubChannelRules.NormalizeChannel(channel);
        ChatHubChannelRules.EnsureKnownChannel(directory, channel);
        if (string.IsNullOrWhiteSpace(toNick))
            throw new HubException("A recipient is required.");
        if (envelope is null
            || envelope.Length > SecureTextEnvelopeCodec.GetMaximumSerializedBytes())
        {
            throw new HubException("The protected envelope length is invalid.");
        }

        var protectedEnvelope = deserializeEnvelope(envelope, "The protected envelope is invalid.");
        ValidateSender(directory, channel, fromNick, protectedEnvelope);

        var targetBundle = directory.TryGetDeviceBundle(channel, toNick);
        ValidateRecipient(targetBundle, protectedEnvelope, toNick);

        var targetConnection = directory.FindConnectionForDevice(channel, targetBundle!.DeviceId);
        if (targetConnection is null)
            throw new HubException("The selected peer is not connected.");

        var frame = ChatFrame.Create(
            channel,
            protectedEnvelope.Header.MessageId,
            fromNick,
            toNick.Trim(),
            protectedEnvelope.Header.SentAtUtc,
            annotations?.Thread,
            annotations?.Parent,
            annotations?.Reaction);
        var relay = new SecureTextRelayEnvelopeDto(frame, envelope);
        await AppendOrThrow(store, logger, relay, frame.MessageId).ConfigureAwait(false);
        await clients.Client(targetConnection).SendAsync("SecureText", relay).ConfigureAwait(false);
    }

    static void ValidateSender(
        ChatDirectory directory,
        string channel,
        string fromNick,
        SecureTextEnvelope protectedEnvelope)
    {
        if (!directory.IsRegisteredDevice(
                channel,
                fromNick,
                protectedEnvelope.Header.SenderDeviceId.Value))
        {
            throw new HubException("The protected envelope sender device is not registered for this connection.");
        }
    }

    static void ValidateRecipient(SecureTextPublicBundle? targetBundle, SecureTextEnvelope protectedEnvelope, string toNick)
    {
        if (targetBundle is null
            || targetBundle.DeviceId != protectedEnvelope.Header.RecipientDeviceId.Value)
        {
            throw new HubException("The protected envelope recipient does not match the selected peer.");
        }
    }

    static async Task AppendOrThrow(
        IChatHistoryStore store,
        ILogger logger,
        SecureTextRelayEnvelopeDto relay,
        Guid messageId)
    {
        try
        {
            await store.AppendAsync(relay).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Could not append protected direct message {MessageId} to chat history.",
                messageId);
            throw new HubException("The protected message could not be stored.");
        }
    }
}