using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Protocol.Codec;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Outcomes;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using static Moltaro.OnecOutpost.TestSupport.Loopback.PollRequests;

namespace Moltaro.OnecOutpost.Server.Tests.Endpoints;

// The requests of the agents served from an endpoint of the application's own, over loopback HTTP, as an application
// whose HTTP surface is MVC controllers serves them from a plug-in module: an action [HttpPost("{version}/{request}")]
// with [AllowAnonymous] and [DisableRequestTimeout] under the module's route, api/modules/outpost/agents, which passes its
// HttpContext and the two route values to OutpostAgentRequests.HandleAsync (AgentsController of the test support). The
// module registers the signals, the server and a source of the signing key in a container of its own, built apart from
// the application's and without an IHostApplicationLifetime, and the application creates the controller from that
// container. The route of the action matches any version and any name, so HandleAsync answers what is not a request of
// the protocol itself, before it reads the body: the body is sent only when the server asks for it.
[Trait("Requires", "PostgreSQL")]
public sealed class ControllerEndpointTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_controller_with_the_server_from_a_container_of_its_own_serves_a_pairing_a_poll_and_the_outcome_of_a_read()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("controller_exchange", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        OutpostPollRequest poll = agent.NextPoll(server.Options.PollTimeout, [ReadOnly(TestCalls.BaseKey)]);

        (Task<OutpostOutcome> read, OutpostCommandMessage command) = await server.HandOutAsync(
            agent,
            poll,
            () => TestCalls.CallAsync(server.Server, "read", null, cancellationToken),
            cancellationToken);

        await agent.ConfirmOutcomeAsync(command.Id, AgentOutcomes.Succeeded("""{"rows":3}"""), cancellationToken);
        OutpostOutcome outcome = await read;

        Assert.Equal(OutpostModeEnum.Read, command.Mode);
        Assert.Equal(OutpostOutcomeKindEnum.Succeeded, outcome.Kind);
        Assert.Equal(command.Id, outcome.CommandId);
        Assert.Equal("""{"rows":3}""", outcome.Result!.Value.GetRawText());
    }

    // The request carries none of the headers of v1: the version is checked first, whatever the name.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("v2/poll")]
    [InlineData("v2/status")]
    public async Task A_version_other_than_v1_gets_the_unsigned_protocol_version_before_the_body_is_read(string request)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync(
            $"controller_version_{request.Replace('/', '_')}",
            cancellationToken);

        RawAnswer answer = await RawExchange.SendAsync(
            server.Address,
            request,
            [],
            "{}"u8.ToArray(),
            cancellationToken);

        Assert.Equal(400, answer.Status);
        Assert.Equal(OutpostCodec.WriteUnsupportedVersion(), answer.Body);
        Assert.Null(answer.Signature);
        Assert.False(answer.BodySent);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_path_under_v1_that_names_no_request_gets_a_bare_404_before_the_body_is_read()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("controller_no_request", cancellationToken);

        RawAnswer answer = await RawExchange.SendAsync(
            server.Address,
            "v1/status",
            [],
            "{}"u8.ToArray(),
            cancellationToken);

        Assert.Equal(404, answer.Status);
        Assert.True(answer.IsBare);
        Assert.False(answer.BodySent);
    }

    // The path names the poll of v1 in letters of another case, as routing would match it. The agent is pending, so it
    // has no key, and its poll gets the bare 401 of §9 before the body is read: neither the 400 of another version nor
    // the 404 of a path that names no request.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_version_and_the_name_of_the_request_are_compared_without_regard_to_case()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("controller_case", cancellationToken);
        using TestAgent agent = await server.CreateAgentAsync(cancellationToken);
        byte[] body = OutpostCodec.Write(agent.NextPoll(server.Options.PollTimeout, [ReadOnly(TestCalls.BaseKey)]));

        RawAnswer answer = await RawExchange.SendAsync(
            server.Address,
            "V1/Poll",
            agent.Headers(agent.Sign(OutpostRequestKindEnum.Poll, body)),
            body,
            cancellationToken);

        Assert.Equal(401, answer.Status);
        Assert.True(answer.IsBare);
        Assert.False(answer.BodySent);
    }

    private Task<LoopbackServer> StartAsync(string schemaName, CancellationToken cancellationToken)
    {
        return LoopbackServer.StartInModuleAsync(postgres, schemaName, new TestKeySource(), cancellationToken);
    }
}
