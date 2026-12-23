---
title: Guardrails
linkTitle: Guardrails
description: Axial.Guardrails reports ambient effects, exceptions in workflows, and unowned concurrency during the build.
---

# Guardrails

`Axial.Guardrails` reports code a test cannot control: a read of the system clock, a file, a random value, or the
console. Add it to each F# project that must keep its effects explicit.

```fsharp
open System

/// Reported: reads the wall clock, which a test cannot replace.
let isExpired (deadline: DateTimeOffset) = DateTimeOffset.UtcNow > deadline
```

Each finding names what to use instead:

```fsharp
/// Fixed: the clock comes from the environment, so a test installs its own.
let isExpired (deadline: DateTimeOffset) = flow {
    let! now = Clock.now
    return now > deadline
}
```

The analyzer is optional. Core `Axial` needs no policy file, so you can prototype without it. Add it when the code
settles, or when a coding agent writes it: an agent takes the shortcut a reviewer misses, and the build catches it
every time.

Other rules catch an exception raised inside `flow { }`, a `Task` that nothing owns, a dropped cancellation token,
and a test that sleeps and hopes. The `axial` command, from the `Axial.Tool` package, manages the policy file.

## Start here

1. [Get started](getting-started.html): install the analyzer, create the policy, see and fix one finding.
2. [Fix or allow a finding](fix-or-allow.html): fix the code, claim the capability, or add an allowance or note.
3. [Check in CI](check-in-ci.html): the quick default check, the full check, and what a checkpoint is.
4. [Review policy changes](policy-review.html): read and approve what loosened.
5. [Adopt with a baseline](baseline.html): accept the findings an existing codebase already has.

## Reference

- [The policy file](policy-file.html): roles, rule levels, capability claims, and exemptions.
- [Diagnostics](diagnostics/index.html): one page per rule, with what it reports and how to fix it.
- [Capabilities](capabilities.html): define your own service that owns a raw API.
- [Guardrails per package](per-package.html): turn rule sets on and off.
- [Build reports](build-reports.html): the report each build writes.

## Extend

- [Package rules](package-rules.html): ship simple rules with a package.
- [Write an effect analyzer](writing-effect-analyzers.html) and [package it](analyzer-packaging.html).
