using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Server.Endpoints;

namespace Moltaro.OnecOutpost.Server;

/// <summary>
/// Maps the requests of the agents in the endpoints of an ASP.NET Core application.
/// </summary>
public static class OutpostEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the requests of the agents as <c>POST {prefix}/{version}/pair</c>, <c>POST {prefix}/{version}/poll</c> and
    /// <c>POST {prefix}/{version}/outcome</c>.
    /// </summary>
    /// <param name="endpoints">The endpoints of the application.</param>
    /// <param name="prefix">
    /// The prefix of the paths: <c>/</c> followed by one or more segments of <c>A–Z a–z 0–9 - _ .</c> separated by
    /// <c>/</c>, not ending with <c>/</c>; no segment is <c>.</c> or <c>..</c>. For example <c>/outpost</c>.
    /// </param>
    /// <returns>The group of the endpoints, so that the application can add its own conventions, such as rate limiting.</returns>
    /// <remarks>
    /// <para>
    /// The requests are served by the <see cref="OutpostAgentRequests"/> of the container, which the call resolves, so
    /// they are answered exactly as an endpoint of the application's own that calls
    /// <see cref="OutpostAgentRequests.HandleAsync"/> answers them. Under the group, the call maps the POST routes
    /// <c>v1/pair</c>, <c>v1/poll</c> and <c>v1/outcome</c>, and the POST route <c>{version}/{request}</c> for every
    /// version other than <c>v1</c>, compared without regard to case. So a route of the application under the prefix,
    /// such as <c>POST {prefix}/v1/{name}</c> or <c>POST {prefix}/{x}/status</c>, does not take a request of the
    /// protocol, and a path <c>{prefix}/v1/{other}</c> that names no request of the protocol stays the application's.
    /// </para>
    /// <para>
    /// The version <c>v1</c> is served. A request for any other version is answered as the protocol says, with the code
    /// <see cref="OutpostCodes.ProtocolVersion"/>, never with a routing 404.
    /// </para>
    /// <para>
    /// The endpoints allow anonymous access, since the library authenticates agents itself by the signature of every
    /// request; the application's authorization never applies to them. Each endpoint has the body size limit that the
    /// protocol gives it, and the limit of the outcome request follows
    /// <see cref="OutpostServerOptions.OutcomeSizeLimit"/>, so that the web server's own default never refuses an
    /// outcome within the limit.
    /// </para>
    /// <para>
    /// The nodes need no sticky sessions. The ingress in front of them has to let a poll stay open for
    /// <see cref="OutpostServerOptions.PollTimeout"/> and let an outcome of
    /// <see cref="OutpostServerOptions.OutcomeSizeLimit"/> through.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown by the call: <paramref name="endpoints"/> or <paramref name="prefix"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: <paramref name="prefix"/> breaks the rule of endpoint prefixes.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call: <see cref="OutpostServiceCollectionExtensions.AddOutpostServer"/> was not called on the
    /// services of the application, or the server cannot be resolved, as when no <see cref="Moltaro.Signals.ISignals"/>
    /// is registered, or when neither <see cref="OutpostServerOptions.SigningKeyPem"/> nor an
    /// <see cref="IOutpostSigningKeySource"/> gives the signing key, or both do. The call never calls the source.
    /// </exception>
    public static RouteGroupBuilder MapOutpostAgents(this IEndpointRouteBuilder endpoints, string prefix)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ServerNames.CheckEndpointPrefix(prefix, nameof(prefix));

        // Null without AddOutpostServer. Resolving it resolves the server's parts, so a container without an ISignals,
        // or in which not exactly one of SigningKeyPem and an IOutpostSigningKeySource gives the signing key, is refused
        // here, at mapping. A source is resolved, never called.
        OutpostAgentRequests? requests = endpoints.ServiceProvider.GetService<OutpostAgentRequests>();

        if (requests is null)
        {
            throw new InvalidOperationException(
                "MapOutpostAgents needs AddOutpostServer on the services of the application.");
        }

        // The library authenticates agents itself, and a poll is held for its hold, so neither the application's
        // authorization nor its request timeouts apply.
        RouteGroupBuilder group = endpoints.MapGroup(prefix);
        group.AllowAnonymous();
        group.DisableRequestTimeout();

        // Every route is answered by OutpostAgentRequests, the one owner of the dispatch, which also names the served
        // version and its requests. Each delegate takes the HttpContext alone, so that nothing binds the body before the
        // checks of §9 of docs/protocol.md.
        //
        // The shapes of the routes keep their precedence over the application's own routes under the prefix: a literal
        // route for each request of the served version wins over one such as {prefix}/v1/{name}, and the route of
        // every other version, whose first parameter has a constraint, wins over one such as {prefix}/{x}/status.
        foreach (OutpostRequestKindEnum served in OutpostAgentRequests.ServedRequests)
        {
            string name = OutpostForms.WriteRequestKind(served);
            RequestDelegate handle = context => requests.HandleAsync(context, OutpostAgentRequests.ServedVersion, name);

            group.MapPost($"{OutpostAgentRequests.ServedVersion}/{name}", handle);
        }

        // Every other version gets the answer of §9 rather than a routing 404. The constraint never matches the served
        // version, so a path under it that names no request stays the application's. A matched route has both values,
        // as the text of its segments.
        RoutePattern otherVersion = RoutePatternFactory.Parse(
            "{version}/{request}",
            defaults: null,
            parameterPolicies: new RouteValueDictionary { ["version"] = new OtherVersionConstraint() });

        RequestDelegate unsupportedVersion = context => requests.HandleAsync(
            context,
            (string)context.GetRouteValue("version")!,
            (string)context.GetRouteValue("request")!);

        group.Map(otherVersion, unsupportedVersion).WithMetadata(new HttpMethodMetadata([HttpMethods.Post]));

        return group;
    }
}
