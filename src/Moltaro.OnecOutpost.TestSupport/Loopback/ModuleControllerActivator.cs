using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;

namespace Moltaro.OnecOutpost.TestSupport.Loopback;

// Creates the controllers of the application from the container of the module they belong to, as a host that loads
// modules with containers of their own does: a controller takes what the module registered, and nothing of the
// application's container. The module's container owns what a controller takes, so a release has nothing to do.
internal sealed class ModuleControllerActivator(IServiceProvider module) : IControllerActivator
{
    public object Create(ControllerContext context)
    {
        return ActivatorUtilities.CreateInstance(module, context.ActionDescriptor.ControllerTypeInfo.AsType());
    }

    public void Release(ControllerContext context, object controller)
    {
    }
}
