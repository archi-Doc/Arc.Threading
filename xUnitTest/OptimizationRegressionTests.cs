// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace xUnitTest;

using System.Runtime.ExceptionServices;
using Arc.Threading;

#pragma warning disable xUnit1051 // These tests intentionally exercise default tokens and use bounded waits.

public class OptimizationRegressionTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DirectlyStartedThreadCoreIsNotTerminatedUntilItsThreadExits()
    {
        using var root = new ExecutionRoot();
        using var release = new ManualResetEventSlim();
        var core = new ThreadCore(root, _ => release.Wait(WaitLimit), ExecutionCoreOptions.DelayedStart | ExecutionCoreOptions.NoDisposeOnCompletion);
        try
        {
            core.Thread.Start(core); // Unsupported: the start must go through ExecutionSignal.Start.
            Assert.Throws<ThreadStateException>(() => core.SendSignal(ExecutionSignal.Start));
            core.SendSignal(ExecutionSignal.Start); // Not retried, because the start cannot succeed.

            core.RequestTermination();
            Assert.False(core.IsTerminated); // The delegate is still running.
            Assert.False(await core.WaitForTerminationAsync(TimeSpan.Zero));
        }
        finally
        {
            release.Set();
        }

        Assert.True(core.Thread.Join(WaitLimit));
        Assert.True(core.IsTerminated);
        core.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelingADelayDoesNotThrowInternally(bool additionalToken)
    {
        using var root = new ExecutionRoot();
        using var core = new TaskCompletionCore(root);
        using var source = new CancellationTokenSource();

        // The delays capture this flow, so exceptions thrown in their continuations are recognized on any thread.
        var flow = new AsyncLocal<bool> { Value = true };
        var coreDelay = core.TryDelay(Timeout.InfiniteTimeSpan, additionalToken ? source.Token : default);
        var delay = Task.TryDelay(Timeout.InfiniteTimeSpan, source.Token);
        var delay2 = Task.TryDelay(Timeout.Infinite, source.Token);

        var exceptions = 0;
        EventHandler<FirstChanceExceptionEventArgs> handler = (_, _) =>
        {// Other tests may throw at the same time.
            if (flow.Value)
            {
                Interlocked.Increment(ref exceptions);
            }
        };

        AppDomain.CurrentDomain.FirstChanceException += handler;
        try
        {
            source.Cancel();
            core.RequestTermination();
            Assert.False(await coreDelay.WaitAsync(WaitLimit));
            Assert.False(await delay.WaitAsync(WaitLimit));
            Assert.False(await delay2.WaitAsync(WaitLimit));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= handler;
        }

        Assert.Equal(0, exceptions);
    }

    [Fact]
    public async Task DelayOverloadsElapseAndRejectInvalidDurations()
    {
        Assert.True(await Task.TryDelay(TimeSpan.FromMilliseconds(1)));
        Assert.True(await Task.TryDelay(1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.TryDelay(TimeSpan.FromMilliseconds(-2)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.TryDelay(-2));

        using var root = new ExecutionRoot();
        using var source = new CancellationTokenSource();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => root.TryDelay(TimeSpan.MaxValue));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => root.TryDelay(TimeSpan.MaxValue, source.Token));
    }

    [Fact]
    public void RemovingChildrenAndStackEntriesInAnyOrderKeepsTheRemainingOrder()
    {
        using var root = new ExecutionRoot();
        using var group = new ExecutionGroup(root);
        using var other = new ExecutionGroup(root);
        var stack = new ExecutionStack(root);
        var cores = new List<ExecutionCore>();
        for (var i = 0; i < 6; i++)
        {
            cores.Add(stack.PushNew(group));
        }

        foreach (var index in new[] { 2, 0, 3 })
        {// Middle, first, last.
            cores[index].Dispose();
            cores.RemoveAt(index);
            Assert.Equal(cores, group.GetChildren());
            Assert.Equal(cores.Count, stack.Count);
            Assert.Same(cores[0], stack.FirstCore);
            Assert.Same(cores[^1], stack.LastCore);
        }

        // Moving and detaching change the parent only.
        cores[1].Parent = other;
        Assert.Equal(new[] { cores[0], cores[2] }, group.GetChildren());
        Assert.Same(cores[1], Assert.Single(other.GetChildren()));
        cores[1].Parent = null;
        Assert.Empty(other.GetChildren());
        Assert.Equal(3, stack.Count);
        cores[1].Dispose();
        Assert.Equal(2, stack.Count);
    }

    [Fact]
    public async Task TimedWaitersLeaveTheQueueOnTimeoutCancellationAndGrant()
    {
        var mutex = new SemaphoreLock();
        using var source = new CancellationTokenSource();
        Assert.True(mutex.TryEnter());
        var first = mutex.EnterAsync(WaitLimit);
        var timedOut = mutex.EnterAsync(TimeSpan.FromMilliseconds(20));
        var canceled = mutex.EnterAsync(WaitLimit, source.Token);
        var last = mutex.EnterAsync(WaitLimit, source.Token);
        var submillisecond = mutex.EnterAsync(TimeSpan.FromTicks(1));

        Assert.False(await timedOut.WaitAsync(WaitLimit));
        Assert.False(await submillisecond.WaitAsync(WaitLimit));
        Assert.False(first.IsCompleted);
        mutex.Exit();
        Assert.True(await first.WaitAsync(WaitLimit));
        Assert.False(canceled.IsCompleted);

        mutex.Exit();
        Assert.True(await canceled.WaitAsync(WaitLimit));
        source.Cancel(); // The third waiter already owns the lock; only the last one is still queued.
        Assert.False(await last.WaitAsync(WaitLimit));
        Assert.True(mutex.IsLocked);
        mutex.Exit();
        Assert.False(mutex.IsLocked);
    }

    [Fact]
    public async Task TimeoutsRacingWithGrantsAndCancellationPreserveExclusion()
    {
        var mutex = new SemaphoreLock();
        var owners = 0;
        var violations = 0;
        var granted = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 300; i++)
            {
                using var source = new CancellationTokenSource();
                if ((i + worker) % 3 == 0)
                {
                    source.CancelAfter(1);
                }

                if (await mutex.EnterAsync(TimeSpan.FromMilliseconds(1 + (i % 2)), source.Token))
                {
                    if (Interlocked.Increment(ref owners) != 1)
                    {
                        Interlocked.Increment(ref violations);
                    }

                    granted++; // Protected by the lock.
                    if (i % 16 == 0)
                    {
                        await Task.Delay(1);
                    }
                    else
                    {
                        await Task.Yield();
                    }

                    Interlocked.Decrement(ref owners);
                    mutex.Exit();
                }
            }
        }))).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(0, violations);
        Assert.True(granted > 0);
        Assert.False(mutex.IsLocked);
        Assert.True(await mutex.EnterAsync(WaitLimit)); // No stranded waiter owns the lock.
        mutex.Exit();

        // Sources reused by the pool must not be canceled by the timer of an earlier wait.
        var rented = Enumerable.Range(0, 32).Select(_ => CancellationTokenPool.Rent()).ToArray();
        await Task.Delay(20);
        Assert.All(rented, x => Assert.False(x.IsCancellationRequested));
        foreach (var x in rented)
        {
            CancellationTokenPool.Return(x);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionTaskReadsRacingWithCompletionShareOneTask(bool useGroup)
    {
        using var root = new ExecutionRoot();
        var stack = new ExecutionStack(root);
        for (var i = 0; i < 500; i++)
        {
            using ExecutionCore core = useGroup ? stack.PushNew(root) : new TaskCompletionCore(root);
            Func<Task> read = core is TaskCompletionGroup group ? () => group.CompletionTask : () => ((TaskCompletionCore)core).CompletionTask;
            Action complete = core is TaskCompletionGroup group2 ? group2.SetCompleted : ((TaskCompletionCore)core).SetCompleted;

            Task? first = null;
            Task? second = null;
            using var barrier = new Barrier(3);
            await Task.WhenAll(
                RunAligned(barrier, () => first = read()),
                RunAligned(barrier, () => second = read()),
                RunAligned(barrier, complete)).WaitAsync(WaitLimit);
            Assert.Same(first, second);
            Assert.Same(first, read());
            await first!.WaitAsync(WaitLimit);
        }

        static Task RunAligned(Barrier barrier, Action action)
            => Task.Factory.StartNew(
                () =>
                {
                    barrier.SignalAndWait();
                    action();
                },
                TaskCreationOptions.LongRunning);
    }

    [Fact]
    public async Task TaskJobsCompletedBeforeTheirTaskIsReadExposeACompletedTask()
    {
        using var root = new ExecutionRoot();
        using var worker = new ReusableJobWorker<ReusableTaskJob>(root);
        var job = worker.Rent();
        worker.Add(job);
        Assert.True(await worker.WaitForCompletionAsync(WaitLimit));
        Assert.Equal(ReusableJobState.Completed, job.State);
        var completed = job.Task;
        Assert.True(completed.IsCompletedSuccessfully);
        Assert.Same(completed, job.Task);
        Assert.True(job.WaitAsync().IsCompletedSuccessfully);
        Assert.True(job.WaitAsync(TimeSpan.Zero).IsCompletedSuccessfully);
        worker.Return(job);
        Assert.Throws<InvalidOperationException>(() => { _ = job.Task; });
        Assert.Throws<InvalidOperationException>(() => { _ = job.WaitAsync(); });

        // The next rental does not inherit the completion.
        var reused = worker.Rent();
        Assert.Same(job, reused);
        var pending = reused.Task;
        Assert.False(pending.IsCompleted);
        Assert.Same(pending, reused.Task);
        worker.Add(reused);
        await pending.WaitAsync(WaitLimit);
        Assert.Same(pending, reused.Task);
        worker.Return(reused);

        // An aborted job also releases a waiter that reads the task afterward.
        var aborted = worker.Rent();
        worker.Dispose();
        worker.Add(aborted);
        Assert.Equal(ReusableJobState.Aborted, aborted.State);
        Assert.True(aborted.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StartBroadcastsDuringConstructionStartEachCoreOnce()
    {
        using var root = new ExecutionRoot();
        using var group = new ExecutionGroup(root);
        var stop = false;
        var broadcaster = Task.Factory.StartNew(
            () =>
            {
                while (!Volatile.Read(ref stop))
                {
                    group.SendSignal(ExecutionSignal.Start);
                }
            },
            TaskCreationOptions.LongRunning);

        const int Count = 200;
        var threadRuns = new int[Count];
        var taskRuns = new int[Count];
        var pending = new List<ExecutionCore>();
        try
        {
            for (var i = 0; i < Count; i++)
            {
                var index = i;
                pending.Add(new ThreadCore(group, _ => Interlocked.Increment(ref threadRuns[index]), ExecutionCoreOptions.NoDisposeOnCompletion));
                pending.Add(new TaskCore(
                    group,
                    _ =>
                    {
                        Interlocked.Increment(ref taskRuns[index]);
                        return Task.CompletedTask;
                    },
                    ExecutionCoreOptions.NoDisposeOnCompletion));
                if (pending.Count >= 20)
                {
                    await Drain();
                }
            }

            await Drain();
        }
        finally
        {
            Volatile.Write(ref stop, true);
        }

        await broadcaster.WaitAsync(WaitLimit);
        Assert.All(threadRuns, x => Assert.Equal(1, x));
        Assert.All(taskRuns, x => Assert.Equal(1, x));

        async Task Drain()
        {
            foreach (var x in pending)
            {
                Assert.True(await x.WaitForTerminationAsync(WaitLimit));
                x.Dispose();
            }

            pending.Clear();
        }
    }

    [Fact]
    public async Task CompletionWaitEndsWhenTheWorkerIsDisposedWithAJobActive()
    {
        using var root = new ExecutionRoot();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var worker = new ReusableJobWorker<ReusableTaskJob>(root, (_, _) =>
        {
            started.Set();
            release.Wait(WaitLimit);
        });
        var job = worker.Rent();
        try
        {
            worker.Add(job);
            Assert.True(started.Wait(WaitLimit));
            var wait = worker.WaitForCompletionAsync();
            Assert.False(wait.IsCompleted);
            worker.Dispose();
            Assert.False(await wait.WaitAsync(WaitLimit));

            // The disposed worker still accepts and aborts jobs.
            var late = worker.Rent();
            worker.Add(late);
            await late.WaitAsync(WaitLimit);
            Assert.Equal(ReusableJobState.Aborted, late.State);
        }
        finally
        {
            release.Set();
        }

        await job.WaitAsync(WaitLimit);
        Assert.Equal(ReusableJobState.Completed, job.State);
        await worker.Task.WaitAsync(WaitLimit);
    }
}
