using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Server.Store;
using Moltaro.OnecOutpost.Server.Tests.Store;
using Moltaro.OnecOutpost.TestSupport.Loopback;

namespace Moltaro.OnecOutpost.Server.Tests.Calls;

// What the tests of commands that wait behind a running one share (concept rules 7 and 8), all of them Reads to one base
// under the default TakeTimeout and PollTimeout. A call whose command no poll took waits for a third of TakeTimeout at a
// time, and between two waits moves the take deadline of the command to TakeTimeout from then, when it may. Neither a
// hold nor the wait of a call whose command runs, which PollTimeout bounds, is a multiple of a third. So the timers due
// exactly a third from now are those of the calls that wait, and a test moves the clock on once each has begun its next
// wait.
internal static class CommandQueue
{
    public static readonly TimeSpan TakeTimeout = new OutpostServerOptions().TakeTimeout;

    public static readonly TimeSpan Third = TakeTimeout / 3;

    // The poll timeout of the agent, below the option's.
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(24);

    // The agent's next poll: this many free workers for Reads, and the commands it lists.
    public static OutpostPollRequest Poll(TestAgent agent, int free, params IReadOnlyList<Guid> received)
    {
        return agent.NextPoll(Hold, [StoreCommands.Serving(TestCalls.BaseKey, free, null)], received);
    }

    // Has the agent's next poll take a Read, whose caller then goes away: the command runs until the test ends it.
    public static async Task<OutpostCommandMessage> RunAsync(
        LoopbackServer server,
        TestAgent agent,
        OutpostPollRequest poll,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        (Task<OutpostOutcome> call, OutpostCommandMessage command) = await server.HandOutAsync(
            agent,
            poll,
            () => TestCalls.CallAsync(server.Server, "read", null, caller.Token),
            cancellationToken);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        return command;
    }

    // Starts a Read with a caller key behind the running command, and gives it with its command as it was created.
    public static async Task<(Task<OutpostOutcome> Call, CommandRow Command)> WaitBehindAsync(
        LoopbackServer server,
        TestAgent agent,
        string callerKey,
        CancellationToken caller,
        CancellationToken cancellationToken)
    {
        Task<OutpostOutcome> call = await server.StartCallAsync(
            agent.Id,
            () => TestCalls.CallAsync(server.Server, "read", callerKey, caller),
            cancellationToken);
        IReadOnlyList<CommandRow> commands = await server.Schema.ListCommandsAsync(cancellationToken);

        return (call, commands.Single(command => command.CallerKey == callerKey));
    }

    // As WaitBehindAsync, for a test that moves the clock by less than a third: gives the call once its first try to
    // renew the command is due a third from now. The first wait of a call ends as it joins the signals of its command,
    // and the call then waits anew; a step of the clock between the two would move the try. The command is created at a
    // millisecond of its own, so that the timer of this first wait is told from those of the calls before.
    public static async Task<(Task<OutpostOutcome> Call, CommandRow Command)> WaitJoinedBehindAsync(
        LoopbackServer server,
        TestAgent agent,
        string callerKey,
        CancellationToken cancellationToken)
    {
        server.Clock.Advance(TimeSpan.FromMilliseconds(1));
        DateTimeOffset firstTry = server.Clock.GetUtcNow() + Third;

        (Task<OutpostOutcome> call, CommandRow command) = await WaitBehindAsync(
            server,
            agent,
            callerKey,
            cancellationToken,
            cancellationToken);
        await server.Clock.WaitForTimerEndedAsync(firstTry, cancellationToken)
            .WaitAsync(LoopbackServer.Deadline, cancellationToken);
        await server.WaitForTimersAtAsync(firstTry, 1, cancellationToken);

        return (call, command);
    }

    // Moves the clock by a third, which ends the wait of every call, and completes once this many calls wait again.
    public static async Task PassThirdAsync(LoopbackServer server, int calls, CancellationToken cancellationToken)
    {
        server.Clock.Advance(Third);
        await server.WaitForTimersAtAsync(server.Clock.GetUtcNow() + Third, calls, cancellationToken);
    }

    // The one command that the agent's next poll takes at once, once the request of the poll has ended on the node: the
    // timer of its hold is then gone, and is not taken for that of the next poll.
    public static async Task<OutpostSignedCommand> TakeAsync(
        LoopbackServer server,
        TestAgent agent,
        OutpostPollRequest poll,
        CancellationToken cancellationToken)
    {
        AgentAnswer answer = await agent.PollAsync(poll, cancellationToken);
        OutpostSignedCommand command = Assert.Single(agent.ReadPollAnswer(poll, answer).Commands);
        await server.WaitForEndOfAsync(answer, cancellationToken);

        return command;
    }

    public static async Task<DateTimeOffset> DeadlineAsync(
        LoopbackServer server,
        Guid commandId,
        CancellationToken cancellationToken)
    {
        return (await server.Schema.FindCommandAsync(commandId, cancellationToken))!.Deadline;
    }

    public static Task EndAsync(TestAgent agent, Guid commandId, CancellationToken cancellationToken)
    {
        return agent.ConfirmOutcomeAsync(commandId, AgentOutcomes.Succeeded("1"), cancellationToken);
    }
}
