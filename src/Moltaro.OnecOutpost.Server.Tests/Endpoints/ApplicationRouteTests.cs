using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moltaro.OnecOutpost.Protocol.Codec;
using Moltaro.OnecOutpost.TestSupport.Loopback;

namespace Moltaro.OnecOutpost.Server.Tests.Endpoints;

// An application that maps routes of its own under the prefix of MapOutpostAgents, over loopback HTTP: POST
// {prefix}/v1/{name}, whose first segment is the literal of the served version, and POST {prefix}/{x}/status, whose
// second segment is a literal. Each matches a path of the protocol, and routing prefers the route whose segments are
// more literal, from the first segment on; the routes of MapOutpostAgents still take the paths of the protocol. The
// application's routes answer 200 with a body of their own, which no answer of the protocol has. The requests carry
// none of the headers of v1, so the server answers them before it reads their body or the store, which need not exist.
public sealed class ApplicationRouteTests
{
    private const string Prefix = "/outpost";

    private static readonly byte[] ApplicationAnswer = "application"u8.ToArray();

    // The header check of §9 refuses the request with its bare 400, as only the protocol does.
    [Theory]
    [InlineData("v1/pair")]
    [InlineData("v1/poll")]
    [InlineData("v1/outcome")]
    public async Task An_application_route_under_the_prefix_does_not_take_a_request_of_v1(string request)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartAsync(cancellationToken);

        RawAnswer answer = await SendAsync(app, request, cancellationToken);

        Assert.Equal(400, answer.Status);
        Assert.True(answer.IsBare);
        Assert.False(answer.BodySent);
    }

    [Fact]
    public async Task An_application_route_under_the_prefix_does_not_take_a_request_of_another_version()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartAsync(cancellationToken);

        RawAnswer answer = await SendAsync(app, "v2/status", cancellationToken);

        Assert.Equal(400, answer.Status);
        Assert.Equal(OutpostCodec.WriteUnsupportedVersion(), answer.Body);
        Assert.Null(answer.Signature);
        Assert.False(answer.BodySent);
    }

    [Fact]
    public async Task A_path_under_v1_that_names_no_request_is_answered_by_the_application_route()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartAsync(cancellationToken);

        RawAnswer answer = await SendAsync(app, "v1/status", cancellationToken);

        Assert.Equal(200, answer.Status);
        Assert.Equal(ApplicationAnswer, answer.Body);
    }

    private static async Task<WebApplication> StartAsync(CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        InProcessSignals.Add(builder.Services);
        builder.Services.AddOutpostServer(ServerSetup.Require);

        WebApplication app = builder.Build();

        try
        {
            RequestDelegate application = AnswerAsync;

            app.MapPost(Prefix + "/v1/{name}", application);
            app.MapPost(Prefix + "/{x}/status", application);
            app.MapOutpostAgents(Prefix);

            await app.StartAsync(cancellationToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    private static Task<RawAnswer> SendAsync(WebApplication app, string request, CancellationToken cancellationToken)
    {
        return RawExchange.SendAsync(
            new Uri(app.Urls.Single() + Prefix + "/"),
            request,
            [],
            "{}"u8.ToArray(),
            cancellationToken);
    }

    // The answer of the application's own routes; it never reads the body of the request.
    private static async Task AnswerAsync(HttpContext context)
    {
        context.Response.ContentLength = ApplicationAnswer.Length;

        await context.Response.Body.WriteAsync(ApplicationAnswer, context.RequestAborted);
    }
}
