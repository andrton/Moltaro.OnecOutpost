using System.Threading.Channels;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using Moltaro.Signals;

namespace Moltaro.OnecOutpost.Server.Tests.Polls;

// The subscription of one poll to the key of its agent, which reports each time the poll begins to wait for a set. A
// poll takes from the store before each of its waits, so a poll that waits again after a set of the key has looked at
// the store after it, and is still held. A poll that is answered gives its subscription up instead.
internal sealed class ObservedPoll(string agentKey) : ISignalSubscription
{
    // One item for each wait that no signal or Joined ended at once; completed when the poll gives its subscription up.
    private readonly Channel<bool> _waits = Channel.CreateUnbounded<bool>();

    private ISignalSubscription? _subscription;

    public string AgentKey => agentKey;

    // Called once, before the node has the subscription.
    public void Attach(ISignalSubscription subscription) => _subscription = subscription;

    // Completes once the poll waits for a set, after the waits that the test awaited before. A poll that ended
    // instead, answered or aborted, fails the test.
    public async Task WaitUntilHeldAsync(CancellationToken cancellationToken)
    {
        bool waits = await _waits.Reader
            .WaitToReadAsync(cancellationToken)
            .AsTask()
            .WaitAsync(LoopbackServer.Deadline, cancellationToken);

        Assert.True(waits && _waits.Reader.TryRead(out _), "The poll ended, answered or aborted, instead of being held.");
    }

    public ValueTask<SignalWaitResultEnum> WaitAsync(DateTimeOffset? until, CancellationToken cancellationToken)
    {
        ValueTask<SignalWaitResultEnum> wait = _subscription!.WaitAsync(until, cancellationToken);

        if (!wait.IsCompleted)
        {
            _waits.Writer.TryWrite(true);
        }

        return wait;
    }

    public void Dispose()
    {
        _subscription!.Dispose();
        _waits.Writer.TryComplete();
    }
}
