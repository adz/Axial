---
title: Guardrail diagnostics
linkTitle: Diagnostics
description: One page per Guardrails rule, with the problem it prevents, code it reports, and the fix.
---

# Guardrail diagnostics

Each rule has a name and a code. A finding reads:

```text
warning AXG001: raw-effect: Replace File.ReadAllText with …
```

You write the name in allowances, notes and the TOML. The code is what editors, CI, `NoWarn` and
`WarningsAsErrors` use.

| Rule | Code | The problem | Kind |
| --- | --- | --- | --- |
| [`raw-effect`](raw-effect.html) | AXG001 | A clock, file, random or other effect that a test cannot replace | Level per role |
| [`stale-allow`](stale-allow.html) | AXG002 | An allowance or note that is malformed or no longer needed | Block |
| [`raise-in-flow`](raise-in-flow.html) | AXG003 | An exception inside `flow { }` that callers cannot handle as an error | Block |
| [`shared-fixture`](shared-fixture.html) | AXG004 | A test value shared by every test in a module | Block |
| [`dropped-cancel`](dropped-cancel.html) | AXG005 | A task adapter that ignores its cancellation token | Block |
| [`reflection-format`](reflection-format.html) | AXG006 | Formatting that breaks under NativeAOT and trimming | Block |
| [`fiber-resource`](fiber-resource.html) | AXG007 | A fiber that returns a resource it has already released | Block |
| [`escaped-scope`](escaped-scope.html) | AXG008 | A queue, hub or cache returned from the run that shut it down | Block |
| [`raw-concurrency`](raw-concurrency.html) | AXG009 | A raw `Task` or thread that nothing owns | Block |
| [`swallowed-exn`](swallowed-exn.html) | AXG010 | A catch-all handler that throws the exception away | Guide |
| [`cancel-none`](cancel-none.html) | AXG011 | `CancellationToken.None`, which nothing can cancel | Block |
| [`dropped-work`](dropped-work.html) | AXG012 | A discarded `Task` or fiber | Block |
| [`guessed-wait`](guessed-wait.html) | AXG013 | A test that sleeps instead of waiting for what it checks | Block and guide |
| [`task-surface`](task-surface.html) | AXG014 | Raw `Task` code in domain and service code | Info |

## How a finding is described

Each finding has a kind, and some kinds read a level:

- **Kind** — Block, Guide, or Info. A Block finding is an error and takes no note. A Guide finding warns and takes a
  [note](../fix-or-allow.html#acknowledge-a-guide-finding-with-a-note). An Info finding never fails a build.
- **Level** — `allow`, `warn`, `deny`, or `forbid`. A role's level sets how strict the `raw-effect` rule is for files
  in that role. See [the policy file](../policy-file.html#rule-levels).
- **Severity** — Error, Warning, or Info. This is what the build prints. A Block finding at `deny` prints Error; the
  same `raw-effect` finding at `warn` prints Warning.

`guessed-wait` is both kinds: `Thread.Sleep` is a Block finding, and an awaited delay is a Guide finding. Capabilities
use `enforce` (report as an error) or `guide` (report as Info while callers migrate). The two checks are Quick and
Full; a [checkpoint](../check-in-ci.html#a-checkpoint) is a stricter Full build.

Use `allow`/`warn`/`deny`/`forbid` only for levels, Error/Warning/Info only for printed severity, Block/Guide/Info
only for kinds, and `enforce`/`guide` only for capabilities.

No rule offers an automatic fix except `raise-in-flow` (for a standalone `raise`) and `stale-allow` (removing a
directive on its own line). The others change behaviour, and only you know the right choice.
