---
title: Concurrency and State
description: Fibers, atomic references, coordination primitives, scheduling, STM, and streams.
---

# Concurrency and State

Structured concurrency with fibers, shared state with Ref and STM, coordination with Deferred and Semaphore, retry and repeat with Schedule, and incremental data with FlowStream.

- [Guarantees](guarantees.html): what Axial promises about finished work, interruption, defects, and shutdown.
- [`and!` in `flow { }`](/the-flow-type/combining-flows.html#independent-steps-with-and): run independent steps at the
  same time and stop at the first failure. The shortest way to do two things at once.
- [Fibers](fibers.html): structured child fibers, fork/join, and interruption.
- [Supervision](supervision.html): restart policies for failing workers.
- [Ref](ref.html): atomic single-variable updates.
- [Deferred and Semaphore](deferred-semaphore.html): coordination primitives.
- [STM](stm.html): multi-variable atomic transactions.
- [Queue](queue.html) and [Hub](hub.html): value handoff between fibers.
- [SubscriptionRef](subscription-ref.html): current state consumers can join late.
- [Cache and memoize](cache.html): single-flight lookups.
- [Scheduling and retries](/scheduling-and-retries/): `Schedule` with `Flow.retry` and `Flow.repeat`.
- [Streams](/streams/): incremental `FlowStream` data.

Cancellation follows the same tree: interrupting a flow interrupts its child fibers, closes their scopes and waits
for their cleanup. A .NET call inside a flow gets the runtime's token through `ColdTask` or `Flow.cancellationToken`
([Async and Task interop](/the-flow-type/task-async-interop.html)). Timeouts, retries and sleeps read the runtime
clock, so `Flow.runTest` replaces it with a test clock that moves only when the test advances it
([Runtime services](/services/platform-services/index.html)).

The [torture tests](torture-tests/index.html) run every construct in this section under interruption, failure, and
shutdown, and check every guarantee it makes.
