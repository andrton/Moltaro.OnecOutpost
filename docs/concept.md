# Moltaro.OnecOutpost — concept

This document is the authority for what the library guarantees: its semantics, its
protocol principles, its decisions and its non-goals. It describes the design;
[README.md](../README.md) says what of it is built.

**Status.** The owner agrees to this concept by merging it into `main`. The lab check of
section 12 changed decision D12 on 21 November 2026: the administrator may turn safe mode
off for the Writes of a base.

## 1. Where it comes from

Many companies keep their accounting and their warehouse in 1C:Enterprise 8.3, often in
one of its configurations sold under another name, such as BAS. The 1C server sits deep in
the back office. The only thing that reaches it is the 1C client, inside the company's
network, and nothing outside can connect to it.

Other systems still need it. They want reports over its data, simple changes, and more and
more often routine data entry: a document filled in and posted by a program instead of a
person.

1C offers several ways in, and none of them fits this case as it is:

- **OData and HTTP or web services** need the database published on a web server that the
  caller can reach, which is exactly what the network does not allow.
  - OData writes objects and posts documents, and runs their handlers when it does. It has
    no arbitrary query, though, and cannot call the common modules of the configuration.
  - HTTP services need a change of the configuration or an extension.
- **Reading the DBMS directly** bypasses the rights of 1C. Its table names differ from one
  database to the next and change with updates, and writing that way is out of the
  question.
- **Driving the 1C client** through its forms is slow and breaks whenever a form changes.

One way works everywhere: the **external connection** through the COM connector that is
installed with 1C. From any Windows machine of the network it opens a session in the
database with a 1C account. It needs no change of the configuration and no web server. It
offers the whole query language and everything the configuration does outside its forms:
posting, register movements, event subscriptions, its common modules. What it does not run
is the logic of forms, such as filling a field when a user picks a value. A program fills
those fields itself.

One condition comes with it. The code of an external connection runs in the process of the
COM connector, so a common module takes part only when the configuration makes it available
to an external connection. A typical configuration does that for its own modules. A module
that somebody added without it stops every write that reaches one of its handlers, until
the developer of that configuration sets the one flag of the module (section 12, O1).

What is missing is a safe way to use that connection from outside the network. The
observation behind this project is that a caller does not need an API for 1C. It needs a
**tunnel**: a script in the 1C language is carried to a machine next to 1C, run whole
inside 1C, and its result is carried back. Everything else, from a report to a posted
document, is a script.

## 2. What it is

| Part | Where it runs | What it does |
| --- | --- | --- |
| **Agent** | A Windows service on a machine of the back-office network | Dials out to the server, takes commands, checks them, runs them in COM workers and returns their outcomes |
| **COM worker** | A process the agent starts, per base and mode | Holds the external connection to one database under one 1C account and runs scripts in it through the executor |
| **Executor** | An external data processor (`.epf`) that the COM worker opens in 1C | Runs the text of a script inside 1C, with its parameters, and hands back its result and messages |
| **Server** | A .NET library inside an ASP.NET Core application, on as many nodes as it runs | Pairs agents, signs commands, hands them to the agents, keeps their outcomes, answers the application's Read and Write calls |
| **Console** | The agent machine | Installs and pairs the agent, writes its secrets, checks the connections to 1C and to the server, writes a local metadata report of a base |
| **Shell** | Any machine | Runs a server of its own and sends Read and Write by hand, to try the tunnel without an application |

A command travels like this:

1. The application calls Read or Write on a server node. The node signs the command,
   writes it to the store and sets a signal for the agent that serves the base.
2. A poll of that agent is waiting on some node. The signal wakes it, it takes the command
   in the store and returns it as the answer to the poll.
3. The agent checks the command, records it in its audit log and gives it to a COM worker
   of the base. The worker runs the script in 1C.
4. The agent sends the outcome to any node. That node writes it to the store, confirms it
   to the agent and sets a signal for the command.
5. The node where the application's call is waiting wakes, reads the outcome and returns
   it.

## 3. Semantics

### Terms

- **Agent**: one installed agent, known to the server by the identity and the public key
  it registered at pairing.
- **Base**: one 1C database that an agent serves, named by a key that its local policy
  declares. A key belongs to one agent on a server (rule 14).
- **Command**: one Read or one Write addressed to a base.
- **Script**: the 1C language text a command runs.
- **Caller key**: the key a caller gives a command to make it run once; required for a
  Write, optional for a Read.
- **Local policy**: the file on the agent machine that says which bases the agent serves,
  how it connects to each, which 1C account reads, which writes, whether writing is
  allowed, and the workers and run limits of each mode.
- **Audit log**: the local record of every command the agent received, and the agent's
  journal.
- **Outcome**: how a command ended. It is one of:
  - **Succeeded**, with the result and the user messages of 1C;
  - **Failed**, with an error code, the error text of 1C when 1C raised it, and the user
    messages;
  - **Refused**, with a code that says which check refused it;
  - **Unavailable**: the agent of the base is not connected, and no command was created;
  - **Expired**: the command did not reach the agent in time, and nothing ran (rule 7);
  - **Unknown**: a Write whose effect in 1C cannot be known, or whose outcome could not be
    delivered (rule 11).

### The two commands

