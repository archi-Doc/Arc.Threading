// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace xUnitTest;

using System.Diagnostics;
using Arc.Threading;

#pragma warning disable xUnit1051 // These tests intentionally exercise default tokens and use bounded waits.

/// <summary>
/// Races between two threads that start every round together. The rounds are limited by time, so the tests also stay short on slow machines.
/// </summary>
public class RaceRegressionTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)] // Dispose() while another thread terminates the execution.
    [InlineData(true)] // Two terminations of a plain ExecutionCore, which is disposed by the first one to finish.
    public void DisposalRacingWithTerminationDoesNotLoseCancellationCallbacks(bool plainCore)
    {
        using var root = new ExecutionRoot();
        ExecutionCore core = root;
        using var rival = new Rival(() => core.RequestTermination());
        var lost = 0;
        foreach (var round in Rounds(500))
        {
            var calls = 0;
            core = plainCore ? new ExecutionCore(root) : new TaskCompletionCore(root);
            core.CancellationToken.UnsafeRegister(_ => Interlocked.Increment(ref calls), null);
            rival.Start();
            Thread.SpinWait(round % 12);
            if (plainCore)
            {
                core.RequestTermination();
            }
            else
            {
                core.Dispose();
            }

            rival.Join();
            Assert.True(core.IsDisposed);
            if (calls != 1)
            {// A waiter registered on this token would never be released.
                lost++;
            }
        }

        Assert.Equal(0, lost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminationRacingWithTheStartRunsOrAbandonsTheExecution(bool useThread)
    {
        using var root = new ExecutionRoot();
        ExecutionCore core = root;
        using var rival = new Rival(() => core.RequestTermination());
        foreach (var round in Rounds(500))
        {
            var runs = 0;
            if (useThread)
            {
                core = new ThreadCore(root, _ => Interlocked.Increment(ref runs), ExecutionCoreOptions.DelayedStart);
            }
            else
            {
                core = new TaskCore(root, _ => Task.FromResult(Interlocked.Increment(ref runs)), ExecutionCoreOptions.DelayedStart);
            }

            rival.Start();
            Thread.SpinWait(round % 16);
            core.SendSignal(ExecutionSignal.Start);
            rival.Join();

            bool started;
            if (core is ThreadCore { Thread: var thread })
            {
                started = thread.ThreadState != System.Threading.ThreadState.Unstarted;
                Assert.True(!started || thread.Join(WaitLimit));
            }
            else
            {
                var task = ((TaskCore)core).Task;
                started = task.Status != TaskStatus.Created;
                await (started ? task.WaitAsync(WaitLimit) : Task.CompletedTask);
            }

            Assert.Equal(started ? 1 : 0, runs);
            Assert.True(core.IsTerminated);
            Assert.True(core.IsDisposed); // Disposed when the delegate exits, or by the start that abandons it.
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PulsesThatAreCoalescedOrDroppedStillPublishEarlierWrites(bool retainPulse)
    {
        var pulse = new AsyncPulseEvent(retainPulse);
        var lines = new ContendedLines();
        var current = 0;
        var data = 0;
        using var rival = new Rival(() =>
        {
            lines.Write(current);
            Volatile.Write(ref data, current);
            pulse.Pulse();
        });

        var lost = 0;
        foreach (var round in Rounds(300))
        {
            lines.Write(0);
            if (retainPulse)
            {// The pulse of the rival may be coalesced into this one.
                pulse.Pulse();
            }

            current = round;
            rival.Start();
            Thread.SpinWait(round % 16);
            var wait = pulse.WaitAsync();
            var observed = Volatile.Read(ref data);
            rival.Join();
            if (retainPulse)
            {
                Assert.True(wait.IsCompleted);
                wait = pulse.WaitAsync();
            }

            if (!wait.IsCompleted)
            {// The pulse of the rival was coalesced or dropped, so its data must have been visible to the consumer.
                if (observed != round)
                {
                    lost++;
                }

                pulse.Pulse();
            }

            Assert.True(wait.IsCompleted);
        }

        Assert.Equal(0, lost);
    }

    [Fact]
    public void RequestsCoalescedIntoAPendingRunAreCoveredByThatRun()
    {
        var lines = new ContendedLines();
        var data = 0;
        var observed = 0;
        var executor = new DelayedTaskExecutor(
            _ =>
            {
                Volatile.Write(ref observed, Volatile.Read(ref data));
                lines.Write(0);
                return Task.CompletedTask;
            },
            TimeSpan.Zero);

        foreach (var round in Rounds(1000))
        {
            executor.Request();
            Thread.SpinWait(round % 200);
            lines.Write(round);
            Volatile.Write(ref data, round);
            executor.Request(); // Schedules another run, or is coalesced into the pending one.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref observed) == round, WaitLimit));
        }
    }

    [Fact]
    public async Task TaskReadsRacingWithJobCompletionShareOneTask()
    {
        using var root = new ExecutionRoot();
        var current = 0;
        var processed = 0;
        ReusableTaskJob? job = null;
        Task? rivalTask = null;
        using var worker = new ReusableJobWorker<ReusableTaskJob>(root, (_, _) => Volatile.Write(ref processed, current)); // The job completes right after this signal.
        using var rival = new Rival(() =>
        {
            SpinUntil(ref processed, current);
            rivalTask = job!.Task;
        });

        foreach (var round in Rounds(300))
        {
            job = worker.Rent();
            current = round;
            rival.Start();
            worker.Add(job);
            SpinUntil(ref processed, round);
            Thread.SpinWait(round % 16);
            var task = job.Task;
            rival.Join();
            Assert.Same(task, rivalTask);
            await task.WaitAsync(WaitLimit);
            Assert.Same(task, job.Task);
            worker.Return(job);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void JobsAddedWhileTheWorkerGoesIdleAreProcessed(int maxConcurrentTasks)
    {
        using var root = new ExecutionRoot();
        using var worker = new ReusableJobWorker<ReusableBlockingJob>(root, static (_, _) => { }) { MaxConcurrentTasks = maxConcurrentTasks };
        var stranded = 0;
        using var rival = new Rival(AddAndWait);
        foreach (var round in Rounds(300))
        {
            rival.Start();
            Thread.SpinWait(round % 64);
            AddAndWait();
            rival.Join();
        }

        Assert.Equal(0, stranded);

        void AddAndWait()
        {
            var job = worker.Rent();
            worker.Add(job);
            if (job.Wait(WaitLimit))
            {
                worker.Return(job);
            }
            else
            {
                Interlocked.Increment(ref stranded);
            }
        }
    }

    [Fact]
    public void CompletionWaitsRacingWithOtherSubmissionsCoverTheJobsAddedBefore()
    {
        using var root = new ExecutionRoot();
        using var worker = new ReusableJobWorker<ReusableTaskJob>(root, static (_, _) => { }) { MaxConcurrentTasks = 2 };
        var failures = 0;
        using var rival = new Rival(AddAndWaitForCompletion);
        foreach (var round in Rounds(300))
        {
            rival.Start();
            Thread.SpinWait(round % 64);
            AddAndWaitForCompletion();
            rival.Join();
        }

        Assert.Equal(0, failures);
        Assert.True(worker.IsIdle);
        Assert.Equal(0, worker.PendingJobCount);

        void AddAndWaitForCompletion()
        {
            var first = worker.Rent();
            var second = worker.Rent();
            worker.Add(first);
            worker.Add(second);
            if (worker.WaitForCompletionAsync(WaitLimit).GetAwaiter().GetResult() &&
                first.State == ReusableJobState.Completed &&
                second.State == ReusableJobState.Completed)
            {
                worker.Return(first);
                worker.Return(second);
            }
            else
            {
                Interlocked.Increment(ref failures);
            }
        }
    }

    [Fact]
    public async Task TerminationRacingWithAWorkerGoingIdleEndsTheWorker()
    {
        using var root = new ExecutionRoot();
        foreach (var round in Rounds(500))
        {
            var processed = 0;
            var worker = new ReusableJobWorker<ReusableTaskJob>(
                root,
                (_, _) => Volatile.Write(ref processed, 1),
                options: ExecutionCoreOptions.NoDisposeOnCompletion);
            worker.Add(worker.Rent(ReusableJobOptions.ReturnToPoolOnCompletion));
            SpinUntil(ref processed, 1); // The worker now finds its queue empty and starts to wait.
            Thread.SpinWait(round % 32);
            if (round % 2 == 0)
            {
                worker.RequestTermination();
            }
            else
            {
                worker.Dispose();
            }

            await worker.Task.WaitAsync(WaitLimit);
            Assert.True(worker.IsTerminated);
            worker.Dispose();
        }
    }

    private static IEnumerable<int> Rounds(int milliseconds)
    {
        var start = Stopwatch.GetTimestamp();
        for (var round = 1; round < int.MaxValue && Stopwatch.GetElapsedTime(start).TotalMilliseconds < milliseconds; round++)
        {
            yield return round;
        }
    }

    private static void SpinUntil(ref int location, int value)
    {
        for (var i = 0; Volatile.Read(ref location) != value; i++)
        {
            if (i > 1000)
            {// Spin without yielding at first, which keeps the threads aligned.
                Thread.Yield();
            }
        }
    }

    /// <summary>
    /// Repeats an action on a second thread, once for each call of <see cref="Start"/>.
    /// </summary>
    private sealed class Rival : IDisposable
    {
        private const int Stop = -1;

        private readonly Action action;
        private readonly Thread thread;
        private int round;
        private int requested;
        private int finished;

        public Rival(Action action)
        {
            this.action = action;
            this.thread = new(this.Run) { IsBackground = true };
            this.thread.Start();
        }

        public void Start()
            => Volatile.Write(ref this.requested, ++this.round);

        public void Join()
            => SpinUntil(ref this.finished, this.round);

        public void Dispose()
        {
            this.Join();
            Volatile.Write(ref this.requested, Stop);
            this.thread.Join();
        }

        private void Run()
        {
            var last = 0;
            while (true)
            {
                int next;
                for (var i = 0; (next = Volatile.Read(ref this.requested)) == last; i++)
                {
                    if (i > 1000)
                    {
                        Thread.Yield();
                    }
                }

                if (next == Stop)
                {
                    return;
                }

                this.action();
                last = next;
                Volatile.Write(ref this.finished, next);
            }
        }
    }

    /// <summary>
    /// Cache lines written by both threads. Writing them right before another store delays that store in the store buffer, which exposes a missing fence.
    /// </summary>
    private sealed class ContendedLines
    {
        private const int LineLength = 16; // 128 bytes.

        private readonly long[] lines = new long[LineLength * 32];

        public void Write(long value)
        {
            for (var i = 0; i < this.lines.Length; i += LineLength)
            {
                Volatile.Write(ref this.lines[i], value);
            }
        }
    }
}
