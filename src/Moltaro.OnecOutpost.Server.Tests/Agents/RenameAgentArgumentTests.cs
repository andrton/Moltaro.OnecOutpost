using Microsoft.Extensions.DependencyInjection;

namespace Moltaro.OnecOutpost.Server.Tests.Agents;

// RenameAgentAsync applies the rule of agent names that CreatePairingTokenAsync applies, which the tests of the
// protocol state in full.
public sealed class RenameAgentArgumentTests : IAsyncDisposable
{
    private readonly ServiceProvider _services = ServerSetup.Create();

    private IOutpostServer Server => _services.GetRequiredService<IOutpostServer>();

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public void An_agent_name_within_its_rule_passes_the_checks()
    {
        ArgumentChecks.AssertPassed(
            () => Server.RenameAgentAsync(Guid.NewGuid(), "Agent of the warehouse", ArgumentChecks.Cancelled));
    }

    [Fact]
    public void A_null_agent_name_is_refused_with_the_name_of_its_parameter()
    {
        Assert.Throws<ArgumentNullException>(
            "agentName",
            () => { _ = Server.RenameAgentAsync(Guid.NewGuid(), null!, TestContext.Current.CancellationToken); });
    }

    // The name is not trimmed: white space at its start breaks the rule, as it does at pairing.
    [Fact]
    public void An_agent_name_that_breaks_its_rule_is_refused_with_the_name_of_its_parameter()
    {
        Assert.Throws<ArgumentException>(
            "agentName",
            () => { _ = Server.RenameAgentAsync(Guid.NewGuid(), " agent", TestContext.Current.CancellationToken); });
    }
}
