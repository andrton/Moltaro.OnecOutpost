namespace Moltaro.OnecOutpost.OneC.Tests.Lab;

// The base built from the repository's test configuration on the lab's 1C:Enterprise server, with the users
// outpost-read and outpost-write that Build-TestBase.ps1 creates.
internal sealed class LabTestBase
{
    // The key of the base in the tests' policies and commands.
    public const string Key = "test";

    // The 1C:Enterprise server, such as localhost:1541.
    public required string Server { get; init; }

    public required string Database { get; init; }

    public required LabAccount Read { get; init; }

    public required LabAccount Write { get; init; }
}
