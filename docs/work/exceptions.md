# Exceptions to the rules

[AGENTS.md](../../AGENTS.md) owns the rules of the project. This document records every
place where the project departs from one of them: which rule, where, why, and until when.
It exists so that a departure is a decision somebody can find and question later, not
something a reader has to guess from the code.

## How an exception is recorded

- An exception is approved by the owner before it is used.
- It is entered under **Approved, not in force yet** when the owner approves it, moved to
  **In force** by the change that introduces the departure, and moved to **Ended** by the
  change that ends it.
- An entry is numbered `X1`, `X2`, … and keeps its number for good. It names the rule in
  the words of `AGENTS.md`, the exact place of the departure, the reason the rule cannot be
  followed there, and what keeps the departure small.
- A temporary exception names the sprint or the event that ends it.

Some exceptions are also named in `AGENTS.md`, next to their rule, so that nobody takes
them for violations; this register gives each its reason and its bounds. A rule that is
replaced by another rule is reworded in `AGENTS.md` and is not recorded here.

An entry is a table:

| | |
| --- | --- |
| **Rule** | The rule, in the words of `AGENTS.md` |
| **Departure** | Where exactly the project departs from it |
| **Why** | Why the rule cannot be followed there |
| **Kept small by** | What bounds the departure |
| **Approved** | By whom and when |
| **Since** | The change or sprint that introduced it |
| **Until** | The sprint or event that ends it, or "Permanent" |

## In force

### X1. The built executor in Git

| | |
| --- | --- |
| **Rule** | "No secrets, tokens, machine paths, build output or run output in Git." (`AGENTS.md`, "Working Rules") |
| **Departure** | The built external data processor `src/Executor/*.epf` is committed next to its XML sources |
| **Why** | Only the 1C Designer builds an `.epf`, and CI has no 1C. The archive of a release needs the built file, and a reader of the repository can open it without the Designer |
| **Kept small by** | Only the `.epf` of the executor, built by the owner with the Designer of 1C:Enterprise 8.3.17.1851 from the sources in the same commit, and rebuilt whenever they change. No other build output |
| **Approved** | The owner, 20 November 2026 |
| **Since** | Epic 1, S9, 21 November 2026: the `.epf` built on the lab machine from the sources of the same branch, against which the tests that need 1C passed |
| **Until** | Permanent |

### X3. The executor of 1.0.2, built without the Designer

| | |
| --- | --- |
| **Rule** | "The oldest supported platform is 1C:Enterprise 8.3.17.1851, and the executor is built with its Designer" (concept D14), the bounds of X1, and "Tests that need 1C … run only on a lab machine" (`AGENTS.md`, "Tests And Samples"), whose lab tests accept a change of the executor |
| **Departure** | `src/Executor/OutpostExecutor.epf` of 1.0.2 is the file the Designer built for 0.1.0 with the text of its module replaced by `ObjectModule.bsl` of the same commit. `Moltaro.OnecOutpost.OneC.Tests` did not run against it |
| **Why** | No lab machine is available, and a large outcome took minutes on a deployed agent (Q11) |
| **Kept small by** | The file holds its module as plain compressed text. The same steps with the module of 0.1.0 give the Designer's file byte for byte; besides the module only the two version marks that belong to it changed. On 27 December 2026 the installed COM worker of 0.2.0 ran it in Reads on 1C:Enterprise 8.3.17.1851, on a restored copy of a base: 64 scripts of 64 were right, and the 61 that the earlier executor also ran gave the same outcomes, but for the line numbers in the texts of errors. No Write ran against it |
| **Approved** | The owner, 27 December 2026 |
| **Since** | 1.0.2 |
| **Until** | The next build of the executor with the Designer on a lab machine, where the tests that need 1C pass |

## Approved, not in force yet

### X2. The agent's wait for `100 Continue`

Waiting for the owner: entered by the coordinator of S6 as a draft, 22 November 2026, as
the S6 brief of the [epic document](epic-1-first-release.md) proposes it. Until the owner
approves it, the agent is built so; the owner may overturn it.

| | |
| --- | --- |
| **Rule** | "A timeout or a limit an application or an administrator can observe is an option with a default, validated when the object that uses it is created. … Such a value is never a constant in the code." (`AGENTS.md`, principle 10) |
| **Departure** | The agent's wait of one second for `100 Continue` before it sends the body of an `outcome` (§9 of `docs/protocol.md`) is a constant of the agent, the default of .NET, not a member of `policy.json` |
| **Why** | Its only effect is a second added to an outcome sent through a hop that strips `Expect`, and nobody has a reason to change it |
| **Kept small by** | It is the one wait of the agent that is not an option; every other wait is a member of `policy.json` or of the pairing answer |
| **Approved** | Waiting for the owner |
| **Since** | Epic 1, S6 |
| **Until** | Permanent |

## Ended

None.
