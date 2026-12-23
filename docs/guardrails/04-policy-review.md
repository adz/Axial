---
title: Review policy changes
linkTitle: Review policy changes
description: The lock records the reviewed policy; axial policy review shows what loosened, and a person approves it.
---

# Review policy changes

The policy lock records the policy as a person last reviewed it. When the policy loosens, `axial policy review`
lists the changes and a person approves them.

## The lock

`Axial.Guardrails.lock` records the TOML, the baseline, every allowance and note, capability claims, analyzer
settings and protected build files, and the reviewed commit.

`dotnet axial check` compares the repository with the lock:

```text
WARNING: Policy changed since the last review: 3 changes. Run `axial policy review`.
```

Drift is a warning and the exit code is 0. A corrupt lock or an unreadable policy fails. The lock makes changes
visible; it is not a security boundary, and anyone can edit it.

## Review what loosened

```bash
dotnet axial policy review              # since the reviewed commit in the lock
dotnet axial policy review --since v1.2.0
dotnet axial policy review --json
```

The review lists what lets more code through: new allowances first, then relaxed roles or rule levels, removed
capability definitions or `replaces` entries, a capability lowered to `guide`, a project claiming more files,
baseline growth, disabled analysis, and changed CI files. Tightening shows briefly.

Moving an allowance within its file is not a change. Changing its reason, or moving it to another file, is.

The first review needs `--since <tag-or-commit>`, because the lock has no reviewed commit yet.

## Approve

A person reads the review, then runs:

```bash
dotnet axial policy approve
git commit Axial.Guardrails.lock -m "Review Guardrails policy"
```

Approval records the current commit as reviewed. It checks no identity or signature. An agent can prepare policy
changes and run the review, but must not approve them.

## Gate a release

`dotnet axial policy review --check` prints the review and exits non-zero when anything loosened.
`dotnet axial check --full` runs it first.

## Track CI files

A CI workflow can skip the guardrails as easily as the TOML can. List the files that enforce policy, and review shows
their changes:

```toml
[review]
automation = [".github/workflows/**", "scripts/verify.sh"]
```

`dotnet axial init` fills this in for your CI host.

## Protected files

These are always in the lock: the TOML, the baseline, `.editorconfig`, `.globalconfig`, `Directory.Build.*` and
every `.props` and `.targets` file. Test sources are not, unless you protect them.

## Lock format

Version 2 records each allowance by file, normalized comment text and occurrence number, not by line. A version 1
lock needs one reviewed `dotnet axial policy approve` to migrate.
