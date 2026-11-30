using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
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
    /// <see cref="OutpostAgentRequests.HandleAsync"/> answers them. The call maps one POST route
    /// <c>{version}/{request}</c> under the group, which matches only the paths that are the protocol's: a version
    /// other than <c>v1</c>, whatever the request, and <c>v1</c> with <c>pair</c>, <c>poll</c> or <c>outcome</c>, both
    /// compared without regard to case. A path <c>{prefix}/v1/{other}</c> that names no request of the protocol stays
    /// the application's.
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

        // One route for every request of the protocol, answered by OutpostAgentRequests, the one owner of the dispatch.
        // Its constraint matches exactly the paths that HandleAsync answers as the protocol, so every other version gets
        // the answer of §9 of docs/protocol.md rather than a routing 404, and a path under v1 that names no request
        // stays the application's. The delegate takes the HttpContext alone, so that nothing binds the body before the
        // checks of §9; a matched route has both values, as the text of its segments.
        RoutePattern pattern = RoutePatternFactory.Parse(
            "{version}/{request}",
            defaults: null,
            parameterPolicies: new RouteValueDictionary { ["request"] = new ProtocolPathConstraint() });

        RequestDelegate handle = context => requests.HandleAsync(
            context,
            (string)context.GetRouteValue("version")!,
            (string)context.GetRouteValue("request")!);

        group.Map(pattern, handle).WithMetadata(new HttpMethodMetadata([HttpMethods.Post]));

        return group;
    }
}