- **Read** runs the script under the read account of the base, outside a transaction. It
  is read-only only through the rights of that account. The administrator gives the read
  account no right to change data, and the console's check lists every such right it has.
  A transaction that its script leaves open is rolled back, and the Read fails.
- **Write** runs the script under the write account of the base, inside one 1C
  transaction. Either everything the script did is committed, or nothing, with the one
  exception that rule 5 names.

The script's contract is the same for both:

- **`Parameters`** holds the parameters, read from a JSON object into a `Map` with string
  keys; with no parameters it is an empty `Map`. Inside it:
  - an object becomes a `Map` and an array an `Array`;
  - a string, number or boolean becomes the matching 1C value, and `null` becomes
    `Undefined`;
  - a string is never turned into a date by guessing.
- **`CallerKey`** holds the caller key, or `Undefined`. A Write script can use it to make
  itself idempotent, for example by marking what it creates, so that a later script can
  find out what an Unknown Write did.
- **`Result`** is set by the script and written as JSON. It may hold `String`, `Number`,
  `Boolean`, `Date`, `Undefined`, `Null`, `Array`, `Structure`, and `Map` with string keys.
  - A date is written as `YYYY-MM-DDThh:mm:ss`, without an offset, since 1C dates carry
    none.
  - `Undefined` and `Null` are written as `null`.
  - Any other value, such as a reference, fails the command with the code `result-type`.
    The script converts such values itself.
- **Each command gets a fresh executor object**, which runs the script with `Execute`. So
  a script cannot declare procedures or functions and cannot use `Return`. The 1C session
  of the worker lives on between commands, so what a script changes in the session can be
  seen by the next command of that worker.
- **The script runs in the 1C safe mode.** Safe mode forbids files, the network, COM,
  external components and starting programs, and privileged mode has no effect in it. The
  script can still do everything the account's rights allow with the data.
  - A Read always runs in safe mode.
  - A Write runs in safe mode unless the local policy turns it off for the base. Safe mode
    also binds the code of the configuration that a script calls, and a typical
    configuration does not post a document in it (section 12, O1). Only the administrator
    of the agent machine can turn it off; the server cannot.
  - The COM workers of a base whose Writes run without safe mode run under a Windows
    account of their own, which can read neither the agent's secrets nor its audit log.
  - In an external connection, the script and the configuration code it calls run in the
    COM worker on the agent machine, for a client-server base as well (section 12, O6).
  - Safe mode is what keeps a script away from the files of that machine, the agent's key
    and the local policy included. Where it is off, the account of the COM workers does.

### Rules

These are the guarantees. Each numbered rule has a deterministic test. The parts that only
1C can show, such as the transaction of the executor in rule 5, are also tested on a lab
machine, as section 11 says.

1. **Only a signed command runs.** The agent runs a command only when all of these hold:
   - its signature verifies, over its exact bytes, with the server key the agent pinned at
     pairing;
   - it names this agent, and a base and a mode that the local policy opens;
   - its protocol version is one the agent supports;
   - by the agent's clock it was issued no later than the allowed skew ahead, and its take
     deadline passed no longer than the allowed skew ago. The skew is an option of the
     server and travels in the signed command; the agent applies that value and has no
     setting of its own.

   Anything else is refused with a code, among them `expired` and `clock-skew`, and
   recorded in the audit log. A command whose signature does not verify is only recorded:
   nothing in it can be trusted, its identity included, so the agent reports nothing for
   it, and the server ends it by rules 7 and 11. Verified bytes that do not yield both a
   `protocol` and an `id` are only recorded too, with `form`, since they name no command that a
   refusal could answer. The checks run in the order that §7 of the
   [protocol](protocol.md) gives.
2. **The audit log comes first.** The agent records each command in the audit log:
   - when it receives it: time, identity, base, mode, caller key, script and parameters;
   - when it ends: its outcome and duration;
   - when the server confirms the outcome.

   A command that the agent cannot record does not run. The audit log is also the agent's
   journal for rules 3 and 11, and it keeps its entries for at least a day.
3. **A command runs once on its agent.** A command whose identity is in the audit log
   does not run again. The agent sends its recorded outcome, or nothing while it still runs.
   Suppose a command was received and has no recorded outcome, because the agent or its
   worker stopped. A Write then ends as Unknown, and a Read as Failed with the code `lost`.
4. **A caller key makes a command run once.** The server accepts one command per base and
   caller key. A call is checked against its caller key before anything else, so a call
   whose key names an existing command follows this rule and never returns Unavailable.
   - A repeat with the same mode, script and parameters waits for the outcome of the first
     and returns it. The script is compared exactly; the parameters are compared as JSON
     values, so the order of keys and the notation of numbers do not matter.
   - A repeat with anything else is refused with the code `caller-key-conflict`.
   - When the first command ended as Expired or Refused, nothing ran, so the key is free
     again and a repeat creates a new command.
   - An outcome is kept for its retention, 7 days by default. After that the key is free.
     A repeat that finds its command just as the purge removes it is served as if it had
     arrived after the purge. The server applies the same admission rules again with the
     original caller key.
