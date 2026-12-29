---
title: File locks
description: "Contenders for one lock file succeed, fail, die, or are interrupted while they wait for it or hold it."
---

# File locks

Thirty contenders take the same [lock file](/filesystem/files.html) on disk. A random third are interrupted, some while
they wait, some while they open the file, and some while they hold the lock.

Run it with `dotnet run --project examples/Axial.TortureTest -- file-locks 100`.

## What it does

- Each contender runs its work with `Files.exclusively`, counts itself in, sleeps briefly, and counts itself out with
  `Flow.ensuring`. The work succeeds, fails, or dies, at random.
- The folder of the lock file is missing at first, so the first contenders create it at the same time.
- After all contenders have settled, one more takes the lock without waiting.

This scenario runs on .NET only, because `Files` does not exist on JavaScript.

{{< snippet id="torture-file-locks" mode="no-check" reason="Compiled and run as part of examples/Axial.TortureTest, which also defines the Round and Check helpers it uses" >}}

## What each check proves

| Check | Guarantee |
| --- | --- |
| No two contenders were inside at once | The lock excludes every other holder under contention, also while its folder is being created. |
| Everyone who entered left | A contender leaves the work by success, failure, defect, or interruption, and its cleanup runs. |
| Every contender that was not interrupted got its turn | A held lock is waited for, and is not reported as a failure while there is patience left. |
| The lock is free once all have settled | Every outcome releases the lock, also an interruption while the file is being opened. |
| The lock file remains | No holder deletes the file, which would let a second holder in. |
