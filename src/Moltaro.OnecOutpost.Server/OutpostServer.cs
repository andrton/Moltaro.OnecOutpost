using System.Security.Cryptography;
using System.Text.Json;
using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Protocol.Codec;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Outcomes;
using Moltaro.OnecOutpost.Protocol.Signing;
using Moltaro.OnecOutpost.Server.Signing;
using Moltaro.OnecOutpost.Server.Store;
using Moltaro.Signals;

namespace Moltaro.OnecOutpost.Server;

// The IOutpostServer that AddOutpostServer registers. Each member checks its arguments, in the order of the rules of
// names, and then its token: a token that is cancelled already gives a cancelled task before the store is opened. The
// members of pairing, the list of agents, renaming, revocation and release give what the store gives.
//
// A Read or a Write finds the command that its caller key names, or creates a signed one for the agent that holds its
// base, and then waits for its outcome (concept rules 4, 6, 7, 11, 12). While its command waits in a queue that moves,
// it renews the command, which moves its take deadline on. Nodes share nothing in memory (principle 6): a call learns
// of an outcome through the signals, on the key of its command, and then reads the store, and the poll of the agent
// learns of a new command and of an outcome on the key of the agent. Each set comes after the commit it announces. A
// set that the Signals host did not confirm is ignored: every waiter reads the store again by a deadline of its own.
//
// A set after a commit, here or in the endpoints, is started without a token: the commit happened, so a caller that
// cancels or an agent that goes away must not skip the wake. Whoever waits for the set waits with its own token, so a
// cancellation releases it at once (principle 10), and the set left behind ends on its own: in-process at once, and on
// a client of a Signals host with the host's answer, or at the latest when the client declares the connection dead,
// by its DeadPeerTimeout. SignalSets.SetAfterCommitAsync does both.
internal sealed class OutpostServer : IOutpostServer
{
    // The secret of a pairing token: 16 random bytes, 128 bits (§5 of docs/protocol.md).
    private const int PairingSecretLength = 16;

    // The validated copy that AddOutpostServer keeps; nothing changes it.
    private readonly OutpostServerOptions _options;

    private readonly ISignals _signals;

    private readonly OutpostStore _store;

    // The signing key, which a pairing token, a new command and a renewal take from it before they change the store.
    private readonly SigningKeyHolder _signingKeys;

    internal OutpostServer(
        OutpostServerOptions options,
        ISignals signals,
        OutpostStore store,
        SigningKeyHolder signingKeys)
    {
        _options = options;
        _signals = signals;
        _store = store;
        _signingKeys = signingKeys;
    }

    public Task<OutpostPairingToken> CreatePairingTokenAsync(string agentName, CancellationToken cancellationToken)
    {
        OutpostNames.CheckAgentName(agentName, nameof(agentName));

        return CreatePairingTokenCoreAsync(agentName, cancellationToken);
    }