5. **Failed means nothing was written.** A Write fails only when 1C rolled back its
   transaction, or when its script never started.
   - The executor checks the type of the result and the size of the whole outcome before
     it commits. The size of an outcome is the length of the UTF-8 text of its outcome
     object as it travels, with the result, the user messages and the error text, every
     escape counted as it is written (§8 of the [protocol](protocol.md)). Before
     the check, the executor trims the messages and the text to fit and marks that it did.
     An outcome that still fails either check rolls the Write back and fails it with
     `result-type` or `result-too-large`. The size limit, 16 MiB by default, travels in the
     signed command, so the agent and the server judge by the same number. A Read is
     checked the same way.
   - When the agent cannot tell whether the commit happened, the outcome is Unknown, never
     a success or a failure.
   - The server never turns the outcome of a Write into Failed after the agent reported it.
   - A script that ends the executor's transaction itself, with `CommitTransaction` or
     `RollbackTransaction`, voids this rule for its Write. The executor reports Unknown
     when it finds no active transaction after such a script, and when its own commit
     raises. A script that leaves a transaction of its own open is rolled back and fails.
6. **An agent that is not connected is an error at once.** A paired agent counts as
   connected while the lease of its newest poll in the store has not run out. The lease of
   a poll is its hold, the smaller of the poll timeout it carries and the server's, plus a
   grace, 10 seconds by default, counted from the moment the poll is recorded. It ends no
   later than the poll's signed time plus the allowed skew plus that hold and grace, judged
   by the clock of the node that records the poll (§6.2 of the [protocol](protocol.md)).
   - A call to a base whose agent is not connected returns Unavailable at once and creates
     no command, unless its caller key names an existing command (rule 4).
   - An agent that is gone is reported as connected no longer than the lease its last poll
     would have had, plus the difference between the clocks of the nodes, which are
     expected to be synchronized. Its polls held back on the path extend this, together,
     by at most the allowed skew plus the lead its clock had over the node's when it sent
     them.
   - An agent whose clock is behind the node's by more than the skew plus the grace shows
     as connected only for part of each poll, and behind by more than the skew plus the
     hold plus the grace never. Calls for it may then get Unavailable where they would get
     Refused with `clock-skew`.
   - A live agent that reads an answer for longer than the grace shows as not connected
     until its next poll.
   - The server keeps nothing for later delivery.
7. **A command waits for a poll only until its take deadline.** A command waits in the
   store until a poll of its agent takes it, but at most until its take deadline, 30
   seconds by default. Then it ends as Expired. Taking and expiring are one conditional
   change of the command in the store, judged by the clock of the node that makes the
   change; the first to commit wins, whatever the clocks say.
   - **A command keeps its place in a queue that moves.** While no poll has taken the
     command, every call that waits for it moves its take deadline on, at about each third
     of the time it gives: the node signs the same command again, with a new issue time and
     a new take deadline. It does so only while the agent is connected and the queue moves:
     another command of the same base and mode runs, or one that a poll took has ended since
     the waiting one was last signed. So a command does not expire because others run before
     it, and a wait in the queue is still finite, since every run has a limit (rule 9).
   - A command that a poll took is never signed again, so one signed form of a command at
     most leaves the server.
   - A command that no poll ever took expires at its take deadline. So it expires within
     that time after its last caller stopped waiting, its node stopped or its agent
     disconnected. When nothing runs in its mode, for example because no worker could open
     a session in 1C, it expires too: after the last run ended, its take deadline moves on
     at most once. A queue that starts to move only in the last third of a command's time
     starts too late for that command.
   - A command that was ever handed out may still reach the agent, from a lost or held-back
     poll answer, and the agent accepts it until its own clock passes the take deadline
     plus the skew (rule 1). So the agent's clock decides when such a command expires.
     Every poll carries the agent's time, inside its signature. The command expires when
     a poll of its agent, whose time is past the take deadline plus the skew, does not
     list it. Until then it stays taken, and rule 11 applies.
   - An agent whose clock jumps back voids this rule.
8. **Workers bound what runs at once.** A base has workers for Read and, if writing is
   allowed, for Write, one of each by default. Each worker holds a session under the
   account of its mode.
   - A poll asks only for the modes of the bases that have a free worker.
   - Commands are handed out oldest first, by the store's sequence. With one worker the
     commands of a mode run one after another in that order. With more than one they may run
     at the same time, so a caller that needs an order waits for one outcome before its next
     call.
   - A worker that becomes free takes the next command at once, not when the open poll ends.
     The agent replaces a poll that declared fewer free workers than it has now. The server
     answers a poll without commands as soon as the outcome of a command shows that the
     worker it needs is free, so that an agent without the replacement polls again too.
9. **A script has a run limit.** The local policy gives each mode of a base a run limit.
   A script that exceeds it ends with its worker. A Read then fails with the code
   `run-limit`, and a Write is Unknown. The agent reports its run limits in its polls.
10. **Only the newest poll takes commands.** The agent has one poll open at a time, and it
    numbers its polls with numbers that increase across restarts. It starts from its clock,
    and when the server answers that a poll is older, it continues above the newest number
    that answer names, so that a clock set back stalls nothing.
    - A poll takes commands only while it is the newest poll of its agent in the store. A
      poll whose number is not greater than the newest one recorded counts as older, an
      exact replay included. An older poll ends without commands and changes nothing
      else: not the lease, not the bases, not the list of received commands.
    - The agent records every command it received in its audit log before it opens its
      next poll.
    - An agent that replaces its open poll (rule 8) cancels it first. Commands that its lost
      answer held are handed out again by rule 11.
