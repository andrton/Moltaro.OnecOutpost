using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Moltaro.OnecOutpost.Server.Endpoints;

// The route constraint of the route of MapOutpostAgents that answers a version the server does not speak (§9 of
// docs/protocol.md): it matches every version but the one OutpostAgentRequests serves, compared as it compares them.
// A path under the served version that names no request of the protocol is never matched, so it stays the
// application's. As a constraint on the first parameter, it also gives the route precedence over an application route
// whose first segment is a parameter without one, such as {prefix}/{x}/status.
internal sealed class OtherVersionConstraint : IRouteConstraint
{
    public bool Match(
        HttpContext? httpContext,
        IRouter? route,
        string routeKey,
        RouteValueDictionary values,
        RouteDirection routeDirection)
    {
        return values.TryGetValue(routeKey, out object? value)
            && value is string version
            && !OutpostAgentRequests.IsServedVersion(version);
    }
}
