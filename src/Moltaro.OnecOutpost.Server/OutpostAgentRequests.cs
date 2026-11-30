using Microsoft.AspNetCore.Http;
using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Server.Endpoints;

namespace Moltaro.OnecOutpost.Server;

/// <summary>
/// Serves the requests of the agents from an endpoint of the application's own, such as an action of an MVC
/// controller, for an application that does not map them with
/// <see cref="OutpostEndpointRouteBuilderExtensions.MapOutpostAgents"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="OutpostServiceCollectionExtensions.AddOutpostServer"/> registers it as a singleton, so a container has
/// one. An endpoint resolves it from the container that the server was registered in, for example by constructor
/// injection into a controller, and calls <see cref="HandleAsync"/> with the two route values of a route
/// <c>{prefix}/{version}/{request}</c>. <see cref="OutpostEndpointRouteBuilderExtensions.MapOutpostAgents"/> serves
/// the requests through it too, so the two ways answer an agent alike.
/// </para>
/// <para>
/// An application that hosts the requests itself has to keep to these rules, or agents fail to pair or to poll:
/// </para>
/// <list type="bullet">
/// <item><description>It maps the endpoint for POST only.</description></item>
/// <item><description>
/// It allows anonymous access to the endpoint. The library authenticates every request of an agent by its signature;
/// the application's authorization never applies to it.
/// </description></item>
/// <item><description>
/// It gives the endpoint no request timeout: a poll is held up to <see cref="OutpostServerOptions.PollTimeout"/>.
/// </description></item>
/// <item><description>
/// Nothing reads or binds the body of the request before the call, such as body binding, buffering or antiforgery
/// validation. The call sets the body size limit of each request itself, through
/// <see cref="Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature"/>.
/// </description></item>
/// <item><description>
/// Every hop in front of the application, such as an ingress, a proxy or IIS, lets a body of
/// <see cref="OutpostServerOptions.OutcomeSizeLimit"/> plus 4 KiB through, and lets a poll stay open for
/// <see cref="OutpostServerOptions.PollTimeout"/>.
/// </description></item>
/// <item><description>
/// The body and the headers of the request reach the call as the agent sent them, and the answer leaves as the call
/// wrote it, body and headers: nothing compresses, rewrites or adds to it, and nothing writes to the response after
/// the call.
/// </description></item>
/// <item><description>
/// Rate limiting, when it is wanted, is the application's, on its endpoint.
/// </description></item>
/// </list>
/// <para>
/// Every member may be called from any thread at any time, for any number of concurrent requests.
/// </para>
/// </remarks>
public sealed class OutpostAgentRequests
{
    // The version of the paths that this build serves (§1 of docs/protocol.md), and its requests, named in a path as
    // OutpostForms writes them. The dispatch below and the routes of MapOutpostAgents both take them from here.
    internal const string ServedVersion = "v1";

    internal static readonly IReadOnlyList<OutpostRequestKindEnum> ServedRequests =
    [
        OutpostRequestKindEnum.Pair,
        OutpostRequestKindEnum.Poll,
        OutpostRequestKindEnum.Outcome,
    ];

    private readonly PairHandler _pair;

    private readonly PollHandler _poll;

    private readonly OutcomeHandler _outcome;

    // Made only by AddOutpostServer, from the three handlers it registers.
    internal OutpostAgentRequests(PairHandler pair, PollHandler poll, OutcomeHandler outcome)
    {
        _pair = pair;
        _poll = poll;
        _outcome = outcome;
    }

    /// <summary>
    /// Answers one request of an agent, as <c>docs/protocol.md</c> says, and writes the answer to the response of
    /// <paramref name="context"/>.
    /// </summary>
    /// <param name="context">The context of the request, which nothing has read the body of.</param>
    /// <param name="version">The route value of the version segment of the path, such as <c>v1</c>.</param>
    /// <param name="request">The route value of the request segment of the path, such as <c>poll</c>.</param>
    /// <returns>A task that completes when the answer is written.</returns>
    /// <remarks>
    /// <para>
    /// Both names are compared without regard to case, as routing compares literal segments. The version <c>v1</c> with
    /// the request <c>pair</c>, <c>poll</c> or <c>outcome</c> is served as that request of the protocol. Any other
    /// version, whatever the request, gets the 400 with the code <see cref="OutpostCodes.ProtocolVersion"/> that the
    /// protocol gives every version it does not speak. The version <c>v1</c> with a request that names no request of
    /// the protocol gets a bare 404. Neither of the two reads anything of the request.
    /// </para>
    /// <para>
    /// The call takes the request alone: nothing binds its body before the checks of the protocol. The
    /// <see cref="HttpContext.RequestAborted"/> of the request cancels it; it takes no token of its own. An outcome of
    /// the protocol, a refusal included, is an answer the call writes, never an exception.
    /// </para>
    /// <para>
    /// The signing key is obtained when a request first needs it, as <see cref="IOutpostSigningKeySource"/> says: a
    /// <c>pair</c> once its token and proof have been checked, before the token is redeemed, and a <c>poll</c> or an
    /// <c>outcome</c> once its agent is found paired, before its body is read. A failure to obtain it fails the request
    /// with its exception, an exception of the source as it is, and changes nothing; the application's exception
    /// handling answers it, a 500 by default. The agent takes that answer to a <c>poll</c> or an <c>outcome</c> as a
    /// lost answer and tries again. To a <c>pair</c>, like any answer but a verified 200, it ends the pairing; the
    /// administrator pairs again, and the same token still works until it expires.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown by the call: <paramref name="context"/>, <paramref name="version"/> or <paramref name="request"/> is
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Reported by the task: the server or a middleware before the endpoint does not let the call set the body size
    /// limit of the request, as when something has read the body already; or the signing key cannot be obtained
    /// because <see cref="IOutpostSigningKeySource"/> gave <see langword="null"/> or a text that breaks the rule of
    /// <see cref="OutpostServerOptions.SigningKeyPem"/>. The request then fails with that exception, which the
    /// application's exception handling answers.
    /// </exception>
    public Task HandleAsync(HttpContext context, string version, string request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(request);

        // §9: the version is the first check, whatever the request names.
        if (!IsServedVersion(version))
        {
            return AgentAnswers.WriteUnsupportedVersionAsync(context);
        }

        if (!TryFindRequest(request, out OutpostRequestKindEnum kind))
        {
            AgentAnswers.WriteBare(context, StatusCodes.Status404NotFound);

            return Task.CompletedTask;
        }

        // Each handler takes the HttpContext alone, so that nothing binds the body before the checks of §9.
        return kind switch
        {
            OutpostRequestKindEnum.Pair => _pair.HandleAsync(context),
            OutpostRequestKindEnum.Poll => _poll.HandleAsync(context),
            OutpostRequestKindEnum.Outcome => _outcome.HandleAsync(context),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
    }

    // Compared without regard to case, as routing compares literal segments. The route constraint of MapOutpostAgents
    // for every other version asks this too.
    internal static bool IsServedVersion(string version)
    {
        return string.Equals(version, ServedVersion, StringComparison.OrdinalIgnoreCase);
    }

    // The request of the served version that a name of the path names, compared without regard to case, as routing
    // compares literal segments. False for a name that is no request of the protocol.
    private static bool TryFindRequest(string request, out OutpostRequestKindEnum kind)
    {
        foreach (OutpostRequestKindEnum served in ServedRequests)
        {
            if (string.Equals(request, OutpostForms.WriteRequestKind(served), StringComparison.OrdinalIgnoreCase))
            {
                kind = served;

                return true;
            }
        }

        kind = default;

        return false;
    }
}
