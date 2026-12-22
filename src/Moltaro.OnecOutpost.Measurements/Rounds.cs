using System.Diagnostics;
using System.Text.Json;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Outcomes;
using Moltaro.OnecOutpost.Server;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using Xunit;

namespace Moltaro.OnecOutpost.Measurements;

// The rounds of one case. In each, a Read goes from a call on one node to a poll held on another, or on the same, and
// its outcome goes back from the agent to the waiting caller. A round measures both legs of that path. Then two Reads
// queue for one worker of the agent, and the round measures the time between them.
//
// - to the poll: from the moment the application makes the call, with the poll already held, to the moment the poll
//   answer that carries the command has reached the agent, its body read and not yet verified;
// - to the caller: from the moment the agent sends the outcome, with the caller already waiting, to the moment the
//   call's task completes with it;
// - to the next: from the moment the agent sends the outcome of the first Read, with the second waiting, to the moment
//   the poll answer that carries the second has reached the agent. The agent polls as one of 0.2 does: while the first
//   Read runs, its poll declares no free worker and lists the Read. The outcome ends that poll at once, and the agent
//   opens the next one, which declares the worker, as soon as it has read the answer.
//
// The agent flushes nothing to disk, so neither time includes the flushes of the agent program, which come between the
// two. The clock of the nodes is the fake clock of the tests, which never moves here: a hop that waited on a timer of
// the options would never end, and the round would fail at LoopbackServer.Deadline instead of reporting a figure.
internal static class Rounds
{
    // A poll and a call are measured while they wait on their signal. The timer of each tells that it has begun to wait;
    // this pause lets it pass the Joined of its subscription first, as a poll or a call that waits for seconds has. It
    // lies outside both times.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(10);

    // The time in which a server that ends the poll of a busy agent at the outcome answers it on any machine. Another
    // server never does, since the clock stands still.
    private static readonly TimeSpan EarlyAnswer = TimeSpan.FromSeconds(10);

    // What the agent returns for every Read: its result 1, as the script of TestCalls returns.
    private static readonly OutpostOutcomeMessage Succeeded = new(
        OutpostAgentOutcomeKindEnum.Succeeded,
        null,
        JsonDocument.Parse("1").RootElement.Clone(),
        null,
        [],
        false);

    // Runs the warm-up rounds, whose times are dropped, then the measured ones, with an agent paired on the node of the
    // poll.
    public static async Task<(List<TimeSpan> ToPoll, List<TimeSpan> ToCaller, List<TimeSpan> ToNext)> MeasureAsync(
        LoopbackServer callNode,
        LoopbackServer pollNode,
        int warmUp,
        int count,
        CancellationToken cancellationToken)
    {
        using TestAgent agent = await pollNode.PairAgentAsync(cancellationToken);

        List<TimeSpan> toPoll = [];
        List<TimeSpan> toCaller = [];
        List<TimeSpan> toNext = [];

        for (int round = 0; round < warmUp + count; round++)
        {
            (TimeSpan ToPoll, TimeSpan ToCaller) times = await RoundAsync(callNode, pollNode, agent, cancellationToken);
            TimeSpan next = await QueueRoundAsync(callNode, pollNode, agent, cancellationToken);

            if (round >= warmUp)
            {
                toPoll.Add(times.ToPoll);
                toCaller.Add(times.ToCaller);
                toNext.Add(next);
            }
        }

        return (toPoll, toCaller, toNext);
    }

