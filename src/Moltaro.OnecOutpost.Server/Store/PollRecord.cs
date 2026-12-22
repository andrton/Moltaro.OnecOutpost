namespace Moltaro.OnecOutpost.Server.Store;

// What the record of a poll gives: the state for its answer; the commands that its list of received commands made
// Expired (rules 7, 11), whose keys are set once it committed; and the moment the poll it replaced was recorded, null
// for the agent's first. An older poll replaces none: Expired is empty and PreviousPollAt null.
internal sealed record PollRecord(PollState State, IReadOnlyList<Guid> Expired, DateTimeOffset? PreviousPollAt);
