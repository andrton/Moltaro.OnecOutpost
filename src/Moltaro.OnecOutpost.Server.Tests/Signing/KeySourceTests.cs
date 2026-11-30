using System.Security.Cryptography;
using Moltaro.OnecOutpost.Protocol.Messages;
using Moltaro.OnecOutpost.Protocol.Signing;
using Moltaro.OnecOutpost.TestSupport;
using Moltaro.OnecOutpost.TestSupport.Loopback;
using Moltaro.OnecOutpost.TestSupport.Store;

namespace Moltaro.OnecOutpost.Server.Tests.Signing;

// A signing key that the application gives at runtime through an IOutpostSigningKeySource, with SigningKeyPem left null,
// on a node that maps the endpoints with MapOutpostAgents. The server calls the source only when it first needs the key,
// and keeps the first key it obtains. A need that the source fails, by throwing or by giving a text that breaks the rule
// of SigningKeyPem, fails before it changes the store, and nothing of it is kept: the next need calls the source again.
// Each source gives a key made for it until a test says otherwise.
[Trait("Requires", "PostgreSQL")]
public sealed class KeySourceTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    // The node maps its endpoints before it starts. The purge runs once when the host starts, and arms the delay of its
    // next round once that round has ended.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Starting_the_node_and_mapping_its_endpoints_do_not_call_the_key_source()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestKeySource keySource = new();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "key_source_at_start",
            keySource,
            cancellationToken);

        await server.WaitForTimerAsync(server.Clock.GetUtcNow() + server.Options.PurgeInterval, cancellationToken);

        Assert.Equal(0, keySource.Calls);
    }

    // The pairing needs the key a second time. The agent pins the server key of the answer, whose fingerprint has to be
    // the token's.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_first_need_calls_the_key_source_and_its_key_is_kept_for_the_token_and_the_pairing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestKeySource keySource = new();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "key_source_kept",
            keySource,
            cancellationToken);

        OutpostPairingToken token = await server.Server.CreatePairingTokenAsync("Test agent", cancellationToken);

        Assert.Equal(1, keySource.Calls);
        Assert.True(OutpostPairingTokenText.TryRead(token.Token, out OutpostPairingTokenText? text));
        Assert.Equal(OutpostKeys.Fingerprint(keySource.PublicKey), text.Fingerprint);

        using TestAgent agent = new(server.Client, server.Clock, token);
        OutpostPairAnswer answer = await agent.PairAsync(cancellationToken);

        Assert.Equal(keySource.PublicKey, answer.ServerKey);
        Assert.Equal(1, keySource.Calls);
    }

    // The vault that the source asks cannot be reached, and then can.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_key_source_that_throws_fails_the_creation_of_a_token_with_its_exception_and_changes_nothing_until_it_works()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestKeySource keySource = new();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "key_source_throws",
            keySource,
            cancellationToken);
        HttpRequestException unreachable = new("The vault cannot be reached.");
        keySource.Fail(unreachable);
        SchemaSnapshot before = await server.Schema.TakeSnapshotAsync(cancellationToken);

        Task<OutpostPairingToken> creation = server.Server.CreatePairingTokenAsync("Test agent", cancellationToken);
        HttpRequestException thrown = await Assert.ThrowsAsync<HttpRequestException>(() => creation);

        Assert.Same(unreachable, thrown);
        Assert.Equal(before.Lines, (await server.Schema.TakeSnapshotAsync(cancellationToken)).Lines);

        keySource.Work();
        OutpostPairingToken token = await server.Server.CreatePairingTokenAsync("Test agent", cancellationToken);

        Assert.Equal(2, keySource.Calls);
        Assert.Contains(await server.Server.GetAgentsAsync(cancellationToken), agent => agent.Id == token.AgentId);
    }

    // The node made the token and started again before the agent paired, so the pairing is the first need of the new
    // start. The request fails with the exception of the source, which the web host answers, with a 500 by default, and
    // which the agent takes as a lost answer.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_key_source_that_fails_during_a_pairing_fails_the_request_and_the_same_token_pairs_once_it_works()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestKeySource keySource = new();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            "key_source_fails_pairing",
            keySource,
            cancellationToken);
        OutpostPairingToken token = await server.Server.CreatePairingTokenAsync("Test agent", cancellationToken);
        await server.StopAsync(cancellationToken);
        await using LoopbackServer restarted = await server.StartAgainAsync(cancellationToken);
        keySource.Fail(new HttpRequestException("The vault cannot be reached."));
        using TestAgent agent = new(restarted.Client, restarted.Clock, token);
        SchemaSnapshot before = await restarted.Schema.TakeSnapshotAsync(cancellationToken);

        AgentAnswer failed = await agent.SendPairAsync(cancellationToken);

        Assert.Equal(500, failed.Status);
        Assert.Null(failed.Signature);
        Assert.Equal(before.Lines, (await restarted.Schema.TakeSnapshotAsync(cancellationToken)).Lines);

        keySource.Work();
        OutpostPairAnswer answer = await agent.PairAsync(cancellationToken);

        Assert.Equal(keySource.PublicKey, answer.ServerKey);
    }

    // A key of another curve, and two good keys in one text: the rule takes exactly one block of a P-256 key. Each is a
    // secret even when it is the wrong text, so no line of it is in the message. Null is no text at all.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("P-384")]
    [InlineData("second block")]
    [InlineData("null")]
    public async Task A_key_source_that_gives_a_text_breaking_the_rule_fails_the_need_without_the_text_in_the_message_and_nothing_is_kept(
        string kind)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestKeySource keySource = new();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            postgres,
            $"key_source_gives_{kind.Replace('-', '_').Replace(' ', '_').ToLowerInvariant()}",
            keySource,
            cancellationToken);
        string? text = BrokenText(kind);
        keySource.Give(text);

        Task<OutpostPairingToken> creation = server.Server.CreatePairingTokenAsync("Test agent", cancellationToken);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => creation);

        string[] lines = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string line in lines)
        {
            Assert.DoesNotContain(line, exception.Message, StringComparison.Ordinal);
        }

        keySource.Work();
        await server.Server.CreatePairingTokenAsync("Test agent", cancellationToken);

        Assert.Equal(2, keySource.Calls);
    }

    private static string? BrokenText(string kind)
    {
        return kind switch
        {
            "P-384" => CreateKeyPem(ECCurve.NamedCurves.nistP384),
            "second block" => $"{CreateKeyPem(ECCurve.NamedCurves.nistP256)}\n{CreateKeyPem(ECCurve.NamedCurves.nistP256)}",
            "null" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of broken text."),
        };
    }

    // The unencrypted PKCS#8 PEM of an ECDSA private key on the curve.
    private static string CreateKeyPem(ECCurve curve)
    {
        using ECDsa key = ECDsa.Create(curve);

        return key.ExportPkcs8PrivateKeyPem();
    }
}
