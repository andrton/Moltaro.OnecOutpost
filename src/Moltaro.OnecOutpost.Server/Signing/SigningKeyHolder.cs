namespace Moltaro.OnecOutpost.Server.Signing;

// Gives the server's signing key to everything that signs or reads its fingerprint: either the key that AddOutpostServer
// built from SigningKeyPem at registration, or the key of the application's IOutpostSigningKeySource, which it obtains
// when the key is first needed, never before, and keeps for the life of the container. AddOutpostServer registers one
// per container, made when the server is resolved; the server and the three handlers share it.
//
// Every need takes the key at one point, before it changes the store, so a key that cannot be obtained fails the need
// and changes nothing. A failure of the source is not kept: the next need calls it again. Concurrent first needs may
// each call the source; the first key kept is the one every need uses from then on. The key is published with
// Interlocked and read with Volatile, and no lock is held, so nothing waits on the source but the needs that called it
// (principle 10).
internal sealed class SigningKeyHolder
{
    // The source of the key, or null when the key was given at registration.
    private readonly IOutpostSigningKeySource? _source;

    // The key once it is known: from the start when it was given at registration, otherwise the first that a source
    // gave. Set once, never changed after.
    private ServerSigningKey? _key;

    public SigningKeyHolder(ServerSigningKey key)
    {
        _key = key;
    }

    public SigningKeyHolder(IOutpostSigningKeySource source)
    {
        _source = source;
    }

    // The key, from memory once it is known, otherwise from the source with the token of the need. An exception of the
    // source, a cancellation included, propagates as it is, and the cancellation of the need ends the wait for the
    // source; a text of the source that breaks the rule of SigningKeyPem, or none at all, gives
    // InvalidOperationException.
    public async ValueTask<ServerSigningKey> GetAsync(CancellationToken cancellationToken)
    {
        ServerSigningKey? key = Volatile.Read(ref _key);

        if (key is not null)
        {
            return key;
        }

        // The key is unknown only while a source gives it. The wait honors the token of the need even when the source
        // ignores it (principle 10); a call left behind then ends on its own, and nothing of it is kept.
        string? pem = await _source!.GetSigningKeyPemAsync(cancellationToken).WaitAsync(cancellationToken);

        // The message never contains the text: a text that breaks the rule may still be a secret (principle 9).
        if (pem is null || !ServerSigningKey.IsSigningKey(pem))
        {
            throw new InvalidOperationException(
                "The IOutpostSigningKeySource gave no signing key, or a text that is not exactly one PEM block, the PKCS#8 PEM, not encrypted, of an ECDSA P-256 private key, with nothing but white space around it.");
        }

        ServerSigningKey obtained = new(pem);

        // The first key kept is the one used from then on, whichever need obtained it.
        return Interlocked.CompareExchange(ref _key, obtained, null) ?? obtained;
    }
}
