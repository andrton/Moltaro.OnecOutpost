using System.Text;
using System.Text.Json;
using Moltaro.OnecOutpost.Agent.Tests.RunningAgent;
using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Outcomes;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.FakeHttp;
using Moltaro.OnecOutpost.TestSupport.FakeWorkers;
using static Moltaro.OnecOutpost.Agent.Tests.AuditLines;

namespace Moltaro.OnecOutpost.Agent.Tests.Loop;

// A worker that became free is declared at once (concept rule 8): when a command ended or a worker opened its session,
// and the open poll declared fewer free workers for some mode than the agent would declare now, the agent cancels that
// poll and opens the next one. A replaced poll is no lost one: it records no connection entry and leaves the retry
// delay as it is. A poll that had already ended is acted on as usual, and a wait before the next poll, after a lost
// answer or an older poll's, is never cut short. The clock moves only where a test lets a delay pass, and the time that
// a poll carries says when it opened.
public sealed class ReplacedPollTests
{
    // The run limit of every mode of the policy of PairedFolder, which is the deadline of the open of its workers.
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(10);

    // The poll that opened when the command was recorded declares its worker busy, and the server holds it. The poll
    // that replaces it still lists the command, whose outcome is not confirmed, and it stays open afterwards: a
    // confirmation frees no worker.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("read")]
    [InlineData("write")]
    public async Task When_a_command_ends_the_open_poll_that_declared_its_worker_busy_is_replaced_at_once_by_one_that_declares_it_free(
        string modeWord)
    {
        OutpostModeEnum mode = TestCommands.ModeOf(modeWord);
        PairedFolder folder = PairedFolder.Create();
        FakeWorkerLauncher workers = new(folder.Data) { Runs = _ => FakeRun.EndsLater() };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);
        OutpostCommandMessage command = TestCommands.Of(Guid.NewGuid(), mode, TestTimes.Start);

        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary(host.Server.Sign(command)));
        ServerExchange second = await host.NextPollAsync();
        Assert.Equal(mode == OutpostModeEnum.Read ? (0, 1, 1) : (1, 0, 1), Free(second));

        workers.Process("accounting", mode).CompleteRun(TestOutcomes.Succeeded());
        ServerExchange third = await host.NextPollAsync();
        await second.AbortedAsync();

        OutpostPollRequest poll = third.ReadPoll();
        Assert.Equal((1, 1, 1), Free(third));
        Assert.True(poll.Number > second.ReadPoll().Number, "The number of the new poll is not above that of the replaced one.");
        Assert.Equal(TestTimes.Start, poll.Time);
        Assert.Equal([command.Id], poll.Received);
        Assert.Equal(1, host.Server.MostPollsAtOnce);

        (await host.NextOutcomeAsync()).Confirm();
        await host.Data.WaitForAsync(change => change.Line == $"delete {Operations.OutboxFile(command.Id)}");
        Assert.Equal(3, host.Server.Count(OutpostRequestKindEnum.Poll));

        third.AnswerPoll(host.Server.Ordinary());
        Assert.Empty((await host.NextPollAsync()).ReadPoll().Received);
        Operations.AssertInOrder(
            Operations.Since(host.Data, 0),
            $"received {command.Id}",
            "request poll",
            $"ended {command.Id}",
            "request poll",
            $"confirmed {command.Id}",
            "request poll");
    }

    // The first poll of the run opens while the workers still open their sessions, so it declares none. It is replaced
    // before any answer came, and the state of the polls stays unknown.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task When_a_worker_opens_its_session_the_open_poll_that_did_not_declare_it_is_replaced_at_once()
    {
        PairedFolder folder = PairedFolder.Create();
        FakeWorkerLauncher workers = new(folder.Data) { Opens = (_, _, _) => FakeOpenEnum.Later };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);
        ServerExchange first = await host.NextPollAsync();
        Assert.Equal((0, 0, 0), Free(first));

        workers.Process("accounting", OutpostModeEnum.Read).CompleteOpen();
        ServerExchange second = await host.NextPollAsync();
        await first.AbortedAsync();

        Assert.Equal((1, 0, 0), Free(second));
        Assert.True(second.ReadPoll().Number > first.ReadPoll().Number, "The number of the new poll is not above that of the replaced one.");
        Assert.Equal(TestTimes.Start, second.ReadPoll().Time);

        workers.Process("warehouse", OutpostModeEnum.Read).CompleteOpen();
        ServerExchange third = await host.NextPollAsync();
        await second.AbortedAsync();

        Assert.Equal((1, 0, 1), Free(third));
        Assert.Equal(1, host.Server.MostPollsAtOnce);
        Assert.Empty(Connections(host));
    }

    // The worker for Write becomes free after the second poll was built and before the agent waits for anything again:
    // its session opens inside the agent's call that sends that poll, whether the poll follows an answer or replaces the
    // first one. Nothing happens afterwards that would make the agent look at its workers. Write has a run limit of its
    // own, so that the test knows the timer of its open.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("follows-an-answer")]
    [InlineData("replaces-a-poll")]
    public async Task A_worker_that_opens_its_session_while_a_poll_is_being_sent_is_declared_at_once_too(string poll)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan writeRunLimit = 2 * RunLimit;
        PairedFolder folder = PairedFolder.Create();
        folder.Data.Root.Seed("policy.json", PairedFolder.Policy.Replace(
            "\"write\": { \"account\": \"outpost-write\" }",
            $"\"write\": {{ \"account\": \"outpost-write\", \"runLimit\": \"{writeRunLimit:c}\" }}",
            StringComparison.Ordinal));
        FakeWorkerLauncher workers = new(folder.Data) { Opens = (_, _, _) => FakeOpenEnum.Later };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);
        ServerExchange first = await host.NextPollAsync();

        host.Server.Arriving = _ =>
        {
            host.Server.Arriving = null;
            workers.Process("accounting", OutpostModeEnum.Write).CompleteOpen();

            // The pool counts the worker once the timer of its open is gone. The agent goes on only then.
            host.Clock.WaitForTimerEndedAsync(TestTimes.Start + writeRunLimit, cancellationToken)
                .WaitAsync(TestTimes.Deadline, cancellationToken)
                .GetAwaiter()
                .GetResult();
        };

        int read = 0;

        if (poll == "follows-an-answer")
        {
            first.AnswerPoll(host.Server.Ordinary());
        }
        else
        {
            workers.Process("accounting", OutpostModeEnum.Read).CompleteOpen();
            read = 1;
        }

        ServerExchange second = await host.NextPollAsync();
        Assert.Equal((read, 0, 0), Free(second));
        ServerExchange third = await host.NextPollAsync();
        await second.AbortedAsync();

        Assert.Equal((read, 1, 0), Free(third));
        Assert.Equal(TestTimes.Start, third.ReadPoll().Time);
    }

    // The worker ended with its command, so the end of the command frees none and the open poll stays. The slot starts
    // the next worker a tenth of retryDelayMax later, and once its session opened the poll is replaced.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task When_a_worker_ended_with_its_command_the_open_poll_is_replaced_only_once_the_next_worker_opened()
    {
        PairedFolder folder = PairedFolder.Create();
        FakeWorkerLauncher workers = new(folder.Data) { Runs = _ => FakeRun.Ends() };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);
        OutpostCommandMessage read = Read();

        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary(host.Server.Sign(read)));
        ServerExchange second = await host.NextPollAsync();
        (await host.NextOutcomeAsync()).Confirm();
        await host.Data.WaitForAsync(change => change.Line == $"delete {Operations.OutboxFile(read.Id)}");
        Assert.Equal(2, host.Server.Count(OutpostRequestKindEnum.Poll));

        await host.PassExactlyAsync(TestTimes.FirstDelay);
        ServerExchange third = await host.NextPollAsync();
        await second.AbortedAsync();

        Assert.Equal((0, 1, 1), Free(second));
        Assert.Equal((1, 1, 1), Free(third));
        Assert.Equal(TestTimes.Start + TestTimes.FirstDelay, third.ReadPoll().Time);
    }

    // The poll that replaced the first is the first whose answer is lost: connection lost is recorded for it, and the
    // agent waits the first delay, not the second.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_replaced_poll_records_no_connection_entry_and_the_first_lost_answer_after_it_waits_the_first_delay()
    {
        PairedFolder folder = PairedFolder.Create();
        FakeWorkerLauncher workers = new(folder.Data) { Runs = _ => FakeRun.EndsLater() };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);
        OutpostCommandMessage read = Read();

        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary(host.Server.Sign(read)));
        ServerExchange second = await host.NextPollAsync();
        workers.Process("accounting", OutpostModeEnum.Read).CompleteRun(TestOutcomes.Succeeded());
        ServerExchange third = await host.NextPollAsync();
        await second.AbortedAsync();

        // Whatever the agent does with the replaced poll, it has done by the time it acted on a later answer.
        (await host.NextOutcomeAsync()).Confirm();
        await host.Data.WaitForAsync(change => change.Line == $"delete {Operations.OutboxFile(read.Id)}");
        Assert.Equal<string>(["connected"], Connections(host));

        third.Fail(new HttpRequestException("The connection was reset."));
        await host.PassExactlyAsync(TestTimes.FirstDelay);
        await host.NextPollAsync();

        Assert.Equal<string>(["connected", "lost"], Connections(host));
    }

    // The state of the polls is lost and the delay has grown once when the poll is replaced: the replaced poll neither
    // ends that state nor changes the delay, which the next lost answer doubles.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_poll_replaced_after_a_lost_answer_leaves_the_state_lost_and_the_delay_as_it_has_grown()
    {
        PairedFolder folder = PairedFolder.Create();
        FakeWorkerLauncher workers = new(folder.Data) { Runs = _ => FakeRun.EndsLater() };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);

        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary(host.Server.Sign(Read())));
        (await host.NextPollAsync()).Fail(new HttpRequestException("The connection was reset."));
        await host.PassExactlyAsync(TestTimes.FirstDelay);
        ServerExchange third = await host.NextPollAsync();
        workers.Process("accounting", OutpostModeEnum.Read).CompleteRun(TestOutcomes.Succeeded());
        ServerExchange fourth = await host.NextPollAsync();
        await third.AbortedAsync();

        fourth.Fail(new HttpRequestException("The connection was reset."));
        await host.PassExactlyAsync(2 * TestTimes.FirstDelay);
        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary());
        await host.NextPollAsync();

        Assert.Equal<string>(["connected", "lost", "connected"], Connections(host));
    }

    // The command ends while the agent waits a tenth of retryDelayMax: its outcome goes at once, and the next poll,
    // which declares the worker, opens when the wait ends and not before.
    [Theory]
    [InlineData("lost")]
    [InlineData("older")]
    public async Task A_command_that_ends_does_not_shorten_the_wait_after_a_lost_answer_or_an_older_polls(string answer)
    {
        PairedFolder folder = PairedFolder.Create();
        EarlierRun.Append(folder, Reservation(EarlierRun.Time, PairedFolder.Agent, TestTimes.Start.UtcTicks));
        FakeWorkerLauncher workers = new(folder.Data) { Runs = _ => FakeRun.EndsLater() };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);

        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary(host.Server.Sign(Read())));
        MakeTheAgentWait(host, await host.NextPollAsync(), answer);
        await host.WaitForTimerAsync(TestTimes.Start + TestTimes.FirstDelay);
        workers.Process("accounting", OutpostModeEnum.Read).CompleteRun(TestOutcomes.Succeeded());
        await host.NextOutcomeAsync();
        await host.PassExactlyAsync(TestTimes.FirstDelay);
        ServerExchange third = await host.NextPollAsync();

        Assert.Equal(TestTimes.Start + TestTimes.FirstDelay, third.ReadPoll().Time);
        Assert.Equal((1, 1, 1), Free(third));
        Assert.Equal(3, host.Server.Count(OutpostRequestKindEnum.Poll));
    }

    // The same for a worker that opens its session during the wait.
    [Theory]
    [InlineData("lost")]
    [InlineData("older")]
    public async Task A_worker_that_opens_does_not_shorten_the_wait_after_a_lost_answer_or_an_older_polls(string answer)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        PairedFolder folder = PairedFolder.Create();
        EarlierRun.Append(folder, Reservation(EarlierRun.Time, PairedFolder.Agent, TestTimes.Start.UtcTicks));
        FakeWorkerLauncher workers = new(folder.Data) { Opens = (_, _, _) => FakeOpenEnum.Later };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);

        MakeTheAgentWait(host, await host.NextPollAsync(), answer);
        await host.WaitForTimerAsync(TestTimes.Start + TestTimes.FirstDelay);
        workers.Process("accounting", OutpostModeEnum.Read).CompleteOpen();

        // The pool counts the worker once the timer of its open is gone.
        await host.Clock.WaitForTimerEndedAsync(TestTimes.Start + RunLimit, cancellationToken)
            .WaitAsync(TestTimes.Deadline, cancellationToken);
        await host.PassExactlyAsync(TestTimes.FirstDelay);
        ServerExchange second = await host.NextPollAsync();

        Assert.Equal(TestTimes.Start + TestTimes.FirstDelay, second.ReadPoll().Time);
        Assert.Equal((1, 0, 0), Free(second));
        Assert.Equal(2, host.Server.Count(OutpostRequestKindEnum.Poll));
    }

    // The Read of accounting runs through the whole test. Meanwhile warehouse runs two commands one after the other, and
    // each time its worker is declared as soon as it is free.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_long_command_of_one_base_does_not_delay_the_commands_of_another()
    {
        PairedFolder folder = PairedFolder.Create();
        FakeWorkerLauncher workers = new(folder.Data) { Runs = _ => FakeRun.EndsLater() };
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start), workers);
        OutpostCommandMessage longRead = Read();
        OutpostCommandMessage first = Read("warehouse");
        OutpostCommandMessage second = Read("warehouse");

        (await host.NextPollAsync()).AnswerPoll(host.Server.Ordinary(host.Server.Sign(longRead), host.Server.Sign(first)));
        Assert.Equal((0, 1, 0), Free(await host.NextPollAsync()));

        workers.Process("warehouse", OutpostModeEnum.Read).CompleteRun(TestOutcomes.Succeeded());
        ServerExchange free = await host.NextPollAsync();
        Assert.Equal((0, 1, 1), Free(free));

        free.AnswerPoll(host.Server.Ordinary(host.Server.Sign(second)));
        Assert.Equal((0, 1, 0), Free(await host.NextPollAsync()));

        workers.Process("warehouse", OutpostModeEnum.Read).CompleteRun(TestOutcomes.Succeeded());
        ServerExchange freeAgain = await host.NextPollAsync();
        Assert.Equal((0, 1, 1), Free(freeAgain));
        Assert.Equal(TestTimes.Start, freeAgain.ReadPoll().Time);

        List<string> operations = Operations.Since(host.Data, 0);
        Operations.AssertInOrder(operations, $"received {longRead.Id}", $"ended {first.Id}", $"received {second.Id}", $"ended {second.Id}");
        Assert.DoesNotContain($"ended {longRead.Id}", operations);
        Assert.Equal(1, host.Server.MostPollsAtOnce);
    }

    // The second poll has its answer, with a command for warehouse, before the agent acts on the end of the first
    // command, which ended at once: both have ended when the agent looks. The answer is not thrown away, so its command
    // runs, although that poll declared the worker of accounting busy.
    [Fact]
    public async Task A_poll_that_already_has_its_answer_when_a_worker_becomes_free_is_acted_on()
    {
        PairedFolder folder = PairedFolder.Create();
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start));
        OutpostCommandMessage accounting = Read();
        OutpostCommandMessage warehouse = Read("warehouse");
        ServerExchange first = await host.NextPollAsync();

        host.Server.Arriving = second =>
        {
            host.Server.Arriving = null;
            second.AnswerPoll(host.Server.Ordinary(host.Server.Sign(warehouse)));
        };
        first.AnswerPoll(host.Server.Ordinary(host.Server.Sign(accounting)));

        Assert.Equal((0, 1, 1), Free(await host.NextPollAsync()));
        OutpostPollRequest third = (await host.NextPollAsync()).ReadPoll();

        Assert.Contains(warehouse.Id, third.Received);
        Operations.AssertInOrder(
            Operations.Since(host.Data, 0),
            $"received {accounting.Id}",
            "request poll",
            $"received {warehouse.Id}",
            "run warehouse read 1",
            "request poll");
    }

    // The same with a second poll whose connection already broke: it is lost, not replaced, and the agent waits.
    [Fact]
    public async Task A_poll_that_is_already_lost_when_a_worker_becomes_free_is_lost_as_any_other()
    {
        PairedFolder folder = PairedFolder.Create();
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start));
        ServerExchange first = await host.NextPollAsync();

        host.Server.Arriving = second =>
        {
            host.Server.Arriving = null;
            second.Fail(new HttpRequestException("The connection was reset."));
        };
        first.AnswerPoll(host.Server.Ordinary(host.Server.Sign(Read())));

        Assert.Equal((0, 1, 1), Free(await host.NextPollAsync()));
        await host.NextOutcomeAsync();
        await host.PassExactlyAsync(TestTimes.FirstDelay);
        ServerExchange third = await host.NextPollAsync();

        Assert.Equal(TestTimes.Start + TestTimes.FirstDelay, third.ReadPoll().Time);
        Assert.Equal((1, 1, 1), Free(third));
        Assert.Equal<string>(["connected", "lost"], Connections(host));
    }

    // 9 999 refused commands of an earlier run wait for their confirmation, so the poll declares one of the three free
    // workers (§6.2 of docs/protocol.md). The agent would declare no more now either, so the poll stays open while the
    // agent acts on the lost answer to an outcome: a poll that replaced it would say the same, and so would the next.
    [Fact]
    public async Task A_poll_that_declares_fewer_free_workers_only_for_want_of_room_in_received_is_not_replaced()
    {
        PairedFolder folder = PairedFolder.Create();
        StringBuilder lines = new();

        for (int index = 0; index < OutpostProtocol.MaxReceived - 1; index++)
        {
            Guid id = Guid.NewGuid();
            lines.Append(Refused(EarlierRun.Time, id, OutpostModeEnum.Read, OutpostOutcomeCodes.NotServed));
            folder.Data.Outcomes.Seed($"{id}.json", TestOutcomes.Own(OutpostAgentOutcomeKindEnum.Refused, OutpostOutcomeCodes.NotServed));
        }

        EarlierRun.Append(folder, lines.ToString());
        await using TestHost host = TestHost.Start(folder, new FakeClock(TestTimes.Start));

        Assert.Equal((1, 0, 0), Free(await host.NextPollAsync()));
        (await host.NextOutcomeAsync()).AnswerBare(503);
        await host.PassExactlyAsync(TestTimes.FirstDelay);
        await host.NextOutcomeAsync();

        Assert.Equal(1, host.Server.Count(OutpostRequestKindEnum.Poll));
    }

    private static OutpostCommandMessage Read(string baseKey = "accounting")
    {
        return TestCommands.Of(Guid.NewGuid(), OutpostModeEnum.Read, TestTimes.Start) with { Base = baseKey };
    }

    // The free workers that a poll declares, one of each mode at most: for Read and for Write of accounting, and for Read
    // of warehouse.
    private static (int Read, int Write, int Warehouse) Free(ServerExchange exchange)
    {
        IReadOnlyList<OutpostPollBase> bases = exchange.ReadPoll().Bases;

        return (bases[0].Read.Free, bases[0].Write!.Free, bases[1].Read.Free);
    }

    // Ends the poll with a lost answer, or with the answer to an older poll, after either of which the agent waits a
    // tenth of retryDelayMax.
    private static void MakeTheAgentWait(TestHost host, ServerExchange poll, string answer)
    {
        if (answer == "lost")
        {
            poll.Fail(new HttpRequestException("The connection was reset."));
        }
        else
        {
            poll.AnswerPoll(host.Server.Older(poll.ReadPoll().Number + 10));
        }
    }

    // The states of the polls that the connection entries of the run recorded, in their order.
    private static List<string> Connections(TestHost host)
    {
        return [.. AuditEntries.AppendedSince(host.Data, 0)
            .Where(entry => AuditEntries.Kind(entry) == "connection")
            .Select(entry => entry.GetProperty("state").GetString()!)];
    }
}
