using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Moltaro.OnecOutpost.Server.Tests.Endpoints;

// OutpostAgentRequests.HandleAsync refuses a null argument by the call itself. Any name that is not null passes, and is
// answered as the protocol says, which the tests of the endpoints state.
public sealed class HandleArgumentTests : IAsyncDisposable
{
    private readonly WebApplication _app = ServerSetup.CreateApplication();

    private OutpostAgentRequests Requests => _app.Services.GetRequiredService<OutpostAgentRequests>();

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    // An empty name is no request of the protocol, which the call answers; it is not a mistake of the caller.
    [Theory]
    [InlineData("v1", "poll")]
    [InlineData("", "")]
    public void Names_that_are_not_null_pass_the_checks(string version, string request)
    {
        ArgumentChecks.AssertPassed(() => Requests.HandleAsync(new DefaultHttpContext(), version, request));
    }

    [Fact]
    public void A_null_context_is_refused_with_the_name_of_its_parameter()
    {
        Assert.Throws<ArgumentNullException>("context", () => { _ = Requests.HandleAsync(null!, "v1", "poll"); });
    }

    [Fact]
    public void A_null_version_is_refused_with_the_name_of_its_parameter()
    {
        Assert.Throws<ArgumentNullException>(
            "version",
            () => { _ = Requests.HandleAsync(new DefaultHttpContext(), null!, "poll"); });
    }

    [Fact]
    public void A_null_request_is_refused_with_the_name_of_its_parameter()
    {
        Assert.Throws<ArgumentNullException>(
            "request",
            () => { _ = Requests.HandleAsync(new DefaultHttpContext(), "v1", null!); });
    }
}
