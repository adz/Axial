---
title: Fix or allow a finding
linkTitle: Fix or allow a finding
description: Fix a Guardrails finding, claim the capability in a file that implements the service, or add an allowance or note.
---

# Fix or allow a finding

A finding is right most of the time. Fix it first. When the call must stay, choose the smallest permission that
covers it.

## Fix the code

Use the replacement the finding names. A raw clock read becomes `Clock.now`:

```fsharp
// Reported.
let now = DateTime.UtcNow

// Fixed.
let now = flow { let! now = Clock.now; return now }
```

## Claim a capability

A file that implements the service may call the raw API it owns. Mark the file with the capability on its `Compile`
item:

```xml
<Compile Include="Live/LiveClock.fs" AxialCapability="clock" />
```

`LiveClock.fs` may now read the system clock. It still may not read a file or an environment variable: it owns the
clock, not every effect. See [Capabilities](capabilities.html).

## Add an allowance

When no service fits and the call must stay, put an allowance comment on the line or the line before. It names the
rule and ends with the missing feature, `(gap: name)`, or why the call is deliberate, `(why: reason)`:

```fsharp
let client = new System.Net.Sockets.UdpClient() // axial-allow-raw-effect: Axial.Network does not offer UDP (gap: network-udp)
```

```fsharp
// axial-allow-raw-effect: (why: this test checks that the analyzer reports a real clock read)
let now = DateTime.UtcNow
```

An allowance covers one call. It cannot cover a file, and it cannot override `forbid`. `dotnet axial check` counts
allowances per gap and per why, and policy review lists every new one first.

## Acknowledge a guide finding with a note

Three rules are guides: `swallowed-exn`, an awaited delay under `guessed-wait`, and `task-surface`. They point at
code that is often wrong but sometimes right. Leave a note for these:

```fsharp
let acknowledged () =
    try
        failwith "failed"
    with _ ->
        // axial-note swallowed-exn: best-effort cleanup; the failure is reported elsewhere
        ()
```

The finding stays in the build output as Info, with your reason. A note never hides a finding. Put it on the
finding's line or the line before. For `swallowed-exn`, that is the first line inside the handler.

Which rules take an allowance or note:

| Rule | Allowance | Note |
| --- | --- | --- |
| `raw-effect` | `// axial-allow-raw-effect: <reason> (gap: name)` or `(why: reason)` | No |
| `raw-concurrency` | `// axial-allow-raw-concurrency: (why: reason)` or `(gap: name)` | No |
| `raise-in-flow`, `shared-fixture`, `dropped-cancel`, `reflection-format`, `fiber-resource`, `escaped-scope` | `// axial-allow-<rule>: <reason>` | No |
| `swallowed-exn`, awaited `guessed-wait`, `task-surface` | No | `// axial-note <rule>: <reason>` |
| `cancel-none`, `dropped-work` | No | No |

## Checkpoints

A checkpoint is a stricter build for CI and releases. Set `-p:AxialGuardrailsCheckpoint=true`, or run
`dotnet axial check --full`, which sets it. At a checkpoint, a guide finding without a note is an error, and a
malformed or stale note is an error. An ordinary build is not a checkpoint. See [Check in CI](check-in-ci.html).

## Invalid comments

[`stale-allow`](diagnostics/stale-allow.html) reports an allowance or note that is malformed, names an unknown rule,
has no reason, or no longer covers a finding. Every allowance and note is recorded in the policy lock.
