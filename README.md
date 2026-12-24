# Arc.Threading

![NuGet](https://img.shields.io/nuget/v/Arc.Threading) ![Build and Test](https://github.com/archi-Doc/Arc.Threading/workflows/Build%20and%20Test/badge.svg)

Arc.Threading is a .NET library that gives background work a clear lifetime. Threads, tasks, and groups form a tree, so you can stop and wait for one operation, a group, or the whole application in the same way. It also provides a job worker that reuses job objects, a lock that works across `await`, and other small primitives with few allocations.

- [Overview](#overview)
- [Quick start](#quick-start)
- [Features](#features): [Execution tree](#execution-tree) · [Execution stack](#execution-stack) · [Reusable jobs](#reusable-jobs) · [Locks](#locks) · [Pulse event](#pulse-event) · [Other utilities](#other-utilities)
- [Important notes](#important-notes)
- [Other information](#other-information): [Performance](#performance) · [Upgrading](#upgrading) · [NativeAOT](#nativeaot) · [Build and test](#build-and-test) · [License](#license)

## Overview

| To do this | Use |
| --- | --- |
| Create the tree that owns all work, usually one per application | `ExecutionRoot` |
| Run an asynchronous loop or a long operation | `TaskCore`, or derive from `TaskCore<TSelf>` |
| Run blocking work on its own thread | `ThreadCore` |
| Stop, wait for, or signal several executions together | `ExecutionGroup` |
| Represent an operation that other code marks as completed | `TaskCompletionCore` |
| Find and cancel the most recent of nested operations | `ExecutionStack` |
| Process many small jobs with few allocations | `ReusableJobWorker<TJob>` |
| Hold an exclusive lock across `await` | `SemaphoreLock` |
| Wake one processing loop | `AsyncPulseEvent` |
| Combine a burst of requests into one delayed run | `DelayedTaskExecutor` |
| Skip a request while the previous one is running | `SingleTask` |
| Share one running operation among callers | `UniqueWork` |
| Sleep for microseconds | `MicroSleep` |

- **Requirements**: .NET 11. All types are in the `Arc.Threading` namespace.
- **Reference**: every public member has XML documentation with its exact behavior, exceptions, and examples.

## Quick start

```sh
dotnet add package Arc.Threading
```

Create a root, attach work to it, and stop it. The samples in this document assume implicit usings.

```csharp
using Arc.Threading;

using var root = new ExecutionRoot();

_ = new TaskCore(root, async core => // Starts immediately.
{
    while (await core.TryDelay(100)) // false once termination is requested.
    {
        Console.WriteLine("Working");
    }
});

await Task.Delay(500);
root.RequestTermination(); // 1. Ask all work under the root to stop.
await root.WaitForTerminationAsync(); // 2. Wait until it has exited.
```

There are three rules to remember:

1. **Termination is cooperative.** Work must check `core.CanContinue`, use `core.TryDelay()`, or pass `core.CancellationToken` to the methods it calls.
2. **Request, wait, then dispose.** `RequestTermination()` and `Dispose()` do not wait for running work.
3. **Handle exceptions inside the work.** The tree does not report them.

A console application that runs until Ctrl+C:

```csharp
using Arc.Threading;

using var root = new ExecutionRoot();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Do not kill the process; let the work finish.
    root.RequestTermination();
};

_ = new TaskCore(root, async core =>
{
    while (await core.TryDelay(1_000))
    {
        Console.WriteLine("Working");
    }
});

await root.WaitForTerminationAsync(); // Returns when all work under the root has exited.
```

## Features

### Execution tree

Every execution is attached to a parent in its constructor. The parent is an `ExecutionRoot` or an `ExecutionGroup`.

| Type | Description |
| --- | --- |
| `ExecutionCore` | The base class: a `CancellationTokenSource` with a parent, a name, and an ID. It has no work of its own. |
| `ExecutionGroup` | A container of executions. |
| `ExecutionRoot` | The top group. It contains `BaseGroup` and `IndependentGroup`. |
| `TaskCore` | Runs a `Func<TaskCore, Task>` on a dedicated long-running task (a background thread). |
| `TaskCore<TSelf>` | The same, but the delegate receives your derived class. |
| `ThreadCore` | Runs an `Action<ThreadCore>` on a dedicated foreground thread, which keeps the process alive. |
| `TaskCompletionCore` | Has a `CompletionTask` that completes when `SetCompleted()` is called. |
| `TaskCompletionGroup` | The same for a group. It always belongs to an [execution stack](#execution-stack). |

#### Common members

| Member | Description |
| --- | --- |
| `RequestTermination(options)` | Cancels this execution and its descendants, and returns immediately. |
| `WaitForTerminationAsync(timeout, options, ct)` | Waits for the work to exit. Returns `false` on timeout or cancellation. It does not request termination. |
| `CanContinue` | `false` once termination is requested. |
| `CancellationToken` | Canceled when termination is requested. |
| `TryDelay(delay, ct)` | Returns `true` after the delay, or `false` as soon as termination is requested or `ct` is canceled. |
| `IsTerminated` | Thread and task cores: the delegate has exited or will never run. Others: termination was requested. |
| `SendSignal(signal)` | Sends `ExecutionSignal.Start`, or a notification for your own handler. |
| `Parent`, `Name`, `Id`, `IsIndependent` | The position in the tree, a display name, a process-wide unique number, and the independence setting. |
| `Dispose()` | Requests termination and removes the execution from the tree, without waiting. |

`token.AsExecutionCore()` and `token.AsExecution<T>()` return the execution that a `CancellationToken` belongs to, or `null`. They let a method that receives only a token reach the current execution.

#### Start

Thread and task cores start in their constructor. `ExecutionCoreOptions` changes this:

| Option | Description |
| --- | --- |
| `None` | Start immediately, and dispose the core when its delegate exits. |
| `DelayedStart` | Start when `SendSignal(ExecutionSignal.Start)` is called on the core or on a group that contains it. |
| `NoDisposeOnCompletion` | Never dispose the core automatically. |

A derived class whose delegate uses its own fields must start *after* the fields are set:

```csharp
_ = new CounterCore(root, intervalMilliseconds: 100);

sealed class CounterCore : TaskCore<CounterCore>
{
    private readonly int intervalMilliseconds;

    public CounterCore(ExecutionGroup parent, int intervalMilliseconds)
        : base(parent, Process, ExecutionCoreOptions.None, delayStart: true)
    {
        this.intervalMilliseconds = intervalMilliseconds;
        this.SendSignal(ExecutionSignal.Start); // The fields are ready.
    }

    private static async Task Process(CounterCore core)
    {
        while (await core.TryDelay(core.intervalMilliseconds))
        {
            Console.WriteLine("Tick");
        }
    }
}
```

- A core starts at most once. If it is canceled before it starts, its delegate never runs.
- To change thread settings, create a `ThreadCore` with `DelayedStart`, set `core.Thread.IsBackground` or `core.Thread.Name`, and then send `Start`.
- Only `Start` has a built-in effect. `ExecutionSignal.Cancel` and `Terminate` are notifications for your own code: override `OnSignalReceived()`, or pass an `ExecutionSignalHandler` to the constructor. Groups forward every signal to all children, but a handler on a group replaces the forwarding.

#### Groups

```csharp
using var downloads = new ExecutionGroup(root, name: "Downloads");
_ = new TaskCore(downloads, core => core.TryDelay(Timeout.Infinite));
_ = new TaskCore(downloads, core => core.TryDelay(Timeout.Infinite));

downloads.RequestTermination(); // Stops only this group.
await downloads.WaitForTerminationAsync();
```

- `GetOrAddGroup(isIndependent, name)` returns the child group with that name, or creates it.
- `AddChild(core)` or `core.Parent = group` moves an execution within the same root. `core.Parent = null` detaches it: it keeps running, but ancestors no longer stop it or wait for it.
- `GetChildren()`, `FindChild(id)`, and `ChildCount` inspect the direct children.
- A terminated group cannot be reused, because work attached to it is terminated immediately. Dispose it and create a new one.

#### Independent executions

Set `IsIndependent` for work that must outlive its siblings. Requests and waits on an ancestor skip it and its subtree, unless you specify `TerminationOptions.IncludeIndependent`.

`ExecutionRoot` has two independent groups:

| Group | Purpose | `root.RequestTermination()` | `root.WaitForTerminationAsync()` |
| --- | --- | --- | --- |
| `BaseGroup` | Services that other work needs until the end, such as a logger | Skipped | Canceled and waited for |
| `IndependentGroup` | Units with their own lifetime. `GetOrAddUnitGroup(name)` creates a group in it. | Skipped | Skipped |

To stop everything, including independent work:

```csharp
root.RequestTermination(TerminationOptions.IncludeIndependent);
var terminated = await root.WaitForTerminationAsync(TimeSpan.FromSeconds(5), TerminationOptions.IncludeIndependent);
root.Dispose();
```

#### Dispose

- Thread and task cores dispose themselves when their delegates exit. Dispose groups and completion cores yourself.
- Disposing a group cancels and detaches its descendants. Independent children are detached **without** being canceled.
- Disposing the root cancels the whole tree, including all independent descendants.
- Attaching an execution to a disposed parent throws `ObjectDisposedException`.

### Execution stack

`ExecutionStack` keeps executions of one root in the order they were pushed. Use it for nested operations when you need the most recent one.

```csharp
var stack = new ExecutionStack(root);
using (var operation = stack.PushNew(root)) // A TaskCompletionGroup under the root.
{
    stack.LastCore?.RequestTermination(); // Cancel the most recent operation, for example on Ctrl+C.
    Console.WriteLine(operation.CanContinue); // False
}

Console.WriteLine(stack.IsEmpty); // True: disposal removes the operation.
```

- `TryPush(core)` pushes an existing execution. It returns `false` if the execution is on another stack or has been disposed.
- `FirstCore`, `LastCore`, `Find(id)`, `Count`, and `IsEmpty` inspect the stack.
- There is no pop method. An execution leaves the stack when it, or a group that contains it, is disposed.

### Reusable jobs

`ReusableJobWorker<TJob>` is a `TaskCore` that processes queued jobs and reuses the job objects.

```csharp
using var worker = new SquareWorker(root);

var job = worker.Rent();
job.Input = 3;
worker.Add(job);
await job.WaitAsync();
if (job.State == ReusableJobState.Completed) // Aborted if it failed or the worker stopped.
{
    Console.WriteLine(job.Output); // 9
}

worker.Return(job); // Do not use the job after this.

public record class SquareJob : ReusableTaskJob
{
    public int Input { get; set; }

    public int Output { get; set; }
}

public class SquareWorker(ExecutionGroup parent) : ReusableJobWorker<SquareJob>(parent)
{
    protected override async Task ProcessJobAsync(SquareJob job, CancellationToken cancellationToken)
    {
        await Task.Delay(10, cancellationToken);
        job.Output = job.Input * job.Input;
    }
}
```

For synchronous processing, pass a delegate instead of deriving a class: `new ReusableJobWorker<SquareJob>(root, (_, job) => job.Output = job.Input * job.Input)`.

Choose the base class of the job by how callers wait:

| Job type | Wait |
| --- | --- |
| `ReusableTaskJob` (recommended) | `await job.WaitAsync(...)` or `await job.Task` |
| `ReusableBlockingJob` | `job.Wait(...)` blocks the thread |
| `ReusableJob` | None |

| Worker member | Description |
| --- | --- |
| Constructor | `(parent, processJob = null, poolCapacity = 32, options = None)`. `poolCapacity` limits the idle jobs kept for reuse, not the queue. |
| `Rent(options)` | Returns a job in the `Initial` state. With `ReusableJobOptions.ReturnToPoolOnCompletion`, the worker returns the job by itself (fire-and-forget). |
| `Add(job)` | Queues an `Initial` job. A stopped worker aborts it. |
| `Return(job)` | Returns a finished job to the pool. |
| `WaitForCompletionAsync(timeout, ct)` | Waits until no job is pending or running. |
| `MaxConcurrentTasks` | The number of jobs processed at the same time. The default is 1. |
| `IsIdle`, `PendingJobCount` | Whether all jobs have finished, and the number of queued jobs. |
| `ProcessJobAsync(job, ct)` | Override it to process a job. It is not called if a delegate was passed to the constructor. |
| `OnJobFinished(job)` | Override it to handle finished jobs in one place. It runs before the waits of the job end. |
| `OnTerminated()` | Override it to clean up when the worker stops. |

- **States**: `Initial` → `Pending` → `Running` → `Completed` or `Aborted` → `Pooled`.
- **Failure**: an exception in the processing code or `OnJobFinished()` aborts that job only, and is not reported anywhere else.
- **Stop**: when the worker is terminated, running jobs finish with a canceled token, and pending jobs are aborted. To finish pending jobs first:

  ```csharp
  await worker.WaitForCompletionAsync();
  worker.RequestTermination();
  await worker.WaitForTerminationAsync();
  ```

- **Context**: jobs run under the `ExecutionContext` captured when the worker was created. `AsyncLocal` values of the caller of `Add()` are not visible.

### Locks

`SemaphoreLock` is an exclusive lock for synchronous and asynchronous code. It can be held across `await`.

```csharp
var mutex = new SemaphoreLock();
using (mutex.EnterScope())
{
    Console.WriteLine("Synchronous");
}

using (await mutex.EnterScopeAsync())
{
    await Task.Delay(10);
}

if (await mutex.EnterAsync(TimeSpan.FromSeconds(1), root.CancellationToken))
{
    try
    {
        await Task.Delay(10);
    }
    finally
    {
        mutex.Exit();
    }
}
```

| Member | Description |
| --- | --- |
| `EnterScope()`, `EnterScopeAsync()` | Waits for the lock and returns a `LockScope` that releases it. |
| `Enter()`, `EnterAsync()` | Waits for the lock. Always returns `true`. |
| `EnterAsync(timeout, ct)` | Returns `false` on timeout or cancellation. Overloads take only one of the two. |
| `TryEnter()` | Acquires the lock only if it is free. |
| `Exit()` | Releases the lock. Throws `SynchronizationLockException` if it is not held. |
| `IsLocked` | Whether any caller holds the lock. |

Related types: `ILockable` and `IAsyncLockable` are the lock interfaces. `MonitorLock` is a reentrant lock for synchronous code only. `ILockProvider` exposes a `System.Threading.Lock` through `LockObject`.

### Pulse event

`AsyncPulseEvent` wakes one waiting loop. Pulses that arrive while nobody is waiting are kept as **one** pulse, so process everything that is available after each wait.

```csharp
var queue = new System.Collections.Concurrent.ConcurrentQueue<int>();
var pulse = new AsyncPulseEvent();
_ = new TaskCore(root, async core =>
{
    while (await pulse.WaitAsync(core.CancellationToken)) // false when canceled.
    {
        while (queue.TryDequeue(out var item))
        {
            Console.WriteLine(item);
        }
    }
});

queue.Enqueue(1); // Write the data first,
pulse.Pulse(); // and then wake the loop.
```

- `Pulse()` can be called from any thread and never blocks.
- `WaitAsync(timeout, ct)` returns `false` on timeout or cancellation. A zero timeout only checks for a kept pulse.
- Only one wait can be in progress. A second one throws `InvalidOperationException`.
- `new AsyncPulseEvent(retainPulseIfNoWaiter: false)` drops pulses that arrive while nobody is waiting.

### Other utilities

```csharp
// Combine a burst of requests into one delayed run.
var saver = new DelayedTaskExecutor(
    async cancellationToken => await Console.Out.WriteLineAsync("Saved"),
    TimeSpan.FromMilliseconds(100),
    root.CancellationToken);
saver.Request();
saver.Request(); // Combined with the first request.

// Run on the thread pool, or skip if the previous run is still in progress.
var single = new SingleTask();
if (single.TryRun(async () => await Task.Delay(10)) is { } started)
{
    await started;
}

// Callers that overlap share one run.
var refresh = new UniqueWork(async () => await Task.Delay(10));
await Task.WhenAll(refresh.Run(), refresh.Run());

// Returns false on cancellation instead of throwing.
bool elapsed = await Task.TryDelay(10, root.CancellationToken);

// Block the thread for 0.5 ms.
using var sleeper = new MicroSleep();
sleeper.Sleep(microseconds: 500);
```

| Type | Description |
| --- | --- |
| `DelayedTaskExecutor` | The delay starts at the first request, and later requests do not extend it. Requests during a run schedule one more run. Runs never overlap. Exceptions in the action are not reported. |
| `SingleTask` | `TryRun(work)` returns the task of the run, or `null` if another run is in progress. |
| `UniqueWork` | `Run()` starts the work given to the constructor, or joins the run in progress. The result is not cached. |
| `MicroSleep` | Uses `nanosleep` on Unix and a high-resolution timer on Windows. It is not thread-safe. The precision depends on the OS. |
| `CancellationTokenPool` | `Rent()` and `Return(source)` reuse `CancellationTokenSource` instances. |
| `ExecutionId` | `Get()` returns a number that identifies the current asynchronous flow, for example for logs. |
| `EstimateSize` | `Struct<T>()`, `Class<T>()`, and `Constructor(factory)` measure sizes in bytes for diagnostics. |
| `AbortOrComplete`, `PanicException` | A result enum and an exception type for applications. The library does not use them. |

## Important notes

### Results, timeouts, and cancellation

- `TryDelay()`, `WaitForTerminationAsync()`, `WaitForCompletionAsync()`, `AsyncPulseEvent.WaitAsync()`, and `SemaphoreLock.EnterAsync()` return `false` on timeout or cancellation. They **do not throw**, so check the result.
- Job waits are different. `ReusableTaskJob.WaitAsync()` throws `TimeoutException` or `OperationCanceledException`. `ReusableBlockingJob.Wait()` returns `false` on timeout and throws `OperationCanceledException` on cancellation.
- Canceling a wait never cancels the work itself.
- For timeouts, `Timeout.InfiniteTimeSpan` (or -1 ms) means no limit, and zero means check once. Other negative values throw `ArgumentOutOfRangeException`.

### Execution lifetime

- `WaitForTerminationAsync()` does not stop anything, except `BaseGroup` when called on the root. Call `RequestTermination()` first.
- Waiting for a group covers only the work that is still in the tree. Work that was disposed or detached while running is not waited for.
- The wait returns `true` even if the work failed. Await `TaskCore.Task` to observe an exception.
- Do not await the termination of an execution from its own delegate, because it would wait for itself.
- `Cancel()` and `CancelAfter()`, inherited from `CancellationTokenSource`, cancel only that execution and not its descendants. Use `RequestTermination()`.
- An `ExecutionCore` or `TaskCompletionCore` attached to a group keeps `WaitForTerminationAsync()` waiting until it is terminated or disposed. `SetCompleted()` does not terminate it, and termination does not complete its `CompletionTask`.
- Work attached to a terminated parent is terminated immediately and never runs. Library types are then disposed in their constructor, but derived types are not, so dispose them yourself. The same applies to a `DelayedStart` core that never receives `Start`.

### Exceptions

- An `OperationCanceledException` that escapes a thread or task core after termination was requested is a normal exit.
- Any other exception faults `TaskCore.Task` without further notice, or **terminates the process** in a `ThreadCore`.
- Do not pass an `async` lambda to `ThreadCore` or to the job delegate of a worker. Both take delegates that return `void`, so the work would be treated as finished at its first `await`.

### Jobs

- Check `job.State` after a wait. The wait also ends when the job is aborted.
- Return a job only once, only to the worker that rented it, and only after all waits for it have finished. Do not poll `State` instead of waiting, because the worker may still be using the job.
- A job keeps your property values when it is reused, so set all of them after `Rent()`.
- With `ReturnToPoolOnCompletion`, do not wait for, read, or return the job after `Add()`.
- `WaitForCompletionAsync()` returns `true` even if some jobs were aborted.
- With `MaxConcurrentTasks` above 1, the processing code and `OnJobFinished()` must be thread-safe, and jobs may finish in any order. Set it before adding jobs.
- Jobs are compared by reference. The compiler still generates `GetHashCode()` from the properties of a derived record, so add `public override int GetHashCode() => base.GetHashCode();` if you use jobs as dictionary keys.

### Locks and other types

- `SemaphoreLock` is not reentrant: acquiring it again while holding it waits forever. It does not check who releases it, so call `Exit()` exactly once for each successful acquisition.
- Keep a `SemaphoreLock` private, because it uses itself as an internal monitor. Do not copy a `LockScope`.
- Write `using (await mutex.EnterScopeAsync())`. Without `await`, the code compiles but does not release the lock.
- A `MonitorLock` belongs to a thread, so never hold it across `await`.
- Return a source to `CancellationTokenPool` once, after you have finished with its token.
- Call `ExecutionId.Get()` at the start of the logical operation. An ID first assigned inside an `async` method is not visible to its caller.

## Other information

### Performance

- Each running `TaskCore`, `ThreadCore`, or worker occupies one thread. For many short operations, use one worker instead of one core per operation.
- `WaitForTerminationAsync()` checks the state about every 10 ms. Other waits are event-driven.
- These paths do not allocate: an uncontended `SemaphoreLock`, a wait that consumes a kept pulse, a wait for work that has already terminated, and `TryDelay()` after termination. A steady stream of jobs reuses the job objects and the internal state.

### Upgrading

Several public members were renamed in earlier versions. See [Arc.Threading Name Changes](https://github.com/archi-Doc/Arc.Threading/blob/main/doc/Arc.Threading%20Name%20Changes.md). These behavior changes may also affect older code:

- Disposing `ExecutionRoot` terminates the whole tree, including `BaseGroup` and `IndependentGroup`.
- Disposing a group also terminates work that is attached to its subtree during the disposal.
- A core that is canceled before it starts is disposed when it receives `Start`.
- An `OperationCanceledException` after a termination request no longer faults `TaskCore.Task` or crashes a `ThreadCore`.
- `ThreadCore` uses a foreground thread.
- A group forwards a signal to every child even if one throws, and rethrows the exception afterwards.
- `Id` comes from a process-wide counter instead of a random number, and is reset to 0 on disposal.
- Jobs run under the `ExecutionContext` of the code that created the worker, not of the caller of `Add()`.
- Jobs are compared by reference, and a `with` copy starts in the `Initial` state.
- `CancellationTokenPool.Return()` disposes linked and derived sources instead of pooling them.

### NativeAOT

The library is compatible with trimming and NativeAOT (`IsAotCompatible`). CI publishes and runs `NativeAotSmokeTest` on Windows x64 and Linux x64. To run it locally, install the [prerequisites](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/#prerequisites), and replace `win-x64` with your runtime identifier:

```sh
dotnet publish NativeAotSmokeTest/NativeAotSmokeTest.csproj -c Release -r win-x64 -o artifacts/nativeaot/win-x64
./artifacts/nativeaot/win-x64/NativeAotSmokeTest
```

### Build and test

```sh
dotnet build Arc.Threading.slnx -c Release
dotnet test --project xUnitTest/xUnitTest.csproj -c Release
```

`--project` is required because `global.json` selects Microsoft.Testing.Platform. To measure code coverage, add:

```sh
--coverage --coverage-output-format cobertura --coverage-output coverage.cobertura.xml --results-directory artifacts/coverage
```

To run the allocation benchmarks:

```sh
dotnet run --project Benchmark/Benchmark.csproj -c Release -- --filter '*HotPathBenchmark*'
```

### License

[MIT](https://github.com/archi-Doc/Arc.Threading/blob/main/LICENSE)
