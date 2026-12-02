# Moltaro.OnecOutpost.Server

The server of Moltaro.OnecOutpost, embedded in an ASP.NET Core application. It lets the
application read and write 1C:Enterprise 8.3 and BAS databases that sit in a back office
where nothing outside can connect to them. A Windows agent next to 1C dials out to this
server over HTTPS, takes the commands the server signed, runs each script in the 1C
language through the COM connector and returns its result as JSON. The server pairs the
agents, signs the Read and Write commands, holds the agents' polls and keeps the outcomes
in PostgreSQL. Its nodes share nothing in memory. The package carries the protocol
assembly.

## Install

```bash
dotnet add package Moltaro.OnecOutpost.Server
```

## Embed it

Register an `ISignals` of Moltaro.Signals, add the server with its PostgreSQL store and its
signing key, apply the migrations of the store and map the endpoints of the agents:

```csharp
// One node: an in-process SignalHost. Several nodes share one host, the others connect as clients.
builder.Services.AddSingleton<ISignals>(_ => new SignalHost(new SignalHostOptions
{
    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
    Token = signalsToken,
}));

builder.Services.AddOutpostServer(options =>
{
    options.ConnectionString = connectionString;
    options.SigningKeyPem = signingKeyPem;
});

WebApplication app = builder.Build();

await OutpostMigrations.MigrateAsync(connectionString, "outpost");
app.MapOutpostAgents("/outpost");
```

Resolve `IOutpostServer` to create pairing tokens, list, rename and revoke agents, and run
`ReadAsync` and `WriteAsync`. An application whose endpoints are MVC controllers serves the
agent requests through `OutpostAgentRequests`, and one that gets its signing key only at
runtime registers an `IOutpostSigningKeySource`.

## Learn more

- [Embedding the server](https://github.com/andrton/Moltaro.OnecOutpost/blob/v0.2.1/docs/guides/server.md)
- [Writing scripts](https://github.com/andrton/Moltaro.OnecOutpost/blob/v0.2.1/docs/guides/scripts.md)
- [Installing and running an agent](https://github.com/andrton/Moltaro.OnecOutpost/blob/v0.2.1/docs/guides/agent.md)
- [The full README](https://github.com/andrton/Moltaro.OnecOutpost/blob/v0.2.1/README.md),
  with the status, the Windows agent archive and the license
