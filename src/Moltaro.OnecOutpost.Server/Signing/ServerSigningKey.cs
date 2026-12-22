using System.Security.Cryptography;
using Moltaro.OnecOutpost.Protocol;
using Moltaro.OnecOutpost.Protocol.Signing;

namespace Moltaro.OnecOutpost.Server.Signing;

// The server's signing key, made from a PEM that IsSigningKey accepted: by AddOutpostServer at registration from
// SigningKeyPem, or by SigningKeyHolder from the text of the application's IOutpostSigningKeySource. It keeps the private
// key as PKCS#8 bytes, which never leave the server (principle 9), and signs the answers to the agents and the commands
// (§3 of docs/protocol.md).
//
// .NET does not document an ECDsa as safe for concurrent use, so each signature imports the key into an ECDsa of its
// own and disposes it. Nothing here changes after the constructor, so no lock is needed.
internal sealed class ServerSigningKey
{
    private readonly byte[] _pkcs8;

    public ServerSigningKey(string pkcs8Pem)
    {
        using ECDsa key = ECDsa.Create();
        key.ImportFromPem(pkcs8Pem);

        _pkcs8 = key.ExportPkcs8PrivateKey();
        PublicKey = OutpostKeys.ExportPublicKey(key);
        Fingerprint = OutpostKeys.Fingerprint(PublicKey);
    }

    // The public key in the 91-byte form of §2, which the answer to pair carries and the agent pins.
    public byte[] PublicKey { get; }

    // The fingerprint of the public key (§2), which every pairing token carries.
    public string Fingerprint { get; }

    // The rule of the text of a signing key, the one check of both SigningKeyPem and the text of a key source: true when
    // the text is one PEM block with only white space around it, labelled PRIVATE KEY, which is PKCS#8 and not
    // encrypted, and its key is an ECDSA key on the named curve P-256. Nothing else may be in the text, so that the
    // import of the key reads exactly what this check accepted.
    public static bool IsSigningKey(string pem)
    {
        if (!PemEncoding.TryFind(pem, out PemFields fields)
            || !pem.AsSpan(fields.Label).SequenceEqual("PRIVATE KEY")
            || !pem.AsSpan(..fields.Location.Start).IsWhiteSpace()
            || !pem.AsSpan(fields.Location.End..).IsWhiteSpace())
        {
            return false;
        }

        // TryFind has checked the base64, so the decoding cannot fail.
        byte[] pkcs8 = Convert.FromBase64String(pem[fields.Base64Data]);

        using ECDsa key = ECDsa.Create();

        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out int bytesRead);

            if (bytesRead != pkcs8.Length)
            {
                return false;
            }
        }
        catch (CryptographicException)
        {
            // Not an ECDSA key, or not a well-formed one.
            return false;
        }

        ECCurve curve = key.ExportParameters(includePrivateParameters: false).Curve;

        return curve.IsNamed && curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
    }

    // Signs an answer over its signing input of §3, so that it fits only the one request it answers.
    public byte[] SignAnswer(
        OutpostRequestKindEnum kind,
        Guid agent,
        int status,
        ReadOnlySpan<byte> requestBody,
        ReadOnlySpan<byte> answerBody)
    {
        using ECDsa key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(_pkcs8, out _);

        return OutpostSignatures.SignAnswer(key, kind, agent, status, requestBody, answerBody);
    }

    // Signs the exact bytes of a command over its signing input of §3. A call signs its command when it creates it, and
    // again for every renewal while no poll took it (concept rule 7). The store keeps the last bytes and signature,
    // which every poll that hands the command out sends as they are.
    public byte[] SignCommand(ReadOnlySpan<byte> commandBytes)
    {
        using ECDsa key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(_pkcs8, out _);

        return OutpostSignatures.SignCommand(key, commandBytes);
    }
}
