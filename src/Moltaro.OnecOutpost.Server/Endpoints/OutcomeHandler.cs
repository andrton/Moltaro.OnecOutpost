using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Protocol.Codec;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Signing;
using Moltaro.OnecOutpost.Server.Signing;
using Moltaro.OnecOutpost.Server.Store;
using Moltaro.Signals;

namespace Moltaro.OnecOutpost.Server.Endpoints;

// The endpoint of `outcome` (§6.3 of docs/protocol.md). It makes the checks of §9 before the body, with the body limit
// of §10 that follows OutcomeSizeLimit, so that the web server's own default never refuses an outcome within it, and
// reads the body within that limit. Then, in the order of §6.3, each failure with its signed refusal of §9: the
// signature and the body by §2, the size of the outcome against the limit of its command, and the outcome object by §8
// for the mode of its command. For a command that the server does not know, the limit is OutcomeSizeLimit and either
// mode will do.
//
// The store keeps the first outcome of a command from the agent it was handed to, or one that replaces an outcome the
// server set (rule 11); every other is confirmed and changes nothing. The calls that wait for the command, and the held
// poll of the agent, whose worker may be free now (rule 8), learn of a kept outcome through the signals, once it is
// committed.
//
// The signing key is taken once the agent is found paired and not revoked, and before the body is read, so before an
// outcome is kept or any answer, a signed refusal included, is signed: a key that cannot be obtained fails the request
// and changes nothing.
internal sealed class OutcomeHandler
{
    private readonly OutpostStore _store;

    private readonly SigningKeyHolder _signingKeys;

    private readonly ISignals _signals;

    // The validated copy that AddOutpostServer keeps; nothing changes it.
    private readonly OutpostServerOptions _options;

    public OutcomeHandler(
        OutpostStore store,
        SigningKeyHolder signingKeys,
        ISignals signals,
        OutpostServerOptions options)
    {
        _store = store;
        _signingKeys = signingKeys;
        _signals = signals;
        _options = options;
    }

    public async Task HandleAsync(HttpContext context)
    {
        int bodyLimit = _options.OutcomeSizeLimit + OutpostProtocol.OutcomeEnvelopeAllowance;

        if (!AgentRequests.CheckHeaders(context, out Guid agentId, out byte[]? signature)
            || !AgentRequests.CheckLength(context, bodyLimit))
        {
            return;
        }

        AgentRow? agent = await AgentRequests.FindPairedAgentAsync(context, _store, agentId);

        if (agent is null)
        {
            return;
        }

        ServerSigningKey signingKey = await _signingKeys.GetAsync(context.RequestAborted);

        byte[]? body = await AgentRequests.ReadBodyAsync(context);

        if (body is null)
        {
            return;
        }

        OutpostOutcomeRequest request;
        JsonDocument read;

        try
        {
            // A paired agent has the key that its pairing registered in the form of §2.
            using ECDsa agentKey = OutpostKeys.ImportPublicKey(agent.PublicKey);

            request = OutpostCodec.ReadOutcomeRequest(agentKey, agentId, body, signature, out read);
        }
        catch (OutpostProtocolException exception)
        {
            await WriteRefusalAsync(context, signingKey, agentId, body, exception.Code);

            return;
        }

        // The body as it was read by §2, whose outcome member §8 is applied to without reading it again. The message
        // read from it refers to it until the outcome is kept.
        using (read)
        {
            CommandLimits? limits = await _store.FindCommandLimitsAsync(request.Command, context.RequestAborted);

            // The size of an outcome is the length of its object as it came (§8).
            if (request.Outcome.Length > (limits?.OutcomeLimit ?? _options.OutcomeSizeLimit))
            {
                await WriteRefusalAsync(context, signingKey, agentId, body, OutpostProtocolCodes.ResultTooLarge);

                return;
            }

            OutpostOutcomeMessage message;

            try
            {
                message = OutpostCodec.ReadRequestOutcome(limits?.Mode, read);
            }
            catch (OutpostProtocolException exception)
            {
                await WriteRefusalAsync(context, signingKey, agentId, body, exception.Code);

                return;
            }

            bool kept = await _store.KeepOutcomeAsync(
                agentId,
                request.Command,
                message,
                request.Outcome,
                context.RequestAborted);

            // Both sets go out even when the agent goes away meanwhile, as OutpostServer says: both are started before
            // either is waited for.
            if (kept)
            {
                await Task.WhenAll(
                    _signals.SetAfterCommitAsync(_options.SignalKey(request.Command), context.RequestAborted),
                    _signals.SetAfterCommitAsync(_options.SignalKey(agentId), context.RequestAborted));
            }
        }

        byte[] answer = OutpostCodec.Write(new OutpostOutcomeAnswer(_options.TimeProvider.GetUtcNow(), request.Command));

        await AgentAnswers.WriteSignedAsync(
            context,
            signingKey,
            OutpostRequestKindEnum.Outcome,
            agentId,
            StatusCodes.Status200OK,
            body,
            answer);
    }

    private async Task WriteRefusalAsync(
        HttpContext context,
        ServerSigningKey signingKey,
        Guid agentId,
        byte[] body,
        string code)
    {
        await AgentAnswers.WriteRefusalAsync(
            context,
            signingKey,
            OutpostRequestKindEnum.Outcome,
            agentId,
            body,
            code,
            _options.TimeProvider.GetUtcNow());
    }
}
