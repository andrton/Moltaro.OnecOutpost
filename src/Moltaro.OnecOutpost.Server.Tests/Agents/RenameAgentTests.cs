using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using static Moltaro.OnecOutpost.TestSupport.Loopback.PollRequests;

namespace Moltaro.OnecOutpost.Server.Tests.Agents;

// Renaming agents through the public API, over loopback HTTP with test agents: the application gives a pending or a
// paired agent a new name, which the list of agents shows, and a revoked agent or an identity the server does not
// know keeps every name as it is. The option PollTimeout is 1 second, and each poll is answered when its hold ends.
[Trait("Requires", "PostgreSQL")]
public sealed class RenameAgentTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    // The paired agent serves a base before and after, so the rename changes its name in the list and nothing else.
    [Fact]
    public async Task A_renamed_agent_is_listed_with_its_new_name_and_keeps_working()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("agents_renamed", cancellationToken);
        using TestAgent paired = await server.PairAgentAsync(cancellationToken);
        using TestAgent pending = await server.CreateAgentAsync(cancellationToken);
        await server.PollToTheEndOfItsHoldAsync(paired, [ReadAndWrite("accounting")], cancellationToken);
        OutpostAgent before = await FindAsync(server, paired.Id, cancellationToken);

        Assert.True(await server.Server.RenameAgentAsync(paired.Id, "Agent of the warehouse", cancellationToken));
        Assert.True(await server.Server.RenameAgentAsync(pending.Id, "Agent of the office", cancellationToken));

        OutpostAgent after = await FindAsync(server, paired.Id, cancellationToken);
        Assert.Equal("Agent of the warehouse", after.Name);
        Assert.Equal(before.State, after.State);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(before.PairedAt, after.PairedAt);
        Assert.Equal(before.LastPollAt, after.LastPollAt);
        Assert.Equal(before.AgentVersion, after.AgentVersion);
        Assert.Equal<OutpostBase>(before.Bases, after.Bases);

        OutpostAgent renamedPending = await FindAsync(server, pending.Id, cancellationToken);
        Assert.Equal("Agent of the office", renamedPending.Name);
        Assert.Equal(OutpostAgentStateEnum.Pending, renamedPending.State);

        await pending.PairAsync(cancellationToken);
        await server.PollToTheEndOfItsHoldAsync(paired, [ReadAndWrite("accounting")], cancellationToken);

        Assert.Equal(OutpostAgentStateEnum.Paired, (await FindAsync(server, pending.Id, cancellationToken)).State);
        Assert.Equal<OutpostBase>(
            [new OutpostBase("accounting", ReadOpen: true, WriteOpen: true, Held: true)],
            (await FindAsync(server, paired.Id, cancellationToken)).Bases);
    }

    [Fact]
    public async Task Renaming_a_revoked_agent_or_an_unknown_identity_gives_false_and_keeps_every_name()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using LoopbackServer server = await StartAsync("agents_rename_refused", cancellationToken);
        using TestAgent agent = await server.PairAgentAsync(cancellationToken);
        Assert.True(await server.Server.RevokeAgentAsync(agent.Id, cancellationToken));

        Assert.False(await server.Server.RenameAgentAsync(agent.Id, "Agent of the warehouse", cancellationToken));
        Assert.False(await server.Server.RenameAgentAsync(Guid.NewGuid(), "Agent of the warehouse", cancellationToken));

        OutpostAgent listed = Assert.Single(await server.Server.GetAgentsAsync(cancellationToken));
        Assert.Equal("Test agent", listed.Name);
        Assert.Equal(OutpostAgentStateEnum.Revoked, listed.State);
    }

    private Task<LoopbackServer> StartAsync(string schemaName, CancellationToken cancellationToken)
    {
        return LoopbackServer.StartAsync(
            postgres,
            schemaName,
            options => options.PollTimeout = TimeSpan.FromSeconds(1),
            cancellationToken);
    }

    private static async Task<OutpostAgent> FindAsync(
        LoopbackServer server,
        Guid agentId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<OutpostAgent> agents = await server.Server.GetAgentsAsync(cancellationToken);

        return agents.Single(agent => agent.Id == agentId);
    }
}