11. **A taken command is never lost and never doubled.** Every poll lists the commands the
    agent received whose outcome the server has not confirmed.
    - A command taken by a poll and missing from the list of a newer poll had not reached
      the agent by then. It is handed out again until its take deadline, and then ends as
      Expired when rule 7 says.
    - The agent sends an outcome until the server confirms it. The server accepts the first
      outcome of a command, and only from the agent it handed the command to; a later one
      changes nothing.
    - When the server, or something on the path, refuses an outcome for its size, the agent
      replaces it with Unknown `result-too-large` for a Write and Failed
      `result-too-large` for a Read, and sends that instead.
    - A taken command whose agent stays disconnected for longer than the command's run
      limit ends as rule 3 says: Unknown for a Write, Failed with `lost` for a Read.
    - When the agent comes back, the outcome the server set is replaced in two cases. The
      agent may report the real outcome of the command. Or a poll may show, as rule 7
      says, that the command never reached the agent; it then becomes Expired. This is
      the one case in which an outcome changes. Nobody is told that it changed: a caller
      sees the new outcome by repeating the command with its caller key.
    - The server confirms an outcome for a command it no longer knows, for example one
      removed after its retention, and keeps nothing of it, so the agent stops sending it.
12. **The caller decides how long it waits.** Read and Write return when the outcome is
    final, or when the caller cancels the wait. A cancelled wait does not stop the command; it
    only no longer moves its take deadline on (rule 7).
    A caller gets the outcome of a command later by repeating it with its caller key.
13. **Revoking an agent ends its work.** A revoked agent's requests are refused and its
    polls take nothing.
    - Its commands that no poll took end as Refused with `revoked`.
    - Its taken commands without an outcome end at once as rule 3 says.
14. **A base key belongs to the first agent that declares it.** Another agent that
    declares the same key is refused for that base: its poll answers report the key in
    `bases.claimed` (§6.2 of the [protocol](protocol.md)). This holds until
    the first agent is revoked or the application releases the key.
    - A release is refused while the agent that holds the key still declares it.
    - The next agent to declare a released key gets it.

### Pairing

1. The application creates a **pairing token** for a new agent. In one string it holds:
   - the identity of the token;
   - a random secret of 128 bits;
   - the SHA-256 fingerprint of the server's public signing key.

   The token can be used once and expires after 15 minutes by default, judged by the
   clock of the node that redeems it; a node whose clock is off makes it last that much
   longer or shorter. The server keeps the secret in its store until the token is used,
   and deletes it in the same change that redeems the token. A token that expires unused
   is removed by the next purge.
2. On the agent machine, the administrator runs the console with the server's address and
   the token.
3. The agent creates its own ECDSA P-256 key pair and keeps the private key as section 5
   says. It sends the identity of the token, its public key, and an HMAC-SHA256 of that key
   computed with the secret. The secret itself never travels, so nobody on the path can
   put another key in its place.
4. The server checks the HMAC and registers the key. It answers, signed with its own key,
   with the agent's identity, the agent's public key as it registered it, and its own
   public signing key. The agent checks the server's key against the fingerprint in the
   token, checks the signature and its own key in the answer, and pins the server's key.
   Any mismatch ends the pairing. The server refuses every failure of the checks of §6.1
   of the protocol alike, with a bare HTTP 403 without a body, which only ends the
   pairing.

The server keeps the agent's public key; no secret of the agent is ever on the server.
Every later request of the agent is signed with its key. The signature covers the exact
bytes of the body, the kind of request and the agent's identity. A replayed request
achieves nothing:

- a poll carries its number, so a replayed poll is never the newest and takes nothing
  (rule 10);
- only the first outcome of a command counts (rule 11);
- a token works once.

The application can revoke an agent (rule 13); it works again only after a new pairing. A
new signing key of the server takes a new pairing of every agent. Rotating the key without
that is later work.

### What protects what

| Threat | What stops it |
| --- | --- |
| Something on the path injects or changes a command or an answer of the server, for example a proxy that opens TLS or a compromised hop behind the ingress | The server's signature over the exact bytes, by the key the agent pinned (rule 1, §6), except a bare HTTP 413, which can only make an outcome less known (§6) |
| The same hop answers the pairing with its own key, or puts its own key in place of the agent's | The fingerprint of the server key in the pairing token, and the HMAC of the agent's key with a secret that never travels |
| A captured command is sent again, also after the caller was told it expired | The take deadline, the audit log, and an expiry of a handed-out command that the agent's own signed time decides (rules 1, 3, 7) |
| Someone poses as an agent, replays its requests or forges an outcome | The agent's signature on every request, the poll numbers (rule 10), and the rule that only the first outcome counts, and only from the agent the command was handed to (rule 11) |
| Two agents claim the same base, by mistake or on purpose | The first claim binds the key (rule 14) |
| The application, or whoever controls it, is compromised | It can run scripts only on the bases and in the modes the local policy opens, under the 1C accounts the administrator chose, in safe mode unless the administrator turned it off for the Writes of a base, and every command is in the local audit log |
| A script tries to reach the operating system | Safe mode. For the Writes of a base where the administrator turned it off, the script can do on the agent machine what the Windows account of that base's COM workers can, and that account can read neither the agent's secrets nor its audit log |
| The server's database leaks | It holds no agent secret and no signing key, which stays in the application's secret storage. It does hold the secrets of pairing tokens not used yet, until they are used, or until the purge after their expiry: whoever reads one in time can pair an agent of their own. It also holds the scripts, parameters and results of commands until their retention |
| A file of the agent machine leaks | The agent's private key and the 1C passwords are encrypted with DPAPI for that machine, so a copy is useless elsewhere |
| The whole agent machine is cloned | Nothing: the clone carries the agent's identity and secrets. Two running copies of one agent void rules 3 and 11. A clone must not run the agent until it is paired anew with a token of its own |

