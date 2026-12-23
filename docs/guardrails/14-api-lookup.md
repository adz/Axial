---
title: Look up the API
linkTitle: Look up the API
description: Read the installed Axial packages' signatures, docs, and examples from the command line.
---

# Look up the API

`dotnet axial api` reads the XML documentation and compiled metadata of the Axial packages your project restored. It
prints signatures, summaries, remarks, examples, and package versions, and it works offline. It never executes code from
the packages.

## Look up one member

Pass a member name:

```sh
dotnet axial api Flow.timeout
```

The result includes the F# signature with argument names and constraints, the package and version, the member's
documentation, and similar names in the same module. A long output stops at about 40 lines.

## List a module or package

Pass a module name or package id to list its functions, one line each:

```sh
dotnet axial api Flow
dotnet axial api Axial.Network
```

Each line has the full name, signature, and the first sentence of its documentation.

## Search names and comments

Use `--find` to search member names and documentation text:

```sh
dotnet axial api --find "time limit"
```

There are at most 10 hits, best match first. Use `--json` on any form for the `axial.api.v1` JSON result.

## Choose the version

In a restored project, the command reads `obj/project.assets.json` and uses the versions that project references. Pass
`--project <path>` when the project is not in the current folder. Without a project, it uses the newest Axial packages
in the NuGet cache and says so.

An unknown name exits 1 and lists nearest names. A missing project or package exits 2 and says what it looked for.
`dotnet axial init --agents` adds a short lookup reminder to `AGENTS.md` between marker lines; it changes only its own
section and is safe to repeat.