    // Without arguments to check, the whole member runs in its task, so a cancelled token gives a cancelled task.
    public async Task<IReadOnlyList<OutpostAgent>> GetAgentsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return await _store.ListAgentsAsync(cancellationToken);
    }

    // The name is in the store alone: no signal, since neither the agent nor a waiting call reads it.
    public Task<bool> RenameAgentAsync(Guid agentId, string agentName, CancellationToken cancellationToken)
    {
        OutpostNames.CheckAgentName(agentName, nameof(agentName));

        return RenameAgentCoreAsync(agentId, agentName, cancellationToken);
    }

    // The calls that wait for the commands that the revocation ended learn of it once it is committed (rule 13).
    public async Task<bool> RevokeAgentAsync(Guid agentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Revocation revocation = await _store.RevokeAgentAsync(agentId, cancellationToken);

        foreach (Guid commandId in revocation.Ended)
        {
            await _signals.SetAfterCommitAsync(_options.SignalKey(commandId), cancellationToken);
        }

        return revocation.Revoked;
    }

    public Task<OutpostReleaseResultEnum> ReleaseBaseAsync(string baseKey, CancellationToken cancellationToken)
    {
        OutpostNames.CheckBaseKey(baseKey, nameof(baseKey));

        return ReleaseBaseCoreAsync(baseKey, cancellationToken);
    }

    public Task<OutpostOutcome> ReadAsync(OutpostReadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        OutpostNames.CheckBaseKey(request.BaseKey, nameof(request.BaseKey));

        if (request.CallerKey is not null)
        {
            OutpostNames.CheckCallerKey(request.CallerKey, nameof(request.CallerKey));
        }

        OutpostNames.CheckScript(request.Script, nameof(request.Script));
        JsonDocument parameters = ParameterChecks.Check(request.Script, request.Parameters, _options.CommandSizeLimit);

        return CallAsync(
            OutpostModeEnum.Read,
            request.BaseKey,
            request.CallerKey,
            request.Script,
            parameters,
            cancellationToken);
    }

    public Task<OutpostOutcome> WriteAsync(OutpostWriteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        OutpostNames.CheckBaseKey(request.BaseKey, nameof(request.BaseKey));
        OutpostNames.CheckCallerKey(request.CallerKey, nameof(request.CallerKey));
        OutpostNames.CheckScript(request.Script, nameof(request.Script));
        JsonDocument parameters = ParameterChecks.Check(request.Script, request.Parameters, _options.CommandSizeLimit);

        return CallAsync(
            OutpostModeEnum.Write,
            request.BaseKey,
            request.CallerKey,
            request.Script,
            parameters,
            cancellationToken);
    }

    // The core of a member with arguments runs after their checks, which the call itself throws. An exception inside an
    // async method ends its task, so a cancelled token gives a cancelled task here.
    private async Task<OutpostPairingToken> CreatePairingTokenCoreAsync(
        string agentName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The key comes first, so that a key that cannot be obtained fails the call before the store changes.
        ServerSigningKey signingKey = await _signingKeys.GetAsync(cancellationToken);

        Guid agentId = Guid.NewGuid();
        byte[] secret = RandomNumberGenerator.GetBytes(PairingSecretLength);

        // Truncated to whole microseconds, the step of a timestamptz, so that ExpiresAt is the expiry the store keeps:
        // a later one would promise a moment at which the token no longer works.
        DateTimeOffset expiresAt = _options.TimeProvider.GetUtcNow() + _options.PairingTokenLifetime;
        expiresAt = expiresAt.AddTicks(-(expiresAt.Ticks % TimeSpan.TicksPerMicrosecond));

        await _store.CreatePairingTokenAsync(agentId, agentName, secret, expiresAt, cancellationToken);

        string token = new OutpostPairingTokenText(agentId, secret, signingKey.Fingerprint).Write();

        return new OutpostPairingToken(agentId, token, expiresAt);
    }

    private async Task<bool> RenameAgentCoreAsync(
        Guid agentId,
        string agentName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return await _store.RenameAgentAsync(agentId, agentName, cancellationToken);
    }

    private async Task<OutpostReleaseResultEnum> ReleaseBaseCoreAsync(
        string baseKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return await _store.ReleaseBaseAsync(baseKey, cancellationToken);
    }

    // A Read or a Write keeps its parameter snapshot until admission is final. If the purge removes a command the
    // call found, it admits the original request once more (concept rule 4).
    private async Task<OutpostOutcome> CallAsync(
        OutpostModeEnum mode,
        string baseKey,
        string? callerKey,
        string script,
        JsonDocument parameters,
        CancellationToken cancellationToken)
    {
        Guid commandId;

        using (parameters)
        {
            (CommandMatch? command, OutpostOutcome? rejection) = await AdmitCommandAsync(
                mode,
                baseKey,
                callerKey,
                script,
                parameters.RootElement,
                cancellationToken);

            if (command is { Created: false })
            {
                OutpostOutcome? outcome = await WaitForOutcomeAsync(command.Id, cancellationToken);

                if (outcome is not null)
                {
                    return outcome;
                }

                (command, rejection) = await AdmitCommandAsync(
                    mode,
                    baseKey,
                    callerKey,
                    script,
                    parameters.RootElement,
                    cancellationToken);
            }

            if (rejection is not null)
            {
                return rejection;
            }

            commandId = command!.Id;
        }

        return await WaitForOutcomeAsync(commandId, cancellationToken)
            ?? throw new InvalidOperationException($"Command {commandId} disappeared while waiting for its outcome.");
    }

    // Checks the caller key, base and agent in the order of IOutpostServer. Gives a matching command or the outcome
    // of the admission checks.
    private async Task<(CommandMatch? Command, OutpostOutcome? Rejection)> AdmitCommandAsync(
        OutpostModeEnum mode,
        string baseKey,
        string? callerKey,
        string script,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string parametersText = parameters.GetRawText();
        CommandMatch? command = null;

        // Rule 4: a key that names a command makes the call follow it, before any check of its base or agent.
        if (callerKey is not null)
        {
            command = await _store.FindCallerKeyAsync(
                baseKey,
                callerKey,
                mode,
                script,
                parametersText,
                cancellationToken);
        }

        if (command is null)
        {
            BaseHolder? holder = await _store.FindBaseAsync(baseKey, cancellationToken);

            if (holder is null)
            {
                return (null, OutpostOutcome.Refused(null, OutpostCodes.UnknownBase));
            }

            // The modes are those of the newest poll of the holder: every key it declares opens Read, and Write
            // where it opens it (§6.2), so a key it no longer declares opens neither.
            bool open = mode == OutpostModeEnum.Write ? holder.WriteOpen : holder.Declared;

            if (!open)
            {
                return (null, OutpostOutcome.Refused(null, OutpostCodes.ModeClosed));
            }

            // Rule 6: no command for an agent that is not connected. The store decides it again when it creates
            // the command, under the lock of the agent row.
            if (holder.Connected)
            {
                command = await CreateCommandAsync(
                    holder.AgentId,
                    mode,
                    baseKey,
                    callerKey,
                    script,
                    parameters,
                    cancellationToken);
            }

            // Rule 4: a call whose key names a command never gets Unavailable, so a command that another call
            // created with the key meanwhile is followed.
            if (command is null && callerKey is not null)
            {
                command = await _store.FindCallerKeyAsync(
                    baseKey,
                    callerKey,
                    mode,
                    script,
                    parametersText,
                    cancellationToken);
            }

            if (command is null)
            {
                return (null, OutpostOutcome.Unavailable());
            }
        }

        if (!command.Same)
        {
            return (null, OutpostOutcome.Refused(null, OutpostCodes.CallerKeyConflict));
        }

        return (command, null);
    }

    // Writes the command of §7, signs its bytes and stores them as they are, with the deadline and the skew that were
    // signed; or finds the command that holds its base and caller key. Null when the agent is no longer connected or
    // was revoked (rules 6, 13). Times and durations are truncated to the millisecond, as §2 writes them, so that the
    // store judges the command by the values the agent reads.
    //
    // The key is taken first, before the command is issued and stored, so that a key that cannot be obtained fails the
    // call and changes nothing. A call that finds the command of its caller key at once never comes here, and needs the
    // key only to renew that command.
    private async Task<CommandMatch?> CreateCommandAsync(
        Guid agentId,
        OutpostModeEnum mode,
        string baseKey,
        string? callerKey,
        string script,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        ServerSigningKey signingKey = await _signingKeys.GetAsync(cancellationToken);

        (DateTimeOffset issued, DateTimeOffset deadline) = IssueNow();
        TimeSpan skew = OutpostForms.ToMilliseconds(_options.ClockSkew);

        OutpostCommandMessage message = new(
            OutpostProtocol.Version,
            Guid.NewGuid(),
            agentId,
            baseKey,
            mode,
            callerKey,
            script,
            parameters,
            issued,
            deadline,
            skew,
            _options.OutcomeSizeLimit);

        byte[] bytes = OutpostCodec.Write(message);

        CommandRow command = new()
        {
            Id = message.Id,
            AgentId = agentId,
            BaseKey = baseKey,
            Mode = mode,
            CallerKey = callerKey,
            Bytes = bytes,
            Signature = signingKey.SignCommand(bytes),
            Deadline = deadline,
            Skew = skew,
            OutcomeLimit = message.OutcomeLimit,
            Phase = CommandPhaseEnum.Waiting,
        };

        CommandMatch? match = await _store.CreateCommandAsync(command, cancellationToken);

        // The held poll of the agent takes the new command once it is woken.
        if (match is { Created: true })
        {
            await _signals.SetAfterCommitAsync(_options.SignalKey(agentId), cancellationToken);
        }

        return match;
    }

    // Moves the take deadline of a command that waits in a queue that moves to TakeTimeout from now (rule 7): signs the
    // same command with a new time of issue and a new deadline, and has the store keep them in place of the old. Gives
    // the new deadline, or null when the queue does not move, when the deadline has passed, or when the store did not
    // renew the command, for example because a poll took it meanwhile or because its agent is not connected.
    //
    // The command is read from the bytes of the store, whose signature the codec verifies first: the server signs again
    // only what it signed before. It judges the deadline by those bytes too, so that no change of the store's own column
    // gives new life to a command that expired.
    private async Task<DateTimeOffset?> RenewCommandAsync(Guid commandId, CancellationToken cancellationToken)
    {
        OutpostSignedCommand? stored = await _store.FindInMovingQueueAsync(
            commandId,
            _options.TakeTimeout,
            cancellationToken);

        if (stored is null)
        {
            return null;
        }

        ServerSigningKey signingKey = await _signingKeys.GetAsync(cancellationToken);
        using ECDsa publicKey = OutpostKeys.ImportPublicKey(signingKey.PublicKey);

        OutpostCommandMessage message = OutpostCodec.ReadCommand(publicKey, stored);
        (DateTimeOffset issued, DateTimeOffset deadline) = IssueNow();

        if (message.Deadline <= issued)
        {
            return null;
        }

        byte[] bytes = OutpostCodec.Write(message with { Issued = issued, Deadline = deadline });
        OutpostSignedCommand signed = new(bytes, signingKey.SignCommand(bytes));

        bool renewed = await _store.RenewCommandAsync(
            message.Agent,
            commandId,
            signed,
            deadline,
            _options.TakeTimeout,
            cancellationToken);

        return renewed ? deadline : null;
    }

    // The time of issue and the take deadline of a command signed now, truncated to the millisecond as §2 writes them.
    private (DateTimeOffset Issued, DateTimeOffset Deadline) IssueNow()
    {
        DateTimeOffset issued = OutpostForms.ToMilliseconds(_options.TimeProvider.GetUtcNow());

        return (issued, OutpostForms.ToMilliseconds(issued + _options.TakeTimeout));
    }

    // Subscribe to the key of the command, then pass and wait until a pass reads its outcome (rule 12) or finds
    // the row absent. A pass makes the change that time made due and reads the outcome, or when time can next end
    // the command. Each wait ends when it is woken, when the command is due, or PollTimeout after it starts, so that
    // a set that was lost costs at most that; the deadline is on the clock of the options, which the Signals host
    // does not share. After any wait the caller's token is checked first: a cancelled call leaves its command as it is.
    //
    // While no poll took the command, a wait lasts at most a third of TakeTimeout, and a pass that finds a third or more
    // of it gone tries to renew the command (rule 7), so that a try that did not renew it leaves one more before the
    // deadline. Nothing else renews a command: once no call waits for it, it expires within TakeTimeout.
    private async Task<OutpostOutcome?> WaitForOutcomeAsync(Guid commandId, CancellationToken cancellationToken)
    {
        TimeSpan third = _options.TakeTimeout / 3;

        // A group of its own, so that a set of the key wakes every call that waits for the command. A set that came
        // before the subscription was open on the host is covered by the pass that follows its Joined.
        using ISignalSubscription wakes = _signals.Subscribe(
            _options.SignalKey(commandId),
            Guid.NewGuid().ToString("N"));

        while (true)
        {
            CommandPass? pass = await _store.PassCommandAsync(commandId, cancellationToken);

            if (pass is null || pass.Outcome is not null)
            {
                return pass?.Outcome;
            }

            DateTimeOffset due = pass.Due;
            TimeSpan delay = _options.PollTimeout;

            if (pass.Waiting)
            {
                if (due - _options.TimeProvider.GetUtcNow() <= _options.TakeTimeout - third)
                {
                    due = await RenewCommandAsync(commandId, cancellationToken) ?? due;
                }

                delay = third < delay ? third : delay;
            }

            // A due moment that has passed gives a delay of zero, and the next pass makes the change it made due.
            TimeSpan untilDue = due - _options.TimeProvider.GetUtcNow();
            delay = untilDue < delay ? untilDue : delay;

            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            using CancellationTokenSource waitEnds = new(delay, _options.TimeProvider);
            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                waitEnds.Token);

            try
            {
                await wakes.WaitAsync(null, wait.Token);
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested)
            {
                // The wait is over, by its time or by the caller, whom the check below answers.
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
