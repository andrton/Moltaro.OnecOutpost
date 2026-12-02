using System.Security.Cryptography;
using Moltaro.OnecOutpost.Server.Store;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Store;
using static Moltaro.OnecOutpost.TestSupport.Loopback.PollRequests;

namespace Moltaro.OnecOutpost.Server.Tests.Store;

// Renaming an agent in the store against a real PostgreSQL: one statement gives a pending or a paired agent its new
// name and changes nothing else; a revoked agent and an identity the store does not know change nothing. Each test
// works in a schema of its own.
[Trait("Requires", "PostgreSQL")]
public sealed class RenameTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    // The paired agent has polled, so its row has every column set, and it holds a base; the pending one has its token.
    [Fact]
    public async Task Renaming_a_pending_or_a_paired_agent_gives_true_and_changes_only_its_name()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MigratedSchema schema = await MigratedSchema.CreateAsync(postgres, "rename_agents", cancellationToken);
        FakeClock clock = new();
        OutpostStore store = new(schema.ConnectionString, schema.Name, clock);
        StoreAgent paired = await StoreAgent.PairAsync(store, clock, cancellationToken);
        await paired.PollAsync([ReadAndWrite("accounting")], cancellationToken);
        Guid pending = Guid.NewGuid();
        byte[] secret = RandomNumberGenerator.GetBytes(16);
        DateTimeOffset expiresAt = clock.GetUtcNow() + TimeSpan.FromMinutes(15);
        await store.CreatePairingTokenAsync(pending, "Pending agent", secret, expiresAt, cancellationToken);
        AgentRow pairedBefore = (await schema.FindAgentAsync(paired.Id, cancellationToken))!;
        AgentRow pendingBefore = (await schema.FindAgentAsync(pending, cancellationToken))!;
        PairingTokenRow tokenBefore = (await schema.FindTokenAsync(pending, cancellationToken))!;
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.True(await store.RenameAgentAsync(paired.Id, "Agent of the warehouse", cancellationToken));
        Assert.True(await store.RenameAgentAsync(pending, "Agent of the office", cancellationToken));

        pairedBefore.Name = "Agent of the warehouse";
        pendingBefore.Name = "Agent of the office";
        Assert.Equivalent(pairedBefore, await schema.FindAgentAsync(paired.Id, cancellationToken), strict: true);
        Assert.Equivalent(pendingBefore, await schema.FindAgentAsync(pending, cancellationToken), strict: true);
        Assert.Equivalent(tokenBefore, await schema.FindTokenAsync(pending, cancellationToken), strict: true);
        Assert.Equal(paired.Id, await schema.FindHolderAsync("accounting", cancellationToken));

        IReadOnlyList<OutpostAgent> agents = await store.ListAgentsAsync(cancellationToken);
        Assert.Equal("Agent of the warehouse", agents.Single(agent => agent.Id == paired.Id).Name);
        Assert.Equal("Agent of the office", agents.Single(agent => agent.Id == pending).Name);
    }

    [Fact]
    public async Task Renaming_an_agent_to_the_name_it_has_gives_true_and_changes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MigratedSchema schema = await MigratedSchema.CreateAsync(postgres, "rename_same", cancellationToken);
        FakeClock clock = new();
        OutpostStore store = new(schema.ConnectionString, schema.Name, clock);
        StoreAgent agent = await StoreAgent.PairAsync(store, clock, cancellationToken);
        SchemaSnapshot before = await schema.TakeSnapshotAsync(cancellationToken);

        Assert.True(await store.RenameAgentAsync(agent.Id, "Test agent", cancellationToken));

        Assert.Equal(before.Lines, (await schema.TakeSnapshotAsync(cancellationToken)).Lines);
    }

    [Fact]
    public async Task Renaming_a_revoked_agent_or_an_identity_the_store_does_not_know_gives_false_and_changes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MigratedSchema schema = await MigratedSchema.CreateAsync(postgres, "rename_refused", cancellationToken);
        FakeClock clock = new();
        OutpostStore store = new(schema.ConnectionString, schema.Name, clock);
        StoreAgent agent = await StoreAgent.PairAsync(store, clock, cancellationToken);
        Assert.True((await store.RevokeAgentAsync(agent.Id, cancellationToken)).Revoked);
        SchemaSnapshot before = await schema.TakeSnapshotAsync(cancellationToken);

        Assert.False(await store.RenameAgentAsync(agent.Id, "Agent of the warehouse", cancellationToken));
        Assert.False(await store.RenameAgentAsync(Guid.NewGuid(), "Agent of the warehouse", cancellationToken));

        Assert.Equal(before.Lines, (await schema.TakeSnapshotAsync(cancellationToken)).Lines);
    }

    // The race of a rename and a revocation, driven to a known order as the race of a create and a revocation is.
    // Another connection makes the agent Revoked and holds that change open until the rename is seen waiting for it;
    // then it commits. A rename that read the agent without waiting for it would rename a revoked agent.
    [Fact]
    public async Task A_rename_that_meets_a_revocation_waits_for_it_and_then_changes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MigratedSchema schema = await MigratedSchema.CreateAsync(postgres, "rename_against_revoke", cancellationToken);
        FakeClock clock = new();
        OutpostStore store = new(schema.ConnectionString, schema.Name, clock);
        StoreAgent agent = await StoreAgent.PairAsync(store, clock, cancellationToken);
        Task<bool> rename;

        await using (HeldLock revocation = await HeldLock.TakeAsync(
            schema.ConnectionString,
            $"UPDATE {schema.Name}.agents SET state = {(int)OutpostAgentStateEnum.Revoked} WHERE id = '{agent.Id}'",
            cancellationToken))
        {
            rename = store.RenameAgentAsync(agent.Id, "Agent of the warehouse", cancellationToken);

            await revocation.WaitForAsync([rename], cancellationToken);
            await revocation.CommitAsync(cancellationToken);
        }

        Assert.False(await rename);

        AgentRow? row = await schema.FindAgentAsync(agent.Id, cancellationToken);
        Assert.NotNull(row);
        Assert.Equal("Test agent", row.Name);
    }
}
