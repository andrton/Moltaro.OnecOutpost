using Moltaro.OnecOutpost.Server;

namespace Moltaro.OnecOutpost.TestSupport.Loopback;

internal sealed partial class LoopbackServer
{
    // How a node is made, which another node of the same server, and the node started again, repeat: its signing key,
    // either the PEM in the options or the source that gives it, with the option left null; the change of the options;
    // and whether a module of the application holds the server in a container of its own, served by AgentsController, or
    // the application holds it and maps the endpoints with MapOutpostAgents.
    private sealed record NodeSetup(
        string? SigningKeyPem,
        IOutpostSigningKeySource? KeySource,
        Action<OutpostServerOptions> Configure,
        bool InModule);
}
