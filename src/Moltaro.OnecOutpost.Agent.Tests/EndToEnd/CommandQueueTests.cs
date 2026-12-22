using Moltaro.OnecOutpost.Agent.Host;
using Moltaro.OnecOutpost.Agent.Tests.RunningAgent;
using Moltaro.OnecOutpost.Protocol.Outcomes;
using Moltaro.OnecOutpost.Server;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.FakeWorkers;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using Moltaro.OnecOutpost.TestSupport.RunningAgent;

namespace Moltaro.OnecOutpost.Agent.Tests.EndToEnd;

// Calls that queue for one worker, end to end against the server (concept rule 8): the commands wait in the store, and
// the agent takes the next one as soon as the one before it ended, since it replaces its open poll then. Agent and node
// share the fake clock, which does not move, so no hold ends and nothing waits for one.
[Trait("Requires", "PostgreSQL")]
public sealed class CommandQueueTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const int Reads = 6;

    // The script of the first Read runs until every other Read is created, so all of them wait behind it. Each Read
    // returns its own parameters.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Reads_sent_together_to_one_worker_all_succeed_one_after_another_in_the_order_they_were_created()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await LoopbackServer.StartAsync(postgres, "agent_command_queue", cancellationToken);
        await using TestProxy proxy = TestProxy.Start();
        LoopbackAgent agent = await LoopbackAgent.PairAsync(server, proxy, cancellationToken);
        string[] parameters = [.. Enumerable.Range(1, Reads).Select(number => $$"""{"n":{{number}}}""")];
        agent.Workers.Runs = line => line.ParametersJson == parameters[0]
            ? FakeRun.EndsLater()
            : FakeRun.Gives(LoopbackAgent.Echo(line.ParametersJson));
        await using HostRun run = agent.Start(server.Clock);
        await server.WaitForTimerAsync(server.Clock.GetUtcNow() + server.Options.PollTimeout, cancellationToken);
        List<Task<OutpostOutcome>> calls = [];

        foreach (string given in parameters)
        {
            calls.Add(await server.StartCallAsync(
                agent.Id,
                () => TestCalls.CallAsync(server.Server, "read", null, TestCalls.Script, given, cancellationToken),
                cancellationToken));
        }

        await agent.Data.WaitForAsync(Operations.Is("run accounting read 1"));
        agent.Workers.Process(TestCalls.BaseKey, OutpostModeEnum.Read).CompleteRun(LoopbackAgent.Echo(parameters[0]));
        OutpostOutcome[] outcomes = await Task.WhenAll(calls);

        Assert.All(outcomes, outcome => Assert.Equal(OutpostOutcomeKindEnum.Succeeded, outcome.Kind));
        Assert.Equal(parameters, outcomes.Select(outcome => outcome.Result!.Value.GetRawText()));
        Operations.AssertInOrder(
            Operations.Since(agent.Data, 0),
            [.. outcomes.SelectMany(outcome => new[] { $"received {outcome.CommandId}", $"ended {outcome.CommandId}" })]);
        Assert.Equal(
            parameters,
            agent.Workers.Process(TestCalls.BaseKey, OutpostModeEnum.Read).Commands.Select(line => line.ParametersJson));
        Assert.Equal(AgentExitCodes.Stopped, await run.StopAsync());
    }
}
