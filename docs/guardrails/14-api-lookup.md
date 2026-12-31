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

The result includes the F# signature with argument names and constraints, the package and version, the example before
the remarks, and similar names sharing the member's stem. The output stops at 25 lines and keeps three sentences of
remarks; pass `--full` for all remarks, and for a note on constraints that a compiled package does not show. For a package
built by an older F# compiler it can say that a value and a function that takes unit look the same, instead of guessing.

## List a module or package

Pass a module name or package id to list its functions, grouped by name stem:

```sh
dotnet axial api Flow
dotnet axial api Axial.Network
```

A module listing stays under 8 KB: each group is one short line of full names.

## Search names and comments

Use `--find` to search member names and documentation text:

```sh
dotnet axial api --find "time limit"
```

There are at most 10 hits, best match first. Every word counts, names rank before summaries and rarer words rank
higher; related words such as `deadline` and `timeout` or `safely` and `atomic` match each other. `...Async` and
`...With` twins collapse to one line. Use `--json` on any form for the `axial.api.v1` JSON result.

## Choose the version

In a restored project, the command reads `obj/project.assets.json` and uses the versions that project references. Pass
`--project <path>` when the project is not in the current folder. Without a project, it uses the newest Axial packages
in the NuGet cache and says so.

An unknown name exits 1 and lists nearest names. A missing project or package exits 2 and says what it looked for.
`dotnet axial init --agents` adds a short lookup reminder to `AGENTS.md` between marker lines, with the functions for
time limits, racing, cleanup and stopping. It changes only its own section and is safe to repeat.
