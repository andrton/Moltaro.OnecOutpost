using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;
using Moltaro.OnecOutpost.Server;

namespace Moltaro.OnecOutpost.TestSupport.Loopback;

// The endpoint of the agents in an application whose HTTP surface is MVC controllers, as a plug-in module of such an
// application serves it under a route of its own: one action for every request of the protocol, which hands the request
// as it came to the OutpostAgentRequests that the controller takes from its container. Public, since MVC finds only
// public controllers.
[ApiController]
[Route(Prefix)]
public sealed class AgentsController(OutpostAgentRequests agentRequests) : ControllerBase
{
    // The route of the module, api/modules/{key}, and the agents under it.
    public const string Prefix = "api/modules/outpost/agents";

    // POST only, open to anonymous requests and without a request timeout: the library authenticates every request of an
    // agent by its signature, and holds a poll up to its poll timeout. The two route values are the only parameters, so
    // nothing binds the body.
    [HttpPost("{version}/{request}")]
    [AllowAnonymous]
    [DisableRequestTimeout]
    public Task HandleAsync(string version, string request)
    {
        return agentRequests.HandleAsync(HttpContext, version, request);
    }
}
