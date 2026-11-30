using System.Security.Cryptography;
using Moltaro.OnecOutpost.Protocol.Signing;

namespace Moltaro.OnecOutpost.Server.Tests;

// A source of the signing key whose calls a test observes: it counts them, and each call gives what the test chose last,
// at first the key made for it. It completes asynchronously, as a source that asks a vault over the network does.
internal sealed class TestKeySource : IOutpostSigningKeySource
{
    // Guards _calls, _text and _failure.
    private readonly Lock _lock = new();

    private int _calls;

    // What a call gives, when it does not throw _failure: the PEM of the key, another text, or null.
    private string? _text;

    private Exception? _failure;

    public TestKeySource()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Pem = key.ExportPkcs8PrivateKeyPem();
        PublicKey = OutpostKeys.ExportPublicKey(key);
        _text = Pem;
    }

    // The key that the source gives while it works: the PKCS#8 PEM of an ECDSA P-256 private key.
    public string Pem { get; }

    // The public key of Pem in the form of §2 of docs/protocol.md: what an answer to pair carries, and what the
    // fingerprint in a pairing token is computed over.
    public byte[] PublicKey { get; }

    // How many times the server has called the source.
    public int Calls
    {
        get
        {
            lock (_lock)
            {
                return _calls;
            }
        }
    }

    // From the next call on, the source gives its key.
    public void Work()
    {
        Set(Pem, null);
    }

    // From the next call on, the source gives the text, which may be null.
    public void Give(string? text)
    {
        Set(text, null);
    }

    // From the next call on, the source throws the exception.
    public void Fail(Exception failure)
    {
        Set(null, failure);
    }

    public async Task<string> GetSigningKeyPemAsync(CancellationToken cancellationToken)
    {
        string? text;
        Exception? failure;

        lock (_lock)
        {
            _calls++;
            text = _text;
            failure = _failure;
        }

        await Task.Yield();

        if (failure is not null)
        {
            throw failure;
        }

        // Null only when the test chose it.
        return text!;
    }

    private void Set(string? text, Exception? failure)
    {
        lock (_lock)
        {
            _text = text;
            _failure = failure;
        }
    }
}
