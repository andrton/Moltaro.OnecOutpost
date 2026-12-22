using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Server.Store;
using Moltaro.OnecOutpost.Server.Tests.Store;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using static Moltaro.OnecOutpost.Server.Tests.Calls.CommandQueue;

namespace Moltaro.OnecOutpost.Server.Tests.Calls;

// The end of the wait behind a running command, over loopback HTTP with the fake clock (concept rules 7 and 8). The
// take deadline of a command moves on only while a call waits for it, its agent is connected, and another command of its
// base and mode runs or, once a poll took it, ended since the waiting one was last signed. Once one of these no longer
// holds, the command ends as Expired at most TakeTimeout after its last renewal, so no wait is endless and nothing that
// nobody waits for runs later.
[Trait("Requires", "PostgreSQL")]
public sealed class CommandQueueExpiryTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string CallerKey = "report-17";

    private const string OtherBase = "warehouse";

    // The lease grace of a node on which the agent stays connected by one poll while a test moves the clock.
    private static readonly TimeSpan LongGrace = TimeSpan.FromMinutes(1);

    // The caller goes away after one renewal. The command that ran ends when the take deadline comes, and the worker is
    // free: the next poll is held, and hands out only the new command that a repeat with the caller key creates.
    [Fact]
    public async Task A_command_whose_call_was_cancelled_expires_TakeTimeout_after_its_last_renewal_and_no_later_poll_gets_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "calls_queue_expiry_cancelled",
            options => options.LeaseGrace = LongGrace,
            cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostCommandMessage running = await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        (Task<OutpostOutcome> call, CommandRow created) = await WaitBehindAsync(
            server,
            agent,
            CallerKey,
            caller.Token,
            cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        DateTimeOffset deadline = server.Clock.GetUtcNow() + TakeTimeout;

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        server.Clock.Advance(TakeTimeout);
        await EndAsync(agent, running.Id, cancellationToken);
        (Task<OutpostOutcome> repeat, OutpostCommandMessage taken) = await server.HandOutAsync(
            agent,
            Poll(agent, 1),
            () => TestCalls.CallAsync(server.Server, "read", CallerKey, cancellationToken),
            cancellationToken);
        await EndAsync(agent, taken.Id, cancellationToken);
        OutpostOutcome outcome = await repeat;

        Assert.NotEqual(created.Id, taken.Id);
        Assert.Equal(OutpostOutcomeKindEnum.Succeeded, outcome.Kind);
        Assert.Equal(taken.Id, outcome.CommandId);
        await AssertExpiredAsync(server, created.Id, deadline, cancellationToken);
    }

    // The node of the only call stops after one renewal, and its Signals host with it, so the call ends there. The
    // agent polls the other node, on which nothing waits for the command: a poll with a free worker is held to its end
    // without it. Without the host no set wakes a poll, so the new command of a repeat with the caller key, which the
    // expiry of the old one freed (rule 4), is created before the poll that takes it.
    [Fact]
    public async Task A_command_whose_only_waiting_call_was_on_a_node_that_stopped_expires_TakeTimeout_after_its_last_renewal()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using TwoNodes nodes = await TwoNodes.StartAsync(
            postgres,
            "calls_queue_expiry_stopped_node",
            options => options.LeaseGrace = LongGrace,
            cancellationToken);
        using TestAgent agent = await nodes.Second.PairAgentAsync(cancellationToken);
        OutpostCommandMessage running = await RunAsync(nodes.Second, agent, Poll(agent, 1), cancellationToken);
        (Task<OutpostOutcome> call, CommandRow created) = await WaitBehindAsync(
            nodes.First,
            agent,
            CallerKey,
            cancellationToken,
            cancellationToken);
        await PassThirdAsync(nodes.First, 1, cancellationToken);
        DateTimeOffset deadline = nodes.Clock.GetUtcNow() + TakeTimeout;

        await nodes.StopAsync(nodes.First, cancellationToken);
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => call);
        nodes.Clock.Advance(TakeTimeout);
        await EndAsync(agent, running.Id, cancellationToken);
        OutpostPollRequest free = Poll(agent, 1);
        Task<AgentAnswer> held = await nodes.Second.HoldPollAsync(agent, free, cancellationToken);
        nodes.Clock.Advance(Hold);
        Assert.Empty(agent.ReadPollAnswer(free, await held).Commands);

        _ = TestCalls.CallAsync(nodes.Second.Server, "read", CallerKey, cancellationToken);
        await nodes.Second.WaitForTimersAtAsync(nodes.Clock.GetUtcNow() + Third, 1, cancellationToken);
        OutpostCommandMessage taken = agent.ReadCommand(
            await TakeAsync(nodes.Second, agent, Poll(agent, 1), cancellationToken));

        Assert.NotEqual(created.Id, taken.Id);
        await AssertExpiredAsync(nodes.Second, created.Id, deadline, cancellationToken);
    }

    // The agent took a command and never polls again. Its lease ends ten seconds after the hold that its poll could
    // have had, 34 seconds after the poll. The renewal at 30 seconds is the last one: the round at 40 seconds leaves
    // the deadline as it is, and the call ends at 60 seconds, within TakeTimeout of the end of the lease.
    [Fact]
    public async Task When_the_agent_disappears_the_renewals_end_with_its_lease_and_the_call_ends_as_Expired_within_TakeTimeout()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "calls_queue_expiry_agent_gone",
            cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        DateTimeOffset leaseEnds = server.Clock.GetUtcNow() + Hold + server.Options.LeaseGrace;
        await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        (Task<OutpostOutcome> call, CommandRow created) = await WaitBehindAsync(
            server,
            agent,
            CallerKey,
            cancellationToken,
            cancellationToken);

        await PassThirdAsync(server, 1, cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        DateTimeOffset deadline = server.Clock.GetUtcNow() + TakeTimeout;
        Assert.Equal(deadline, await DeadlineAsync(server, created.Id, cancellationToken));

        await PassThirdAsync(server, 1, cancellationToken);
        Assert.False(await server.IsConnectedAsync(agent.Id, cancellationToken));
        Assert.Equal(deadline, await DeadlineAsync(server, created.Id, cancellationToken));

        await PassThirdAsync(server, 1, cancellationToken);
        Assert.False(call.IsCompleted, "The call ended before the take deadline of its command.");
        server.Clock.Advance(Third);
        OutpostOutcome outcome = await call;

        Assert.Equal(OutpostOutcomeKindEnum.Expired, outcome.Kind);
        Assert.Equal(created.Id, outcome.CommandId);
        Assert.Equal(deadline, server.Clock.GetUtcNow());
        Assert.InRange(server.Clock.GetUtcNow(), leaseEnds, leaseEnds + TakeTimeout);
    }

    // The running command ends five seconds after the waiting one was signed, which ends the poll that lists it. From
    // then on the agent polls without a free worker, as one whose worker ended with the command and cannot open a
    // session again. The call renews its command once, at 10 seconds, for the command that ended since it was signed. At
    // 20 and 30 seconds none ended since the renewal, and the call ends at 40.
    [Fact]
    public async Task When_the_last_command_ended_and_no_worker_becomes_free_the_waiting_one_is_renewed_once_and_expires_TakeTimeout_later()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "calls_queue_expiry_last_ended",
            cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostCommandMessage running = await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        (Task<OutpostOutcome> call, CommandRow created) = await WaitJoinedBehindAsync(
            server,
            agent,
            CallerKey,
            cancellationToken);
        OutpostPollRequest poll = Poll(agent, 0, running.Id);
        Task<AgentAnswer> held = await server.HoldPollAsync(agent, poll, cancellationToken);

        server.Clock.Advance(Third / 2);
        await EndAsync(agent, running.Id, cancellationToken);
        Assert.Empty(agent.ReadPollAnswer(poll, await held).Commands);
        poll = Poll(agent, 0);
        held = await server.HoldPollAsync(agent, poll, cancellationToken);

        server.Clock.Advance(Third / 2);
        await server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + Third, 1, cancellationToken);
        DateTimeOffset deadline = server.Clock.GetUtcNow() + TakeTimeout;
        Assert.Equal(deadline, await DeadlineAsync(server, created.Id, cancellationToken));

        await PassThirdAsync(server, 1, cancellationToken);
        Assert.Equal(deadline, await DeadlineAsync(server, created.Id, cancellationToken));

        await PassThirdAsync(server, 1, cancellationToken);
        Assert.Empty(agent.ReadPollAnswer(poll, await held).Commands);
        await server.HoldPollAsync(agent, Poll(agent, 0), cancellationToken);
        Assert.Equal(deadline, await DeadlineAsync(server, created.Id, cancellationToken));
        Assert.False(call.IsCompleted, "The call ended before the take deadline of its command.");

        server.Clock.Advance(Third);
        OutpostOutcome outcome = await call;

        Assert.Equal(OutpostOutcomeKindEnum.Expired, outcome.Kind);
        Assert.Equal(created.Id, outcome.CommandId);
        Assert.Equal(deadline, server.Clock.GetUtcNow());
        Assert.True(await server.IsConnectedAsync(agent.Id, cancellationToken));
        await AssertExpiredAsync(server, created.Id, deadline, cancellationToken);
    }

    // Two Reads wait, and the agent, connected all the while, takes neither. The second is signed 15 seconds after the
    // first, so the first ends as Expired 15 seconds after that, between the two tries to renew the second. No poll ever
    // took the first, so its end moves no queue: the second expires at the take deadline that it was created with.
    [Fact]
    public async Task A_command_that_ended_without_being_taken_does_not_renew_the_one_behind_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan half = Third / 2;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "calls_queue_expiry_never_taken",
            options => options.LeaseGrace = LongGrace,
            cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        await StartRunningAsync(server, agent, "nothing", cancellationToken);
        (Task<OutpostOutcome> first, CommandRow firstRow) = await WaitJoinedBehindAsync(
            server,
            agent,
            "report-16",
            cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        server.Clock.Advance(half);
        (Task<OutpostOutcome> second, CommandRow secondRow) = await WaitJoinedBehindAsync(
            server,
            agent,
            CallerKey,
            cancellationToken);

        // The second try of the first, and the first try of the second.
        server.Clock.Advance(half);
        await server.WaitForTimersAtAsync(firstRow.Deadline, 1, cancellationToken);
        server.Clock.Advance(half);
        await server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + Third, 1, cancellationToken);

        server.Clock.Advance(half);
        Assert.Equal(OutpostOutcomeKindEnum.Expired, (await first).Kind);
        await AssertExpiredAsync(server, firstRow.Id, firstRow.Deadline, cancellationToken);

        // The second try of the second.
        server.Clock.Advance(half);
        await server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + Third, 1, cancellationToken);
        Assert.True(await server.IsConnectedAsync(agent.Id, cancellationToken));
        Assert.Equal(secondRow.Deadline, await DeadlineAsync(server, secondRow.Id, cancellationToken));

        server.Clock.Advance(Third);
        OutpostOutcome outcome = await second;

        Assert.Equal(OutpostOutcomeKindEnum.Expired, outcome.Kind);
        Assert.Equal(secondRow.Id, outcome.CommandId);
        Assert.Equal(secondRow.Deadline, server.Clock.GetUtcNow());
    }

    // The agent is connected all the while and takes nothing more, as one whose workers for Reads cannot open a session
    // in 1C. What runs next to the waiting Read, a Write in its base or a Read in another base, holds none of its
    // workers, so it moves no deadline. This holds with and without renewals, so each wait below is for a timer due by
    // the take deadline, whichever round of the call armed it.
    [Theory]
    [InlineData("nothing")]
    [InlineData("a Write in the base")]
    [InlineData("a Read in another base")]
    public async Task A_command_behind_no_running_command_of_its_base_and_mode_expires_at_TakeTimeout(string running)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            $"calls_queue_expiry_{running.Replace(' ', '_').ToLowerInvariant()}",
            options => options.LeaseGrace = LongGrace,
            cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        await StartRunningAsync(server, agent, running, cancellationToken);
        (Task<OutpostOutcome> call, CommandRow created) = await WaitBehindAsync(
            server,
            agent,
            CallerKey,
            cancellationToken,
            cancellationToken);
        Assert.Equal(server.Clock.GetUtcNow() + TakeTimeout, created.Deadline);

        await server.WaitForTimerAsync(created.Deadline, cancellationToken);
        server.Clock.Advance(Third);
        await server.WaitForTimerAsync(created.Deadline, cancellationToken);
        server.Clock.Advance(Third);
        await server.WaitForTimerAsync(created.Deadline, cancellationToken);
        Assert.False(call.IsCompleted, "The call ended before the take deadline of its command.");
        Assert.True(await server.IsConnectedAsync(agent.Id, cancellationToken));
        server.Clock.Advance(Third);

        OutpostOutcome outcome = await call;
        CommandRow row = (await server.Schema.FindCommandAsync(created.Id, cancellationToken))!;

        Assert.Equal(OutpostOutcomeKindEnum.Expired, outcome.Kind);
        Assert.Equal(created.Id, outcome.CommandId);
        Assert.Equal(created.Deadline, row.Deadline);
        Assert.Equal(created.Bytes, row.Bytes);
    }

    // Starts what runs next to the waiting Read. The agent's poll declares the Write and the other base, and no free
    // worker for Reads in the base.
    private static async Task StartRunningAsync(
        LoopbackServer server,
        TestAgent agent,
        string running,
        CancellationToken cancellationToken)
    {
        OutpostPollBase[] bases =
        [
            StoreCommands.Serving(TestCalls.BaseKey, 0, 1),
            StoreCommands.Serving(OtherBase, 1, null),
        ];

        if (running == "nothing")
        {
            await server.PollToTheEndOfItsHoldAsync(agent, bases, cancellationToken);

            return;
        }

        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        OutpostReadRequest otherRead = new() { BaseKey = OtherBase, Script = TestCalls.Script };
        (Task<OutpostOutcome> call, _) = await server.HandOutAsync(
            agent,
            agent.NextPoll(Hold, bases),
            () => running == "a Write in the base"
                ? TestCalls.CallAsync(server.Server, "write", "invoice-17", caller.Token)
                : server.Server.ReadAsync(otherRead, caller.Token),
            cancellationToken);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    // The command ended as Expired without having been taken, with the take deadline of its last renewal.
    private static async Task AssertExpiredAsync(
        LoopbackServer server,
        Guid commandId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        CommandRow row = (await server.Schema.FindCommandAsync(commandId, cancellationToken))!;

        Assert.Equal(OutpostOutcomeKindEnum.Expired, row.OutcomeKind);
        Assert.Equal(CommandPhaseEnum.Waiting, row.Phase);
        Assert.Equal(deadline, row.Deadline);
    }
}
