using System.Net;
using Moltaro.Signals;

namespace Moltaro.OnecOutpost.Server.Tests.Polls;

// The in-process Signals host of a node, which shows a test that a held poll looked at the store and is still held. The
// node subscribes each poll to the key of its agent; the test asks to observe the next one before it sends the poll.
// All other subscriptions and every set go to the host as usual.
internal sealed class ObservedSignals : ISignals, IAsyncDisposable
{
    private readonly SignalHost _host = new(new SignalHostOptions
    {
        ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        Token = "test-token",
    });

    private ObservedPoll? _next;

    public SignalConnectionStateEnum State => _host.State;

    public event EventHandler<SignalConnectionChangedEventArgs>? StateChanged
    {
        add => _host.StateChanged += value;
        remove => _host.StateChanged -= value;
    }

    // Observes the next subscription to the key, that of the poll which the test sends next.
    public ObservedPoll ObserveNext(string agentKey)
    {
        ObservedPoll observed = new(agentKey);
        Assert.Null(Interlocked.CompareExchange(ref _next, observed, null));

        return observed;
    }

    public ValueTask<SignalSetResult> SetAsync(string key, CancellationToken cancellationToken)
    {
        return _host.SetAsync(key, cancellationToken);
    }

    public ISignalSubscription Subscribe(string key, string group)
    {
        ISignalSubscription subscription = _host.Subscribe(key, group);
        ObservedPoll? observed = Volatile.Read(ref _next);

        if (observed?.AgentKey == key && Interlocked.CompareExchange(ref _next, null, observed) == observed)
        {
            observed.Attach(subscription);

            return observed;
        }

        return subscription;
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
