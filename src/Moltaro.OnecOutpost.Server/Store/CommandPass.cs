namespace Moltaro.OnecOutpost.Server.Store;

// What a pass of a waiting call reads: the outcome of the command, or null while it has none; the moment at which time
// can next end it; and whether it is Waiting, so that Due is its take deadline, which a renewal may move on (rule 7).
internal sealed record CommandPass(OutpostOutcome? Outcome, DateTimeOffset Due, bool Waiting);
