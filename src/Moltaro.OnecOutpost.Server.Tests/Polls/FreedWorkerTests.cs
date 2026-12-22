using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Server.Tests.Store;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Loopback;

namespace Moltaro.OnecOutpost.Server.Tests.Polls;

// A worker that becomes free while a poll which declared none is held, over loopback HTTP with the fake clock (§6.2 of
// docs/protocol.md, concept rule 8). The test agent polls as an agent of 0.2 does: it opens its next poll as soon as
// it has an answer, so a poll that it opens while its one worker of a mode runs a command declares `free` 0 for that
// mode, and lists the command. Once the command has ended, only the agent's next poll can declare the worker. So the
// server ends the held poll at once, with the ordinary answer without commands, when a command waits for that worker.
//
// The clock stands still while a poll is answered at once, so that nothing but the outcome or the new command ended the
// hold. That a poll is held shows in its subscription: it looked at the store and waits again.
[Trait("Requires", "PostgreSQL")]
public sealed class FreedWorkerTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string OtherBase = "warehouse";

    // The poll timeout of the agent, which bounds the hold: below the option's, so that no wait of a call is due exactly
    // at the end of a hold.
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_held_poll_is_answered_at_once_when_the_command_it_lists_ends_and_the_next_poll_takes_the_command_that_waited()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ObservedSignals signals = new();
        await using LoopbackServer server = await StartAsync("polls_freed_worker", signals, cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        (Task<OutpostOutcome> first, OutpostCommandMessage running) = await HandOutAsync(server, agent, cancellationToken);

        ObservedPoll observed = signals.ObserveNext(server.SignalKey(agent.Id));
        OutpostPollRequest busy = Poll(agent, 0, [running.Id]);
        Task<AgentAnswer> held = agent.PollAsync(busy, cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);
        Task<OutpostOutcome> second = await StartReadAsync(server, agent, cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);

        await EndAsync(agent, running, cancellationToken);
        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(busy, await held), server.Clock.GetUtcNow());

        OutpostCommandMessage next = await TakeAsync(agent, cancellationToken);
        await EndAsync(agent, next, cancellationToken);

        AssertSucceeded(await first, running);
        AssertSucceeded(await second, next);
        Assert.NotEqual(running.Id, next.Id);
    }

    // The poll and the outcome cross on the path: the poll was built while the command ran, and is recorded a second
    // after the outcome was kept. The command ended after the agent's poll before this one, so this poll may not know.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_poll_recorded_after_the_outcome_of_the_command_it_still_lists_as_running_is_answered_at_once()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ObservedSignals signals = new();
        await using LoopbackServer server = await StartAsync("polls_freed_worker_crossing", signals, cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        (Task<OutpostOutcome> first, OutpostCommandMessage running) = await HandOutAsync(server, agent, cancellationToken);
        Task<OutpostOutcome> second = await StartReadAsync(server, agent, cancellationToken);
        OutpostPollRequest crossing = Poll(agent, 0, [running.Id]);

        server.Clock.Advance(Second);
        await EndAsync(agent, running, cancellationToken);
        server.Clock.Advance(Second);
        AgentAnswer answer = await agent.PollAsync(crossing, cancellationToken);

        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(crossing, answer), server.Clock.GetUtcNow());
        AssertSucceeded(await first, running);

        OutpostCommandMessage next = await TakeAsync(agent, cancellationToken);
        await EndAsync(agent, next, cancellationToken);
        AssertSucceeded(await second, next);
    }

    // The outcome wakes the poll, which finds no command that waits and stays held.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_poll_whose_command_ended_while_nothing_waited_stays_held_and_is_answered_at_once_when_a_command_is_created()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ObservedSignals signals = new();
        await using LoopbackServer server = await StartAsync("polls_freed_worker_idle", signals, cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        (Task<OutpostOutcome> first, OutpostCommandMessage running) = await HandOutAsync(server, agent, cancellationToken);

        ObservedPoll observed = signals.ObserveNext(server.SignalKey(agent.Id));
        OutpostPollRequest busy = Poll(agent, 0, [running.Id]);
        Task<AgentAnswer> held = agent.PollAsync(busy, cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);
        await EndAsync(agent, running, cancellationToken);
        AssertSucceeded(await first, running);
        await observed.WaitUntilHeldAsync(cancellationToken);

        Task<OutpostOutcome> second = ReadAsync(server, TestCalls.BaseKey, cancellationToken);
        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(busy, await held), server.Clock.GetUtcNow());

        OutpostCommandMessage next = await TakeAsync(agent, cancellationToken);
        await EndAsync(agent, next, cancellationToken);
        AssertSucceeded(await second, next);
    }

    // An agent whose worker stays busy, or that gets no confirmation of the outcome, goes on to list the ended command
    // and to declare no free worker. The held poll and the first one recorded after the outcome are answered at once;
    // the second is held to its end, so no agent is made to poll in a loop. The command that waits is due all the while.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_poll_that_still_lists_an_ended_command_is_held_once_another_poll_was_recorded_after_its_outcome()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ObservedSignals signals = new();
        await using LoopbackServer server = await StartAsync("polls_freed_worker_no_loop", signals, cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        (_, OutpostCommandMessage running) = await HandOutAsync(server, agent, cancellationToken);
        _ = await StartReadAsync(server, agent, cancellationToken);

        ObservedPoll observed = signals.ObserveNext(server.SignalKey(agent.Id));
        OutpostPollRequest busy = Poll(agent, 0, [running.Id]);
        Task<AgentAnswer> held = agent.PollAsync(busy, cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);
        server.Clock.Advance(Second);
        await EndAsync(agent, running, cancellationToken);
        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(busy, await held), server.Clock.GetUtcNow());

        server.Clock.Advance(Second);
        OutpostPollRequest firstAfter = Poll(agent, 0, [running.Id]);
        AgentAnswer atOnce = await agent.PollAsync(firstAfter, cancellationToken);
        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(firstAfter, atOnce), server.Clock.GetUtcNow());

        server.Clock.Advance(Second);
        observed = signals.ObserveNext(server.SignalKey(agent.Id));
        OutpostPollRequest secondAfter = Poll(agent, 0, [running.Id]);
        held = agent.PollAsync(secondAfter, cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);
        server.Clock.Advance(Hold);

        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(secondAfter, await held), server.Clock.GetUtcNow());
    }

    // A Read runs, and next to it a Write in the same base or a Read in another base; a second command waits for the
    // worker of the latter. The end of the Read wakes the poll, which stays held; the end of the latter ends it.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("mode")]
    [InlineData("base")]
    public async Task The_end_of_a_command_does_not_end_a_held_poll_for_a_command_that_waits_for_the_busy_worker_of_another(string other)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ObservedSignals signals = new();
        await using LoopbackServer server = await StartAsync($"polls_freed_worker_other_{other}", signals, cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);

        Task<OutpostOutcome> CallOther(string callerKey)
        {
            return other == "mode"
                ? TestCalls.CallAsync(server.Server, "write", callerKey, cancellationToken)
                : ReadAsync(server, OtherBase, cancellationToken);
        }

        OutpostPollBase[] free = [StoreCommands.Serving(TestCalls.BaseKey, 1, 1), StoreCommands.Serving(OtherBase, 1, 1)];
        OutpostPollBase[] none = [StoreCommands.Serving(TestCalls.BaseKey, 0, 0), StoreCommands.Serving(OtherBase, 0, 0)];
        (Task<OutpostOutcome> read, OutpostCommandMessage running) = await server.HandOutAsync(
            agent,
            agent.NextPoll(Hold, free),
            () => ReadAsync(server, TestCalls.BaseKey, cancellationToken),
            cancellationToken);
        (Task<OutpostOutcome> first, OutpostCommandMessage otherRunning) = await server.HandOutAsync(
            agent,
            agent.NextPoll(Hold, free, [running.Id]),
            () => CallOther("invoice-17"),
            cancellationToken);

        ObservedPoll observed = signals.ObserveNext(server.SignalKey(agent.Id));
        OutpostPollRequest busy = agent.NextPoll(Hold, none, [running.Id, otherRunning.Id]);
        Task<AgentAnswer> held = agent.PollAsync(busy, cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);
        _ = await server.StartCallAsync(agent.Id, () => CallOther("invoice-18"), cancellationToken);
        await observed.WaitUntilHeldAsync(cancellationToken);

        await EndAsync(agent, running, cancellationToken);
        AssertSucceeded(await read, running);
        await observed.WaitUntilHeldAsync(cancellationToken);

        await EndAsync(agent, otherRunning, cancellationToken);
        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(busy, await held), server.Clock.GetUtcNow());
        AssertSucceeded(await first, otherRunning);
    }

    // The node that keeps the outcome wakes the poll on the other through the signals (principle 6).
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("first")]
    [InlineData("second")]
    public async Task An_outcome_kept_by_one_node_ends_at_once_the_poll_held_on_the_other(string pollNode)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using TwoNodes nodes = await TwoNodes.StartAsync(
            postgres,
            $"polls_freed_worker_nodes_{pollNode}",
            _ => { },
            cancellationToken);
        LoopbackServer polled = pollNode == "first" ? nodes.First : nodes.Second;
        LoopbackServer other = pollNode == "first" ? nodes.Second : nodes.First;
        using TestAgent agent = await polled.PairAgentAsync(cancellationToken);
        (Task<OutpostOutcome> first, OutpostCommandMessage running) = await HandOutAsync(polled, agent, cancellationToken);
        Task<OutpostOutcome> second = await StartReadAsync(other, agent, cancellationToken);
        OutpostPollRequest busy = Poll(agent, 0, [running.Id]);
        Task<AgentAnswer> held = await polled.HoldPollAsync(agent, busy, cancellationToken);

        agent.Client = other.Client;
        await EndAsync(agent, running, cancellationToken);
        AssertOrdinaryAndEmpty(agent.ReadPollAnswer(busy, await held), nodes.Clock.GetUtcNow());

        agent.Client = polled.Client;
        OutpostCommandMessage next = await TakeAsync(agent, cancellationToken);
        await EndAsync(agent, next, cancellationToken);
        AssertSucceeded(await first, running);
        AssertSucceeded(await second, next);
    }

    private Task<LoopbackServer> StartAsync(
        string schemaName,
        ObservedSignals signals,
        CancellationToken cancellationToken)
    {
        return LoopbackServer.StartAsync(postgres, schemaName, _ => { }, signals, cancellationToken);
    }

    // The agent's next poll: its one base with this many free workers for Reads, and the commands it lists.
    private static OutpostPollRequest Poll(TestAgent agent, int free, IReadOnlyList<Guid> received)
    {
        return agent.NextPoll(Hold, [StoreCommands.Serving(TestCalls.BaseKey, free, null)], received);
    }

    // A Read that the agent's one worker runs.
    private static Task<(Task<OutpostOutcome> Call, OutpostCommandMessage Command)> HandOutAsync(
        LoopbackServer server,
        TestAgent agent,
        CancellationToken cancellationToken)
    {
        return server.HandOutAsync(
            agent,
            Poll(agent, 1, []),
            () => ReadAsync(server, TestCalls.BaseKey, cancellationToken),
            cancellationToken);
    }

    // A Read whose command is created.
    private static Task<Task<OutpostOutcome>> StartReadAsync(
        LoopbackServer server,
        TestAgent agent,
        CancellationToken cancellationToken)
    {
        return server.StartCallAsync(
            agent.Id,
            () => ReadAsync(server, TestCalls.BaseKey, cancellationToken),
            cancellationToken);
    }

    private static Task<OutpostOutcome> ReadAsync(
        LoopbackServer server,
        string baseKey,
        CancellationToken cancellationToken)
    {
        OutpostReadRequest request = new() { BaseKey = baseKey, Script = TestCalls.Script };

        return TestCalls.WithDeadline(server.Server.ReadAsync(request, cancellationToken));
    }

    // The one command that the agent's next poll takes at once with its free worker, once the outcome of the one before
    // is confirmed.
    private static async Task<OutpostCommandMessage> TakeAsync(TestAgent agent, CancellationToken cancellationToken)
    {
        OutpostPollRequest poll = Poll(agent, 1, []);
        AgentAnswer answer = await agent.PollAsync(poll, cancellationToken);

        return Assert.Single(agent.ReadCommands(agent.ReadPollAnswer(poll, answer)));
    }

    private static Task EndAsync(TestAgent agent, OutpostCommandMessage command, CancellationToken cancellationToken)
    {
        return agent.ConfirmOutcomeAsync(command.Id, AgentOutcomes.Succeeded("1"), cancellationToken);
    }

    // The ordinary answer of §6.2, without commands, given at this time.
    private static void AssertOrdinaryAndEmpty(OutpostPollAnswer answer, DateTimeOffset time)
    {
        Assert.Null(answer.Newest);
        Assert.Empty(answer.Commands);
        Assert.Equal(time, answer.Time);
    }

    private static void AssertSucceeded(OutpostOutcome outcome, OutpostCommandMessage command)
    {
        Assert.Equal(OutpostOutcomeKindEnum.Succeeded, outcome.Kind);
        Assert.Equal(command.Id, outcome.CommandId);
    }
}