Confidentiality rests on TLS. Whoever opens TLS on the path can read the scripts,
parameters and results that pass, but can neither change nor inject them.

The library does not decide which scripts are allowed. The local policy decides bases,
accounts and modes. An application that wants to approve scripts does so before it calls
Write.

## 4. Liveness

- The agent has one poll open at a time. A poll waits on the server for up to its
  timeout, 25 seconds by default, below the idle limits of common proxies. Then the agent
  opens the next one. A worker that becomes free ends the wait sooner (rule 8).
- A call whose command waits in the queue reads the store at each third of the take timeout,
  10 seconds by default, and moves the take deadline on when rule 7 allows it.
- Every poll carries:
  - the protocol version, the agent version, the poll number, the agent's time and its
    poll timeout;
  - the bases, with their modes, free workers and run limits;
  - the received commands whose outcome is not confirmed.
- After an error, the agent retries with a growing delay, up to the longest delay of its
  local policy, 30 seconds by default.
- The agent judges deadlines by its own clock, with the skew the server puts in every
  command, 2 minutes by default (rule 1). Its polls carry its time (rule 7). The server's
  answers carry the server's time only so that the console can report the skew.
- A server node that stops loses nothing. A poll waiting on it ends, and the agent opens
  the next poll on any node. A command that the stopped node had taken and never delivered
  is handed out again (rule 11).
- When the host of the signals cannot be reached, waits end at their deadlines and polls
  at their timeouts. Every wait reads the store again when it rejoins the host, so nothing
  is lost, although commands may expire meanwhile.

## 5. Hosting

**The server** is added to an ASP.NET Core application with its options, and maps the
endpoints of the agents under a prefix the application chooses. An application whose
endpoints are its own, such as MVC controllers created from a container of its own, serves
the same requests from one action instead: it allows anonymous access to it, gives it no
request timeout, lets nothing read the body before the library, and passes the requests
and answers through as they are. The application provides:

