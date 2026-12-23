// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace xUnitTest;

using Arc.Threading;

#pragma warning disable xUnit1051 // These tests intentionally exercise default tokens and use bounded waits.

/// <summary>
/// Measures the allocations of the whole process, because a worker runs on other threads. Therefore no other test may run at the same time.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
[Collection(typeof(WorkerAllocationTests))]
public class WorkerAllocationTests
{
    private const int SmallestObject = 24; // Bytes, on 64-bit runtimes.

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

#if DEBUG
    [Theory(Skip = "Allocation assertions require optimized async state machines in a Release build.")]
#else
    [Theory]
#endif
    [InlineData(1)]
    [InlineData(2)]
    public void WakingAnIdleWorkerAndStartingAnAdditionalProcessorDoNotAllocate(int concurrentJobs)
    {
        const int Cycles = 1000;
        using var root = new ExecutionRoot();
        using var barrier = new Barrier(concurrentJobs);
        using var worker = new ReusableJobWorker<ReusableBlockingJob>(root, (_, _) => barrier.SignalAndWait(WaitLimit)) { MaxConcurrentTasks = concurrentJobs };
        var jobs = new ReusableBlockingJob[concurrentJobs];

        var allocated = long.MaxValue;
        for (var attempt = 0; attempt < 10 && allocated >= Cycles * SmallestObject; attempt++)
        {// The first attempts warm up, and unrelated background work may allocate at any time.
            var before = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < Cycles; i++)
            {// The jobs of one cycle wait for one another, so each cycle needs all processors.
                for (var k = 0; k < jobs.Length; k++)
                {
                    jobs[k] = worker.Rent();
                    worker.Add(jobs[k]);
                }

                foreach (var job in jobs)
                {
                    Assert.True(job.Wait(WaitLimit));
                    worker.Return(job);
                }
            }

            allocated = GC.GetTotalAllocatedBytes(true) - before;
        }

        Assert.True(allocated < Cycles * SmallestObject, $"{allocated} bytes were allocated in {Cycles} cycles.");
        Assert.Equal(0, barrier.ParticipantsRemaining % concurrentJobs);
    }
}
