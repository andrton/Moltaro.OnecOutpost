namespace Moltaro.OnecOutpost.ComWorker;

// The boundary of the COM connection: it opens a session in one base. ComConnector is the implementation of the
// program and the only one that touches COM; the automated tests give Worker a fake of their own instead.
internal interface IOneCConnector
{
    // Opens a session in the base under the account given. The location is the part of a 1C connection string that
    // names the base, on a 1C:Enterprise server or in an infobase folder; the connector adds the user and the password
    // to it, quoted as 1C wants. It throws when no session opens. The text of that failure may quote the password,
    // since 1C or .NET may quote a value it refused, so Worker writes it only when it does not hold the password.
    IOneCSession Connect(string location, string user, string password);
}
