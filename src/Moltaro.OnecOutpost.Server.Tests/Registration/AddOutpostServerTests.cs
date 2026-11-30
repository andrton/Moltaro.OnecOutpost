using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moltaro.OnecOutpost.TestSupport;

namespace Moltaro.OnecOutpost.Server.Tests.Registration;

public sealed class AddOutpostServerTests
{
    // What resolving the server means: the server of the calls, and the requests of the agents.
    public static TheoryData<Type> ServerServices => [typeof(IOutpostServer), typeof(OutpostAgentRequests)];

    [Fact]
    public async Task The_server_is_one_instance_for_the_whole_container()
    {
        await using ServiceProvider services = ServerSetup.Create();

        IOutpostServer first = services.GetRequiredService<IOutpostServer>();
        IOutpostServer second = services.GetRequiredService<IOutpostServer>();

        Assert.Same(first, second);
    }

    // The container of an application, from which an endpoint of its own takes the requests of the agents, such as a
    // controller through its constructor.
    [Fact]
    public async Task The_agent_requests_are_one_instance_for_the_whole_container()
    {
        await using WebApplication app = ServerSetup.CreateApplication();

        OutpostAgentRequests first = app.Services.GetRequiredService<OutpostAgentRequests>();
        OutpostAgentRequests second = app.Services.GetRequiredService<OutpostAgentRequests>();

        Assert.Same(first, second);
    }

    [Fact]
    public void A_second_call_on_the_same_collection_is_refused()
    {
        ServiceCollection services = new();
        services.AddOutpostServer(ServerSetup.Require);

        Assert.Throws<InvalidOperationException>(() => services.AddOutpostServer(ServerSetup.Require));
    }

    // The library never registers an ISignals of its own: the application provides it.
    [Fact]
    public async Task Resolving_the_server_without_an_ISignals_is_refused_with_a_message_that_says_so()
    {
        ServiceCollection services = new();
        services.AddOutpostServer(ServerSetup.Require);

        await using ServiceProvider provider = services.BuildServiceProvider();

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IOutpostServer>());

        Assert.Contains("ISignals", exception.Message, StringComparison.Ordinal);
    }

    // A container built apart from any host, as a module of an application builds one, has no IHostApplicationLifetime.
    [Fact]
    public async Task A_container_without_an_application_lifetime_resolves_the_server_and_the_agent_requests()
    {
        await using ServiceProvider services = ServerSetup.Create();

        Assert.NotNull(services.GetRequiredService<IOutpostServer>());
        Assert.NotNull(services.GetRequiredService<OutpostAgentRequests>());
    }

    // Registration lets a null key pass, since a source may be registered after it; resolving the server finds none.
    [Theory]
    [MemberData(nameof(ServerServices))]
    public async Task Resolving_the_server_with_neither_a_signing_key_nor_a_key_source_is_refused_with_a_message_that_names_both(
        Type service)
    {
        await using ServiceProvider services = ServerSetup.Create(options => options.SigningKeyPem = null);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => services.GetRequiredService(service));

        Assert.Contains(nameof(OutpostServerOptions.SigningKeyPem), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IOutpostSigningKeySource), exception.Message, StringComparison.Ordinal);
        Assert.Contains("neither", exception.Message, StringComparison.Ordinal);
    }

    // Only one of the two may give the key; the source is registered after the server.
    [Theory]
    [MemberData(nameof(ServerServices))]
    public async Task Resolving_the_server_with_both_a_signing_key_and_a_key_source_is_refused_with_a_message_that_names_both(
        Type service)
    {
        await using ServiceProvider services = ServerSetup.Create(keySource: new TestKeySource());

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => services.GetRequiredService(service));

        Assert.Contains(nameof(OutpostServerOptions.SigningKeyPem), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IOutpostSigningKeySource), exception.Message, StringComparison.Ordinal);
        Assert.Contains("only one of the two", exception.Message, StringComparison.Ordinal);
    }
}
