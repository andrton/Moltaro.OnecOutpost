namespace Moltaro.OnecOutpost.Server;

/// <summary>
/// Gives the server its signing key at runtime, for an application that does not have the key when it registers the
/// server.
/// </summary>
/// <remarks>
/// <para>
/// The application registers one implementation in the container that the server is resolved from, and leaves
/// <see cref="OutpostServerOptions.SigningKeyPem"/> <see langword="null"/>: exactly one of the two gives the key.
/// </para>
/// <para>
/// The server resolves the source once, with the server, and calls it only when it first needs the key, such as for
/// the first pairing token, the first command, the first pairing whose token and proof are valid, or the first request
/// of a paired agent; never at registration and never when the host starts. It keeps the first key it obtains for the
/// life of the container, and calls the source no more after that.
/// </para>
/// <para>
/// A call that fails is not kept: the source throws, its task is cancelled, or it gives <see langword="null"/> or a
/// text that breaks the rule. The need that made the call then fails, and the next need calls the source again.
/// Concurrent first needs may each call the source; the first key kept is the one used from then on.
/// </para>
/// </remarks>
public interface IOutpostSigningKeySource
{
    /// <summary>
    /// Gives the server's signing key: the PKCS#8 PEM, not encrypted, of an ECDSA P-256 private key.
    /// </summary>
    /// <param name="cancellationToken">
    /// The token of what needs the key: the call of the application, or the request of an agent.
    /// </param>
    /// <returns>
    /// The PEM, by the same text rule as <see cref="OutpostServerOptions.SigningKeyPem"/>: exactly one PEM block
    /// labelled <c>PRIVATE KEY</c>, with nothing but white space before or after it.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The implementation gives the same key every time and on every node; a new key takes a new pairing of every
    /// agent. It may be called from any thread, and more than once at the same time.
    /// </para>
    /// <para>
    /// A text that breaks the rule, or <see langword="null"/>, fails the need with
    /// <see cref="InvalidOperationException"/>, whose message never contains the text. An exception of this method, a
    /// cancellation included, propagates to the need as it is: the call of the application fails with it, or the
    /// request of the agent fails with it. The server waits for this method no longer than the token of the need allows:
    /// when the token is cancelled, the need ends with <see cref="OperationCanceledException"/> even if the method
    /// ignores the token and goes on, and what it gives later is not kept.
    /// </para>
    /// </remarks>
    Task<string> GetSigningKeyPemAsync(CancellationToken cancellationToken);
}