    private static async Task<(TimeSpan ToPoll, TimeSpan ToCaller)> RoundAsync(
        LoopbackServer callNode,
        LoopbackServer pollNode,
        TestAgent agent,
        CancellationToken cancellationToken)
    {
        OutpostPollRequest poll = agent.NextPoll(
            pollNode.Options.PollTimeout,
            [PollRequests.ReadOnly(TestCalls.BaseKey)]);

        Task<AgentAnswer> held = await pollNode.HoldPollAsync(agent, poll, cancellationToken);
        await Task.Delay(Settle, cancellationToken);

        // The time to the poll begins as the application makes the call.
        long called = Stopwatch.GetTimestamp();
        Task<OutpostOutcome> call = TestCalls.CallAsync(callNode.Server, "read", null, cancellationToken);

        AgentAnswer answer = await held;

        // It ends as the agent has the poll answer.
        long reached = Stopwatch.GetTimestamp();

        OutpostCommandMessage command = Assert.Single(agent.ReadCommands(agent.ReadPollAnswer(poll, answer)));

        // Once the poll's request has ended on its node its hold timer is gone, so the next timer due within
        // PollTimeout is the call's wait for its outcome.
        await pollNode.WaitForEndOfAsync(answer, cancellationToken);
        await callNode.WaitForTimerAsync(callNode.Clock.GetUtcNow() + callNode.Options.PollTimeout, cancellationToken);
        await Task.Delay(Settle, cancellationToken);

        // The time to the caller ends as the call completes, whether before or after the agent reads the answer to its
        // outcome request.
        Task<long> answered = call.ContinueWith(
            _ => Stopwatch.GetTimestamp(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // It begins as the agent sends the outcome.
        long sent = Stopwatch.GetTimestamp();
        await agent.ConfirmOutcomeAsync(command.Id, Succeeded, cancellationToken);

        long ended = await answered;
        Check(await call, command);

        return (Stopwatch.GetElapsedTime(called, reached), Stopwatch.GetElapsedTime(sent, ended));
    }

    private static async Task<TimeSpan> QueueRoundAsync(
        LoopbackServer callNode,
        LoopbackServer pollNode,
        TestAgent agent,
        CancellationToken cancellationToken)
    {
        (Task<OutpostOutcome> firstCall, OutpostCommandMessage first) = await pollNode.HandOutAsync(
            agent,
            Poll(pollNode, agent, 1, []),
            () => TestCalls.CallAsync(callNode.Server, "read", null, cancellationToken),
            cancellationToken);

        // The poll that the agent holds open while its worker runs the first Read, and the second Read behind it.
        OutpostPollRequest busy = Poll(pollNode, agent, 0, [first.Id]);
        Task<AgentAnswer> held = await pollNode.HoldPollAsync(agent, busy, cancellationToken);
        Task<OutpostOutcome> secondCall = await callNode.StartCallAsync(
            agent.Id,
            () => TestCalls.CallAsync(callNode.Server, "read", null, cancellationToken),
            cancellationToken);
        await Task.Delay(Settle, cancellationToken);

        // The time to the next begins as the agent sends the outcome of the first, which it does next to its poll.
        long sent = Stopwatch.GetTimestamp();
        Task confirmed = agent.ConfirmOutcomeAsync(first.Id, Succeeded, cancellationToken);

        AgentAnswer early = await EarlyAnswerAsync(held, cancellationToken);

        if (agent.ReadPollAnswer(busy, early).Commands.Count > 0)
        {
            throw new InvalidOperationException("A poll that declared no free worker got a command.");
        }

        OutpostPollRequest free = Poll(pollNode, agent, 1, [first.Id]);
        AgentAnswer answer = await agent.PollAsync(free, cancellationToken);

        // It ends as the agent has the poll answer.
        long reached = Stopwatch.GetTimestamp();

        OutpostCommandMessage second = Assert.Single(agent.ReadCommands(agent.ReadPollAnswer(free, answer)));
        await pollNode.WaitForEndOfAsync(answer, cancellationToken);
        await confirmed;
        await agent.ConfirmOutcomeAsync(second.Id, Succeeded, cancellationToken);

        Check(await firstCall, first);
        Check(await secondCall, second);

        return Stopwatch.GetElapsedTime(sent, reached);
    }

    // The agent's next poll in a round of the queue: its base with this many free workers for Reads, and the commands it
    // lists. Its hold ends a second before PollTimeout, when the wait of a call ends, so that the timer of the hold
    // tells that the poll is held.
    private static OutpostPollRequest Poll(LoopbackServer node, TestAgent agent, int free, IReadOnlyList<Guid> received)
    {
        OutpostPollBase pollBase = PollRequests.ReadOnly(TestCalls.BaseKey);

        return agent.NextPoll(
            node.Options.PollTimeout - TimeSpan.FromSeconds(1),
            [pollBase with { Read = pollBase.Read with { Free = free } }],
            received);
    }

    private static async Task<AgentAnswer> EarlyAnswerAsync(Task<AgentAnswer> held, CancellationToken cancellationToken)
    {
        try
        {
            return await held.WaitAsync(EarlyAnswer, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(
                "The server did not answer the held poll of an agent whose worker became free: the next command waits "
                + "until the hold ends, and the time to it cannot be measured.",
                exception);
        }
    }

    private static void Check(OutpostOutcome outcome, OutpostCommandMessage command)
    {
        if (outcome.Kind != OutpostOutcomeKindEnum.Succeeded || outcome.CommandId != command.Id)
        {
            throw new InvalidOperationException($"The call ended as {outcome.Kind} {outcome.Code}.");
        }
    }
}
