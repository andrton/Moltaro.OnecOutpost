using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Moltaro.OnecOutpost.Server.Endpoints;

// The route constraint of the one route {version}/{request} that MapOutpostAgents maps: it matches exactly the paths
// that OutpostAgentRequests answers as the protocol, which it asks. So a version other than v1 gets the answer of §9 of
// docs/protocol.md rather than a routing 404, and a path under v1 that names no request of the protocol is never
// matched and stays the application's. It reads both values of the route, whichever parameter it is put on.
internal sealed class ProtocolPathConstraint : IRouteConstraint
{
    public bool Match(
        HttpContext? httpContext,
        IRouter? route,
        string routeKey,
        RouteValueDictionary values,
        RouteDirection routeDirection)
    {
        return values.TryGetValue("version", out object? version)
            && values.TryGetValue("request", out object? request)
            && version is string versionName
            && request is string requestName
            && OutpostAgentRequests.IsProtocolPath(versionName, requestName);
    }
}