- **`ISignals` of [Moltaro.Signals](https://github.com/andrton/Moltaro.Signals)**, from the
  nuget.org package. On one node it is an in-process `SignalHost`. On several nodes it is a
  host in one process and clients in the others. The library never creates its own, so an
  application that already runs Signals keeps one mechanism.
  - The library's keys start with a prefix the application chooses, `outpost` by default,
    followed by the identity of an agent or of a command.
  - It opens one subscription per waiting poll and per waiting call. The application sizes
    the subscription limit of its Signals host for its agents and its concurrent calls.
- **The PostgreSQL connection and the schema** of the library's store. The store is an EF
  Core context of the library. Its migrations ship as EF Core migrations, and as SQL
  scripts for an application that applies migrations itself. The application gives
  it a database in the encoding UTF8, since the store compares the parameters of commands as `jsonb`, read
  from their signed UTF-8 text. Every node removes ended commands after their retention,
  and pairing tokens when they expire; removing is idempotent.
- **The signing key**, from the application's own secret storage. The store never holds
  it. The application gives it with the options, or registers a source that the server
  calls when it first needs the key, never at the start, so that a key created or read
  only at runtime is enough. The server keeps the first key it obtains; a failure to
  obtain it fails the call or the request that needed it, which can be tried again.
- **The authorization of callers.** Who may call Read or Write is the application's
  decision. The library authenticates only agents.

Its nodes need no sticky sessions. The ingress in front of them must let a poll stay open
for its timeout and let an outcome of the size limit through. A node that stops ends its
held polls at once when its container has the application's lifetime; without it, a held
poll ends when its hold does, up to the poll timeout, or when the web server aborts it.

**The agent** runs as a Windows service under its own account, not LocalSystem.
- Its machine needs the COM connector of the same version as the 1C:Enterprise server. As
  far as is known, one COM connector is registered per bitness on a machine. An agent
  machine then serves the bases of one platform version per bitness; open item O8 checks
  this.
- It starts its COM workers with the bitness of that connector and ends them with itself.
  A Write running at that moment is Unknown (rule 3).
- A worker that crashes or hangs is ended and started again, with a growing delay.

**The local policy** is a JSON file in the agent's data folder, kept by the administrator
of that machine. For each base it gives:

- the key;
- the connection: a 1C:Enterprise server and an infobase name, or the infobase folder of
  a file base;
- the read account, and the write account if writing is allowed;
- the workers and the run limit of each mode.

**The data folder** holds the local policy, the secrets, the audit log and the outcomes
not yet confirmed. Nobody but administrators, SYSTEM and the agent's account has any right
to it. The agent's account may only read it, except where it writes the audit log and the
outcomes, and the agent refuses to start when the folder or a file it reads admits anybody
else.

**The secrets** are the agent's private key, the 1C account passwords and the passwords
of any Windows worker accounts. The console, run by an administrator, writes them in
the data folder using DPAPI for the machine. The administrator controls the local policy
and secrets on the agent machine.

**The audit log** is a set of local files, one JSON line per entry, one file per day. It
is kept for 90 days by default and never for less than a day. When the agent stops for a
fault after its start, such as an outbox file it cannot write, it records the reason,
unless the fault is a failed write of the log itself. See [Agent files and COM worker
messages](agent-files.md) for the file layouts, entry types and recovery rules.

**The executor** is built with the Designer of 1C:Enterprise 8.3.17.1851, the oldest
supported platform; the one of 1.0.2 departs from this (X3 of the
[exceptions](work/exceptions.md)). It is committed as the built `.epf` and its XML sources.

**The console** has these commands:

- install and uninstall the service;
- pair it;
- write a secret;
- register the COM connector of the installed platform for a bitness that has none;
- check:
  - the COM connector and its version;
  - the connection to each base under each account;
  - the rights to change data that the read account has;
  - for a base that may be written, the event subscriptions whose common module is not
    available to an external connection (section 1);
  - the worker accounts and the rights of the agent's account;
  - the access lists of the agent's folders, and the files of its data folder;
  - the server and the clock skew, without polling, so that the console never takes the
    place of the service's poll;
- write a local metadata report of a base: its objects, their fields and how they are
  stored, read in pages through the executor, in safe mode under the base's read account.
  The report is a local file for a developer and does not go through the server.

**The shell** depends on the server library. It needs a PostgreSQL connection, runs an
in-process `SignalHost`, keeps its signing key in a local file, and creates pairing tokens
for the agents it talks to.

## 6. Protocol

- HTTPS and JSON. Every request is made by the agent and signed with its key (section 3,
  Pairing). Every path carries the protocol version: `v1`.
- The agent has three requests:
  - **pair**, with the identity of the token, the agent's public key and its HMAC:
    answered, signed by the server, with the agent's identity, the registered key and the
    server's public signing key;
  - **poll**, carrying what section 4 lists: answered with the commands for the agent, or
    with none when its timeout ends or a worker it declared busy is free again, and with
    the server's time;
  - **outcome**, carrying the identity of a command and its outcome: answered with the
    confirmation.
- A command travels as the exact UTF-8 bytes of its JSON with a separate ECDSA P-256
  signature over those bytes. The agent verifies the bytes before it parses them, so no
  re-serialization stands between the signature and what runs.
- Every answer of the server that the agent acts on is signed in the same way and bound to
  the request it answers by the SHA-256 of that request's exact body. The agent verifies an
  answer before it acts on any of it, and treats an answer that does not verify as a lost
  one.
- There is one exception: a bare HTTP 413 to an `outcome` request, which an ingress, the
  web server or the library's own check of the length sends, before the body is read
  when the length is declared. The agent acts on it as rule 11 says, because all it can cause is Unknown or
  Failed `result-too-large`. That never claims a success and never frees a caller key, so
  a forged 413 can only make an outcome less known.
- A command names:
  - the protocol version, its identity, the agent, the base and the mode;
  - the caller key, if it has one;
  - the script and the parameters;
  - when it was issued, its take deadline, the allowed skew and the size limit of its
    outcome.
- [The protocol reference](protocol.md) gives the exact wire messages.

## 7. .NET surface

These types and methods are in the `Moltaro.OnecOutpost.Server` package. See
[Embedding the server](guides/server.md) for application setup and examples.

- `AddOutpostServer` registers the server with its `OutpostServerOptions`, and
  `MapOutpostAgents` maps the endpoints of the agents under a prefix;
- `OutpostAgentRequests` serves the same requests from an endpoint of the application,
  such as an MVC action routed `{version}/{request}`, with `HandleAsync`;
- the signing key is `SigningKeyPem` of the options, or comes from an
  `IOutpostSigningKeySource` that the application registers;
- `IOutpostServer` has these operations:
  - `CreatePairingTokenAsync` creates an `OutpostPairingToken`;
  - `GetAgentsAsync` lists the agents as `OutpostAgent`, with their bases as
    `OutpostBase`;
  - `RenameAgentAsync` changes the display name of an agent that is not revoked;
  - `RevokeAgentAsync` revokes an agent;
  - `ReleaseBaseAsync` releases a base key;
  - `ReadAsync` and `WriteAsync` take an `OutpostReadRequest` or an
    `OutpostWriteRequest`;
- `OutpostOutcome` is the outcome: its kind, the identity of the command, the result as
  JSON, the code from `OutpostCodes`, the error text, the user messages and whether they
  were trimmed;
- `OutpostMigrations` applies the migrations of the store, or gives them as SQL scripts.

The agent, COM worker, console and shell run as separate programs. The [agent guide](guides/agent.md)
describes installation, the local policy and the audit log. The [server guide](guides/server.md)
shows the shell's commands.

## 8. Decisions

| # | Decision | Why |
| --- | --- | --- |
| D1 | The agent dials out over HTTPS with long polling. There is no WebSocket and no gRPC | Polls pass every proxy and need nothing special from an ingress. A held socket would tie the agent to one node, which would still need the store and the signals to meet the caller |
| D2 | A tunnel with two commands, Read and Write, each a script in the 1C language. There is no model of 1C objects | A script reaches everything the configuration offers. A model would never be complete and would tie the library to configurations |
| D3 | 1C is reached through the external connection and the executor `.epf`. OData, HTTP services and the DBMS are not used | The external connection needs no change of the configuration and no web server, and keeps the rights and the logic of 1C |
| D4 | Every command, and every answer of the server that the agent acts on, is signed over its exact bytes with the server key that the agent pinned at pairing, checked against the fingerprint in the pairing token. The one exception is a bare HTTP 413 to an outcome (§6) | Nothing between the agent and the server can turn into a command or change what the agent acts on, whatever the TLS path looks like, beyond making an outcome less known |
| D5 | An agent signs every request with its own key pair, created at pairing and bound to its token by an HMAC with a secret that never travels. The server keeps only the public key. Polls are numbered, and only the newest takes commands | No secret of the agent ever travels or sits on the server, nobody on the path can pair in its place, and a replayed request achieves nothing |
| D6 | The local policy decides bases, accounts and modes. The server cannot change it, and there is no list of allowed scripts | The administrator of the back office keeps the last word, and the tunnel stays a tunnel |
| D7 | The audit log is written before a command runs, and it is also the agent's journal | The administrator sees everything that was done, independently of the server, and there is one record, not two |
| D8 | A caller key makes a command run once per base. It is required for a Write and optional for a Read. A Write runs in one transaction, and its result is checked before the commit. An unknown outcome is said to be unknown | A repeated call never posts a document twice, a failure means nothing changed, and a long command can be found again after a restart |
| D9 | The store is PostgreSQL through the library's own EF Core context. Nodes share nothing in memory and are woken through `ISignals` of Moltaro.Signals, which the application provides | Any node serves any request, and an application with its own signals keeps one mechanism |
| D10 | An agent that is not connected gives Unavailable at once. A command waits for a poll for at most its take deadline, then expires. A call whose command waits in a queue that moves takes that deadline further until a poll takes the command. A command that was handed out expires only when the agent's own signed time shows it can no longer accept it. Nothing is delivered later | A caller knows at once, a queue of parallel callers does not expire, and a command reported as expired never runs |
| D11 | COM runs only in worker processes, per base and mode, with the connector's bitness, and they end with the agent | A failure of COM ends at most the commands of one base, and no orphan session outlives the agent |
| D12 | Scripts run in safe mode. The administrator of the agent machine may turn it off for the Writes of a base; its COM workers then run under a Windows account of their own (the owner, 21 November 2026, after O1) | A script can work with data but cannot reach the operating system of the machine it runs on. A typical configuration does not post a document in safe mode, so without the exception a Write would be of no use there |
| D13 | The agent's private key and the 1C passwords are encrypted with DPAPI for the machine, in the agent's data folder, to which only administrators, SYSTEM and the agent's account have rights. The signing key of the server stays in the application's secret storage. The only secret in the store is that of an unused pairing token, deleted when it is used or removed by the purge after it expires | No secret travels, none lives long in the store, and a copied file is useless |
| D14 | The oldest supported platform is 1C:Enterprise 8.3.17.1851, and the executor is built with its Designer. The COM connector has the version of the 1C:Enterprise server | The oldest version in use by the first adopters, and a connector of another version does not connect |
| D15 | Versions stayed 0.x until a first production adopter ran on the library; 1.0.1 is the first release after that (the owner, 22 December 2026). Within one major version, agents and servers of different versions work together. Every request carries the protocol version | Agents sit on machines of a back office and are updated later than servers, so updating a server must not stop them |
| D16 | The library is generic and public, under Apache-2.0. Nothing of a particular customer or product goes into it | It can be read, trusted and used by anybody |
| D17 | A base key belongs to the first agent that declares it, until that agent is revoked or the application releases the key | The scripts of one database never reach another |

## 9. Non-goals and possible later work

Not goals:

- a model of 1C objects, a CRUD or OData-like API;
- lists of allowed scripts, or approval of scripts;
- delivery to an agent that is not connected;
- WebSocket, gRPC or any other transport;
- confidentiality beyond TLS;
- an agent on Linux, since the COM connector exists on Windows only;
- driving the forms of the 1C client;
- access to the DBMS of 1C;
- systems other than 1C.

Possible later work:

- rotating the signing key without pairing again;
- results larger than the limit, sent in parts;
- updating the agent from the server.

## 10. Existing tools

**Generic reverse tunnels**, such as SSH port forwarding, frp or hosted tunnel services,
carry a port, not a command. Using one would publish the external connection or a web
server to the outside, add a third party, and give neither a check of each command nor a
local record of it.

**Prior art for the studies.** Several established agents already dial out and take work
from a server. Each sprint on such a mechanism studies them first, as the
[development process](work/process.md#a-study-comes-before-a-design) requires, with their
licences checked at that time:

- the GitHub Actions runner, a long-polling agent that takes jobs from a service;
- the Azure Pipelines agent;
- Octopus Deploy's Halibut, a polling mode with pinned certificates.

## 11. Quality bar

- Every numbered rule of section 3 has a deterministic test, with time from a fake clock.
- The transport is tested over loopback HTTP, with an agent and a server in one test. The
  tests cover several nodes, a stopped node, a lost poll answer, an older poll, and a lost
  outcome.
- The store is tested against a real PostgreSQL.
- What only 1C can show, such as the executor, the COM worker, the script contract and the
  open items below, is tested on a lab machine with 1C:Enterprise 8.3.17.1851, never in
  CI: against a base built from the repository's own test configuration, and against
  copies of real typical databases. Both are client-server bases: the lab's 1C server
  gives a licence to nobody who opens a file base, so a file base, which the library
  serves through the same external connection, is not tried there. What no test can make
  is accepted by hand there.
- Latency. On a loopback stand without 1C, a command reaches a waiting poll and its
  outcome reaches the waiting caller each within 100 milliseconds at the 95th percentile.
  No hop waits for a fixed interval.

## 12. Open items

The check L1 ran on 21 November 2026 on a lab machine with 1C:Enterprise 8.3.17.1851,
against a copy of a typical client-server base, a configuration on the ordinary application
in the compatibility mode 8.2.13.

- **O1. Posting in safe mode.** *Answered: it does not post, and the owner changed
  decision D12.* In safe mode the write of a typical document fails: a handler of the typical
  configuration itself, its versioning of objects, opens a file when a document is
  written, and safe mode refuses that. Without safe mode the same document posts through
  the external connection with the same movements in all of its 32 registers as when a
  person posted it. Reads work in safe mode.

  The exception of D12 was tried on the same machine. Under an ordinary Windows account,
  not an administrator, the connection, the executor and the posting without safe mode
  work as before, and a Write script without safe mode is refused a file that only
  administrators may read, by Windows. Under an administrator the same script reads it.

  Before that, the document could not be written at all, with safe mode and without it.
  The base carried two common modules of its own whose event subscriptions cover its
  documents and registers, and neither was available to an external connection. 1C then
  calls the handler on the server and refuses to pass the document to it. Every
  subscription of the typical configuration itself is available. Setting the one flag on
  the two modules was enough.
- **O2. Opening the executor.** *Answered.* An external connection opens the executor from
  a file on the agent machine with `ExternalDataProcessors.Create`, in safe mode, on
  8.3.17.1851. The platform's protection against dangerous actions refuses the call, since
  nobody can answer its warning; the call passes with an
  `UnsafeOperationProtectionDescription` whose warnings are off, which changes nothing in
  the base, in the account or on the machine. On the test configuration, an account whose
  role has the right of external connection and the rights to the data, and nothing else,
  opens the executor and runs scripts; one without a right to change data is refused the
  change by 1C.
- **O3. Licences.** *Answered.* Every session of an external connection takes a client
  licence, here from the pool of the server. So a COM worker costs one licence for as long
  as it holds its session.
- **O4. JSON.** *Answered.* `ReadJSON` and `WriteJSON` behave as section 3 says, with one
  exception: `WriteJSON` refuses `Null`, alone or inside a value. The executor replaces
  `Null` with `Undefined` before it writes. A `Map` with a key that is not a string and a
  reference are refused, as section 3 expects.
- **O5. Long Writes.** *Answered in part.* Posting one typical document again took under
  four seconds, one measurement on an idle lab base. A Write holds the managed locks of its
  transaction until it ends, so the run limits of the plan stand until a loaded base says
  otherwise.
- **O6. Where scripts run.** *Answered.* For a client-server base too, the script runs in
  the process of the COM connector on the agent machine. So safe mode is what keeps a
  script away from that machine, and the code of the configuration takes part only where
  it is available to an external connection (section 1).
- **O7. User messages.** *Answered.* The executor collects the user messages of one
  command, in their order, and clears them before the next.
- **O8. One connector per bitness.** *Answered in part.* Installing 1C does not register
  the COM connector: it has to be registered before the first connection. One version was
  installed, so two versions of one bitness were not tried.

L1 also found:

- **The compatibility mode limits the language.** In the compatibility mode 8.2.13 a
  function that the platform has, such as `StrSplit`, is not defined, while JSON works. A
  script can use what the mode of its base allows. The executor is written for the lowest
  mode in use, and the test configuration runs in it.
- **The first connection of a process takes several seconds,** a later one about two, which
  is why a COM worker keeps its session between commands. The first connection of a
  Windows account that never used 1C took twenty seconds.
- **The language of 1C's own texts follows the Windows account.** The same error text and
  the same presentation of a date came in another language under another account, so
  nothing may depend on the wording of an error of 1C.
- **The lab runs on PostgreSQL.** The library does not see the DBMS of a base, so what L1
  found about rules holds on any of them. What it measured does not: the time of a
  posting and the behavior of locks under load belong to that DBMS and that machine, and
  are measured again before a default is trusted on another.
- Safe mode refuses a file and a COM object. A script that declares a procedure is
  refused. A Write whose script raises an error rolls back. A script that commits the
  transaction itself is recognized.
- **A nested rollback is silent in the compatibility mode 8.2.13** (S9, on the lab). After
  a script's `BeginTransaction` and `RollbackTransaction` inside a Write, the transaction
  still looks active and its commit does not raise, yet nothing the Write did is kept;
  any query raises from then on. So before the commit of a Write the executor runs a
  query, and a query that raises fails the Write as nothing written.
