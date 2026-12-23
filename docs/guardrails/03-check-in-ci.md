---
title: Check in CI
linkTitle: Check in CI
description: The quick default build check, the complete Full check, and the checkpoint for CI and releases.
---

# Check in CI

Two checks exist: the quick check that runs on every build, and the full check for CI and releases.

| | Quick | Full |
| --- | --- | --- |
| Runs | Every `dotnet build`, by default | `-p:AxialGuardrailsMode=Full`, or `dotnet axial check --full` |
| Reads | Syntax of changed files | Every file, with type information |
| Rules | The rules syntax can decide | Every rule |

```bash
dotnet build                                 # Quick
dotnet build -p:AxialGuardrailsMode=Full     # Full
dotnet axial check --full                    # Full, every project, plus the policy review gate
```

The value is case-sensitive: `fast` or `FULL` fails. Nothing else picks the mode: not `CI`, not the Release
configuration, not the branch.

## What the quick check can miss

The quick check sees names, not types. It knows `DateTime.UtcNow` after `open System`, but not that `t` in `t.Result`
is a task. It skips shadowed or aliased names, short names whose namespace the file never opens, and inactive `#if`
branches. Rules that need types run only in Full. When the quick check is not sure, it reports the finding as Info and
labels it `[fast/unverified]`. No quick findings does not mean Full passes.

The quick check parses with the project's `DefineConstants`, `LangVersion`, `OutputType` and `OtherFlags`. A response
file in `OtherFlags` fails with `AXGINF001`, because the quick check cannot see the defines inside it; pass the flags
directly or use Full.

## A checkpoint

A checkpoint is a stricter build for CI and releases. It turns guide findings without a note, and malformed or stale
notes, into errors. Run it with `dotnet axial check --full`, which sets it, or with
`-p:AxialGuardrailsCheckpoint=true`.

## Full in CI

Run `dotnet axial check --full` in CI and before a release. It:

1. Fails if [policy review](policy-review.html) shows unreviewed loosening.
2. Builds the one `.slnx` or `.sln` in the current folder in Full mode, as a checkpoint. The configuration defaults
   to Release; change it with `--configuration <name>`.
3. Checks every F# project and target framework. A project without Guardrails fails, unless its project file sets
   `<AxialGuardrailsEnabled>false</AxialGuardrailsEnabled>`.
4. Fails on Error findings, a source it could not check (`AXGINF002`), or missing coverage.

Warnings, hints and baselined findings keep their severity. Build output goes to stderr, so `--json` output stays
parseable.

## Visual Studio

Visual Studio's MSBuild cannot load the quick check's parser. Asking for it there runs Full out of process instead,
and its errors are lowered to warnings. Use `dotnet build` for quick feedback.
