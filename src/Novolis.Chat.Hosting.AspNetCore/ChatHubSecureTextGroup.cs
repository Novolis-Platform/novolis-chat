using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Novolis.Chat.Abstractions;
using Novolis.Chat.Directory;
using Novolis.Messaging.SecureText;
using Novolis.Security.SecureText;

namespace Novolis.Chat.Hosting.AspNetCore;

internal static class ChatHubSecureTextGroup
{
    public static async Task SendAsync(
        IHubCallerClients clients,
        ChatDirectory directory,
        IChatHistoryStore store,
        ILogger logger,
        string channel,
        Guid groupId,
        IReadOnlyList<SecureTextGroupEnvelopeInputDto> envelopes,
        ChatFrameAnnotations? annotations,
        string fromNick,
        Func<byte[], string, SecureTextEnvelope> deserializeEnvelope)
    {
        channel = ChatHubChannelRules.NormalizeChannel(channel);
        ChatHubChannelRules.EnsureKnownChannel(directory, channel);

        var group = directory.TryGetSecureTextGroup(channel, groupId);
        ValidateGroupReady(group);

        var senderBundle = directory.TryGetDeviceBundle(channel, fromNick);
        ValidateSenderMember(directory, channel, groupId, fromNick, senderBundle);

        var expectedRecipients = ExpectedRecipients(group!, senderBundle!.DeviceId);
        ValidateEnvelopeCoverage(envelopes, expectedRecipients);

        var sent = BuildRelays(
            directory,
            channel,
            groupId,
            group!,
            envelopes,
            annotations,
            fromNick,
            senderBundle,
            expectedRecipients,
            deserializeEnvelope);

        await PersistRelays(store, logger, groupId, sent).ConfigureAwait(false);
        await DispatchRelays(clients, sent).ConfigureAwait(false);
    }

    static void ValidateGroupReady(SecureTextGroupDto? group)
    {
        if (group is null || group.ApprovedDeviceIds.Count != group.Members.Count)
        {
            throw new HubException(
                "Every group device must explicitly approve this membership before messaging.");
        }
    }

    static void ValidateSenderMember(
        ChatDirectory directory,
        string channel,
        Guid groupId,
        string fromNick,
        SecureTextPublicBundle? senderBundle)
    {
        if (senderBundle is null
            || !directory.IsSecureTextGroupMember(channel, groupId, fromNick, senderBundle.DeviceId))
        {
            throw new HubException("The sender device is not an active protected group member.");
        }
    }

    static SecureTextGroupMemberDto[] ExpectedRecipients(
        SecureTextGroupDto group,
        Guid senderDeviceId) =>
        group.Members
            .Where(member => member.DeviceId != senderDeviceId)
            .OrderBy(member => member.DeviceId)
            .ToArray();

    static void ValidateEnvelopeCoverage(
        IReadOnlyList<SecureTextGroupEnvelopeInputDto>? envelopes,
        SecureTextGroupMemberDto[] expectedRecipients)
    {
        if (envelopes is null
            || envelopes.Count != expectedRecipients.Length
            || envelopes.Select(envelope => envelope.RecipientDeviceId).Distinct().Count() != envelopes.Count)
        {
            throw new HubException("A separate protected envelope is required for every group recipient.");
        }
    }

    static List<(SecureTextGroupRelayEnvelopeDto Relay, string ConnectionId)> BuildRelays(
        ChatDirectory directory,
        string channel,
        Guid groupId,
        SecureTextGroupDto group,
        IReadOnlyList<SecureTextGroupEnvelopeInputDto> envelopes,
        ChatFrameAnnotations? annotations,
        string fromNick,
        SecureTextPublicBundle senderBundle,
        SecureTextGroupMemberDto[] expectedRecipients,
        Func<byte[], string, SecureTextEnvelope> deserializeEnvelope)
    {
        var sent = new List<(SecureTextGroupRelayEnvelopeDto Relay, string ConnectionId)>();
        foreach (var expected in expectedRecipients)
            sent.Add(BuildRelayForRecipient(
                directory,
                channel,
                groupId,
                group,
                envelopes,
                annotations,
                fromNick,
                senderBundle,
                expected,
                deserializeEnvelope));
        return sent;
    }

    static (SecureTextGroupRelayEnvelopeDto Relay, string ConnectionId) BuildRelayForRecipient(
        ChatDirectory directory,
        string channel,
        Guid groupId,
        SecureTextGroupDto group,
        IReadOnlyList<SecureTextGroupEnvelopeInputDto> envelopes,
        ChatFrameAnnotations? annotations,
        string fromNick,
        SecureTextPublicBundle senderBundle,
        SecureTextGroupMemberDto expected,
        Func<byte[], string, SecureTextEnvelope> deserializeEnvelope)
    {
        var input = envelopes.SingleOrDefault(
            envelope => envelope.RecipientDeviceId == expected.DeviceId);
        if (input is null
            || input.Envelope is null
            || input.Envelope.Length > SecureTextEnvelopeCodec.GetMaximumSerializedBytes())
        {
            throw new HubException("A protected group envelope is invalid.");
        }

        var protectedEnvelope = deserializeEnvelope(
            input.Envelope,
            "A protected group envelope is invalid.");
        ValidateEnvelopeMembership(groupId, senderBundle, expected, protectedEnvelope);

        var targetConnection = directory.FindConnectionForDevice(channel, expected.DeviceId);
        if (targetConnection is null)
            throw new HubException("Every protected group member must be connected.");

        var frame = ChatFrame.Create(
            channel,
            protectedEnvelope.Header.MessageId,
            fromNick,
            expected.Nick,
            protectedEnvelope.Header.SentAtUtc,
            annotations?.Thread,
            annotations?.Parent,
            annotations?.Reaction);
        return (
            new SecureTextGroupRelayEnvelopeDto(frame, groupId, group.Name, input.Envelope),
            targetConnection);
    }

    static void ValidateEnvelopeMembership(
        Guid groupId,
        SecureTextPublicBundle senderBundle,
        SecureTextGroupMemberDto expected,
        SecureTextEnvelope protectedEnvelope)
    {
        var expectedConversation = SecureTextConversationId.DeriveForGroupMember(
            SecureTextGroupId.FromGuid(groupId),
            SecureTextDeviceId.FromGuid(senderBundle.DeviceId),
            SecureTextDeviceId.FromGuid(expected.DeviceId));
        if (protectedEnvelope.Header.SenderDeviceId.Value != senderBundle.DeviceId
            || protectedEnvelope.Header.RecipientDeviceId.Value != expected.DeviceId
            || protectedEnvelope.Header.ConversationId != expectedConversation)
        {
            throw new HubException("A protected group envelope does not match the approved membership.");
        }
    }

    static async Task PersistRelays(
        IChatHistoryStore store,
        ILogger logger,
        Guid groupId,
        List<(SecureTextGroupRelayEnvelopeDto Relay, string ConnectionId)> sent)
    {
        try
        {
            foreach (var entry in sent)
                await store.AppendGroupAsync(entry.Relay).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Could not append protected group {GroupId} messages to chat history.",
                groupId);
            throw new HubException("The protected group message could not be stored.");
        }
    }

    static async Task DispatchRelays(
        IHubCallerClients clients,
        List<(SecureTextGroupRelayEnvelopeDto Relay, string ConnectionId)> sent)
    {
        foreach (var entry in sent)
        {
            await clients.Client(entry.ConnectionId)
                .SendAsync("SecureTextGroup", entry.Relay)
                .ConfigureAwait(false);
        }
    }
}