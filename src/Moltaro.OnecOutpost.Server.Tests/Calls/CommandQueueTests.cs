using Microsoft.EntityFrameworkCore;
using Moltaro.OnecOutpost.Protocol.Codec;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Outcomes;
using Moltaro.OnecOutpost.Server.Store;
using Moltaro.OnecOutpost.Server.Tests.Store;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using static Moltaro.OnecOutpost.Server.Tests.Calls.CommandQueue;

namespace Moltaro.OnecOutpost.Server.Tests.Calls;

// Commands that queue behind a running one, over loopback HTTP with the fake clock (concept rules 7 and 8): while a call
// waits for its command, the agent is connected and the queue of the same base and mode moves, the take deadline of the
// waiting command moves on, so the command outlives TakeTimeout and runs when its turn comes. The queue moves while
// another command runs, and when one that a poll took ended since the waiting command was last signed. The command that
// a poll takes is the one signed form of it that ever leaves the server.
[Trait("Requires", "PostgreSQL")]
public sealed class CommandQueueTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    // The guard of the calls of the test of twenty Reads, in place of the deadline of TestCalls, which is a guard
    // against a hang and states nothing: the last of them waits while all the others run, some seconds in all.
    private static readonly TimeSpan QueueDeadline = TimeSpan.FromMinutes(5);

    // The time from the outcome of a command to a try to renew those behind it, and from the try to the next take, in
    // the test whose tries fall between the two.
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);

    // The agent polls as an agent of 0.2 does. It opens its next poll as soon as it has an answer: with its one worker
    // free it takes a command, and while the command runs it lists it and declares no free worker. Each Read runs for
    // four thirds of TakeTimeout, longer than the hold of a poll, and the outcome ends the poll held then. So the last
    // Read waits for over twelve minutes, by a clock on which a command that nothing renewed lasts thirty seconds.
    [Fact]
    public async Task Twenty_parallel_reads_to_one_worker_succeed_one_at_a_time_in_the_order_created_though_each_runs_longer_than_TakeTimeout()
    {
        const int Count = 20;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(postgres, "calls_queue_of_twenty", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        await server.PollToTheEndOfItsHoldAsync(agent, [StoreCommands.Serving(TestCalls.BaseKey, 0, null)], cancellationToken);
        List<Task<OutpostOutcome>> calls = [];

        for (int number = 1; number <= Count; number++)
        {
            OutpostReadRequest request = new() { BaseKey = TestCalls.BaseKey, Script = ScriptOf(number) };

            calls.Add(await server.StartCallAsync(
                agent.Id,
                () => server.Server.ReadAsync(request, cancellationToken).WaitAsync(QueueDeadline),
                cancellationToken));
        }

        for (int number = 1; number <= Count; number++)
        {
            OutpostCommandMessage command = agent.ReadCommand(
                await TakeAsync(server, agent, Poll(agent, 1), cancellationToken));
            Assert.Equal(ScriptOf(number), command.Script);

            await RunForFourThirdsAsync(server, agent, command, Count - number, cancellationToken);
            OutpostOutcome outcome = await calls[number - 1];

            Assert.Equal(OutpostOutcomeKindEnum.Succeeded, outcome.Kind);
            Assert.Equal(command.Id, outcome.CommandId);
        }
    }

    // One worker runs a command, and three Reads wait behind it. The call of the third tries to renew its command 10 and
    // 20 seconds after it was signed, and each time the running command has ended a second before and the agent takes
    // the next one a second later, so that nothing runs at the try. The second Read is taken 21 seconds after the third
    // was signed and still runs at 30, the first take deadline of the third.
    [Fact]
    public async Task A_command_does_not_expire_though_every_try_to_renew_it_falls_between_the_end_of_a_command_and_the_take_of_the_next()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("calls_queue_gaps", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostCommandMessage running = await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        (Task<OutpostOutcome> first, CommandRow firstRow) = await WaitJoinedBehindAsync(
            server,
            agent,
            "report-17",
            cancellationToken);
        (Task<OutpostOutcome> second, CommandRow secondRow) = await WaitJoinedBehindAsync(
            server,
            agent,
            "report-18",
            cancellationToken);
        (Task<OutpostOutcome> third, CommandRow thirdRow) = await WaitJoinedBehindAsync(
            server,
            agent,
            "report-19",
            cancellationToken);

        Guid firstTaken = await EndAndTakeAroundTryAsync(server, agent, running.Id, thirdRow, 3, cancellationToken);
        Assert.Equal(firstRow.Id, firstTaken);
        Guid secondTaken = await EndAndTakeAroundTryAsync(server, agent, firstTaken, thirdRow, 2, cancellationToken);
        Assert.Equal(secondRow.Id, secondTaken);
        AssertSucceeded(await first, firstRow.Id);

        // At its first take deadline the call of the third either waits again or ends.
        server.Clock.Advance(thirdRow.Deadline - server.Clock.GetUtcNow());
        await Task.WhenAny(
            third,
            server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + Third, 1, cancellationToken));
        Assert.False(third.IsCompleted, "The third Read ended at its first take deadline, though the queue moved.");

        await EndAsync(agent, secondTaken, cancellationToken);
        OutpostCommandMessage thirdTaken = agent.ReadCommand(
            await TakeAsync(server, agent, Poll(agent, 1), cancellationToken));
        await EndAsync(agent, thirdTaken.Id, cancellationToken);

        AssertSucceeded(await second, secondRow.Id);
        Assert.Equal(thirdRow.Id, thirdTaken.Id);
        AssertSucceeded(await third, thirdRow.Id);
    }

    // The creator of the command goes away; the repeat with its caller key goes on waiting, past the take deadline that
    // the command was created with.
    [Fact]
    public async Task A_command_waits_on_and_runs_while_any_call_with_its_caller_key_waits_for_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("calls_queue_two_callers", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostCommandMessage running = await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        (Task<OutpostOutcome> creator, CommandRow created) = await WaitBehindAsync(
            server,
            agent,
            "report-17",
            caller.Token,
            cancellationToken);
        Task<OutpostOutcome> repeat = TestCalls.CallAsync(server.Server, "read", "report-17", cancellationToken);
        await PassThirdAsync(server, 2, cancellationToken);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creator);
        await PassThirdAsync(server, 1, cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        Assert.True(server.Clock.GetUtcNow() > created.Deadline);
        await EndAsync(agent, running.Id, cancellationToken);
        OutpostCommandMessage taken = agent.ReadCommand(
            await TakeAsync(server, agent, Poll(agent, 1), cancellationToken));
        await EndAsync(agent, taken.Id, cancellationToken);

        Assert.Equal(created.Id, taken.Id);
        AssertSucceeded(await repeat, created.Id);
    }

    // The agent stops right after it took a command, and starts again when the take deadline of the two behind it, as
    // they were created, has come, within the lease of its last poll. By its audit log the command it had received has
    // no outcome, so it lists it and reports it as Failed `lost` (rule 3). Its new worker takes the next ones in turn.
    [Fact]
    public async Task An_agent_that_restarts_within_its_lease_goes_on_with_the_queue_and_gets_no_command_twice()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(postgres, "calls_queue_restart", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostCommandMessage running = await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        (Task<OutpostOutcome> first, CommandRow firstRow) = await WaitBehindAsync(
            server, agent, "report-17", cancellationToken, cancellationToken);
        (Task<OutpostOutcome> second, CommandRow secondRow) = await WaitBehindAsync(
            server, agent, "report-18", cancellationToken, cancellationToken);

        await PassThirdAsync(server, 2, cancellationToken);
        await PassThirdAsync(server, 2, cancellationToken);
        await PassThirdAsync(server, 2, cancellationToken);
        Assert.Equal(firstRow.Deadline, server.Clock.GetUtcNow());
        Assert.True(await server.IsConnectedAsync(agent.Id, cancellationToken));

        OutpostSignedCommand firstTaken = await TakeAsync(server, agent, Poll(agent, 1, running.Id), cancellationToken);
        await agent.ConfirmOutcomeAsync(running.Id, AgentOutcomes.Failed(OutpostOutcomeCodes.Lost), cancellationToken);
        await EndAsync(agent, firstRow.Id, cancellationToken);
        OutpostSignedCommand secondTaken = await TakeAsync(server, agent, Poll(agent, 1), cancellationToken);
        await EndAsync(agent, secondRow.Id, cancellationToken);

        Assert.Equal(firstRow.Id, agent.ReadCommand(firstTaken).Id);
        Assert.Equal(secondRow.Id, agent.ReadCommand(secondTaken).Id);
        AssertSucceeded(await first, firstRow.Id);
        AssertSucceeded(await second, secondRow.Id);
    }

    // Two workers run a command each, and a third command waits behind them. Its bytes are read from the store as they
    // were created, and it is taken three seconds after its second renewal. The answer is lost, so a later poll, which
    // does not list it, gets it again: the call has passed its command meanwhile, less than two thirds of TakeTimeout
    // before its take deadline and with a command still running, and has left the bytes as they were taken.
    [Fact]
    public async Task A_renewed_command_is_handed_out_as_the_same_signed_command_with_new_times_and_again_with_the_same_bytes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("calls_queue_renewed_bytes", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostCommandMessage longer = await RunAsync(server, agent, Poll(agent, 2), cancellationToken);
        OutpostCommandMessage shorter = await RunAsync(server, agent, Poll(agent, 1, longer.Id), cancellationToken);
        (Task<OutpostOutcome> call, CommandRow row) = await WaitBehindAsync(
            server, agent, "report-17", cancellationToken, cancellationToken);
        OutpostCommandMessage created = agent.ReadCommand(new OutpostSignedCommand(row.Bytes, row.Signature));

        await PassThirdAsync(server, 1, cancellationToken);
        await PassThirdAsync(server, 1, cancellationToken);
        DateTimeOffset renewed = server.Clock.GetUtcNow();
        server.Clock.Advance(TimeSpan.FromSeconds(3));
        await EndAsync(agent, shorter.Id, cancellationToken);
        OutpostSignedCommand taken = await TakeAsync(server, agent, Poll(agent, 1, longer.Id), cancellationToken);

        OutpostCommandMessage command = agent.ReadCommand(taken);
        Assert.Equal(renewed, command.Issued);
        Assert.Equal(renewed + TakeTimeout, command.Deadline);
        Assert.Equal(
            OutpostCodec.Write(created with { Issued = command.Issued, Deadline = command.Deadline }),
            taken.Bytes);

        server.Clock.Advance(TimeSpan.FromSeconds(12));
        await server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + server.Options.PollTimeout, 1, cancellationToken);
        OutpostSignedCommand again = await TakeAsync(server, agent, Poll(agent, 1, longer.Id), cancellationToken);
        await EndAsync(agent, row.Id, cancellationToken);

        Assert.Equal(taken.Bytes, again.Bytes);
        Assert.Equal(taken.Signature, again.Signature);
        AssertSucceeded(await call, row.Id);
    }

    // The race of a renewal and a take of the same command. The test holds the lock that a take holds on the row of its
    // agent. The call passes its command, finds that no poll took it, and its renewal waits for the lock; the command is
    // then made HandedOut, as the take that holds the lock would make it, and the lock is released.
    [Fact]
    public async Task A_renewal_waits_for_a_take_of_its_agent_and_leaves_a_command_that_the_take_handed_out_as_it_was()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("calls_queue_renewal_race", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        await RunAsync(server, agent, Poll(agent, 1), cancellationToken);
        (Task<OutpostOutcome> call, CommandRow created) = await WaitBehindAsync(
            server, agent, "report-17", cancellationToken, cancellationToken);
        await server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + Third, 1, cancellationToken);

        await using (HeldLock take = await HeldLock.TakeAsync(
            server.Schema.ConnectionString,
            $"SELECT id FROM {server.Schema.Name}.agents WHERE id = '{agent.Id}' FOR NO KEY UPDATE",
            cancellationToken))
        {
            server.Clock.Advance(Third);
            await take.WaitForAsync([call], cancellationToken);
            await HandOutAsync(server, created.Id, cancellationToken);
            await take.ReleaseAsync(cancellationToken);
        }

        await server.WaitForTimerAsync(server.Clock.GetUtcNow() + server.Options.PollTimeout, cancellationToken);
        CommandRow row = (await server.Schema.FindCommandAsync(created.Id, cancellationToken))!;

        Assert.Equal(CommandPhaseEnum.HandedOut, row.Phase);
        Assert.Equal(created.Bytes, row.Bytes);
        Assert.Equal(created.Signature, row.Signature);
        Assert.Equal(created.Deadline, row.Deadline);
    }

    // A node whose lease grace is a minute, so that the agent stays connected by one poll while a test moves the clock.
    private Task<LoopbackServer> StartAsync(string schemaName, CancellationToken cancellationToken)
    {
        return LoopbackServer.StartAsync(
            postgres,
            schemaName,
            options => options.LeaseGrace = TimeSpan.FromMinutes(1),
            cancellationToken);
    }

    // Ends the running command a gap before the next try to renew the last command of the queue, and has the agent take
    // the next one, which it gives, a gap after the try. `waiting` calls have then tried, and wait again. The last
    // command was signed, or renewed, a third before the try, and the try renews it.
    private static async Task<Guid> EndAndTakeAroundTryAsync(
        LoopbackServer server,
        TestAgent agent,
        Guid running,
        CommandRow last,
        int waiting,
        CancellationToken cancellationToken)
    {
        DateTimeOffset signedAt = await DeadlineAsync(server, last.Id, cancellationToken) - TakeTimeout;
        DateTimeOffset tryAt = signedAt + Third;

        server.Clock.Advance(tryAt - Gap - server.Clock.GetUtcNow());
        await EndAsync(agent, running, cancellationToken);
        server.Clock.Advance(Gap);
        await server.WaitForTimersAtAsync(tryAt + Third, waiting, cancellationToken);
        Assert.Equal(tryAt + TakeTimeout, await DeadlineAsync(server, last.Id, cancellationToken));
        server.Clock.Advance(Gap);

        return agent.ReadCommand(await TakeAsync(server, agent, Poll(agent, 1), cancellationToken)).Id;
    }

    // The agent runs the command for four thirds, polling all the while, and sends its outcome, which ends the poll
    // held then. `waiting` calls wait behind the command and renew theirs at every third.
    private static async Task RunForFourThirdsAsync(
        LoopbackServer server,
        TestAgent agent,
        OutpostCommandMessage command,
        int waiting,
        CancellationToken cancellationToken)
    {
        OutpostPollRequest poll = Poll(agent, 0, command.Id);
        Task<AgentAnswer> held = await server.HoldPollAsync(agent, poll, cancellationToken);
        DateTimeOffset holdEnds = server.Clock.GetUtcNow() + Hold;

        for (int third = 1; third <= 4; third++)
        {
            await PassThirdAsync(server, waiting, cancellationToken);

            if (server.Clock.GetUtcNow() >= holdEnds)
            {
                Assert.Empty(agent.ReadPollAnswer(poll, await held).Commands);
                poll = Poll(agent, 0, command.Id);
                held = await server.HoldPollAsync(agent, poll, cancellationToken);
                holdEnds = server.Clock.GetUtcNow() + Hold;
            }
        }

        await EndAsync(agent, command.Id, cancellationToken);

        // Once nothing waits for the freed worker, the poll is held to the end of its hold.
        if (waiting == 0)
        {
            server.Clock.Advance(holdEnds - server.Clock.GetUtcNow());
        }

        OutpostPollAnswer ended = agent.ReadPollAnswer(poll, await held);

        Assert.Null(ended.Newest);
        Assert.Empty(ended.Commands);
        Assert.Equal(server.Clock.GetUtcNow(), ended.Time);
    }

    // Makes the command HandedOut, as a take does.
    private static async Task HandOutAsync(LoopbackServer server, Guid commandId, CancellationToken cancellationToken)
    {
        await using StoreContext context = StoreContextFactory.Create(server.Schema.ConnectionString, server.Schema.Name);

        await context.Commands
            .Where(command => command.Id == commandId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(command => command.Phase, CommandPhaseEnum.HandedOut)
                    .SetProperty(command => command.RunLimit, StoreCommands.ReadRunLimit),
                cancellationToken);
    }

    private static string ScriptOf(int number)
    {
        return $"Result = {number};";
    }

    private static void AssertSucceeded(OutpostOutcome outcome, Guid commandId)
    {
        Assert.Equal(OutpostOutcomeKindEnum.Succeeded, outcome.Kind);
        Assert.Equal(commandId, outcome.CommandId);
    }
}
