---
title: Get started with Guardrails
linkTitle: Get started
description: Install Axial.Guardrails, create the policy, and see and fix one finding.
---

# Get started with Guardrails

Install the analyzer and the `axial` command, create the policy, then check that the analyzer reports a finding.

1. Add the analyzer to each F# project it must check:

   ```bash
   dotnet add package Axial.Guardrails
   ```

2. Add the `axial` command as a local tool, so the repository pins its version:

   ```bash
   dotnet new tool-manifest   # once, if the repository has no .config/dotnet-tools.json
   dotnet tool install Axial.Tool
   ```

3. Create the policy files:

   ```bash
   dotnet axial init
   ```

`dotnet axial init` asks which CI host you use (GitHub, GitLab, Bitbucket, or Other) and creates three files at the
repository root. Commit all three:

| File | Holds |
| --- | --- |
| `Axial.Guardrails.toml` | The policy. |
| `Axial.Guardrails.baseline` | Findings you accepted when adopting Guardrails. Starts empty. |
| `Axial.Guardrails.lock` | The policy as a person last reviewed it. |

`init` only creates missing files; it never overwrites one. Pass `--ci github|gitlab|bitbucket|other` to skip the
question. With a global install (`dotnet tool install --global Axial.Tool`) the command is `axial` rather than
`dotnet axial`.

## See and fix one finding

Put this in a project that references `Axial.Guardrails` and `Axial`:

```fsharp no-check reason="Deliberate finding in a separate consumer project, not part of the docs build"
module Consumer
let now () = System.DateTimeOffset.UtcNow
```

The build fails with:

```text
error raw-effect: This call reads the ambient system clock through System.DateTimeOffset, which makes timing untestable.
The Axial guardrail asks for an explicit, mockable alternative: use Axial.IClock (Clock.now).
```

Fix the finding by taking the clock from the runtime, so a test can replace it:

```fsharp no-check reason="Deliberate finding in a separate consumer project, not part of the docs build"
module Consumer

open Axial

let isExpired (deadline: DateTimeOffset) = flow {
    let! now = Clock.now
    return now > deadline
}
```

No finding means the analyzer is not running in that project. Check the package reference. If the finding names an
effect, check that the guardrail for that effect's package is on.

## Day to day

- `dotnet build` runs the quick check: advice on the files you changed.
- `dotnet axial check --full` is the complete check for CI and releases.

The pages after this one cover [fixing or allowing a finding](fix-or-allow.html), the
[two checks](check-in-ci.html), [reviewing policy](policy-review.html), and
[adopting an existing codebase](baseline.html).
