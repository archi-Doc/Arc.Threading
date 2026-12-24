// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Arc.Collections;

namespace Arc.Threading;

#pragma warning disable SA1124 // Do not use regions
#pragma warning disable SA1629 // Documentation text should end with a period
#pragma warning disable SA1405 // Debug.Assert should provide message text

/// <summary>
/// Processes queued jobs in the background and reuses the job objects. Use it for many small jobs.
/// </summary>
/// <typeparam name="TJob">
/// The job type: a <c>record class</c> derived from <see cref="ReusableTaskJob"/>, <see cref="ReusableBlockingJob"/>, or <see cref="ReusableJob"/>, with a public parameterless constructor.
/// </typeparam>
/// <remarks>
/// <para>
/// Pass a <see cref="JobProcessor"/> to the constructor for synchronous processing, or derive a class and override <see cref="ProcessJobAsync(TJob, CancellationToken)"/> for asynchronous processing.
/// </para>
/// <para>
/// For each job, call <see cref="Rent(ReusableJobOptions)"/>, set its properties, call <see cref="Add(TJob)"/>, wait for the job, check <see cref="ReusableJob.State"/>, read the results, and call <see cref="Return(TJob)"/>.
/// Do not use a job after returning it. For fire-and-forget jobs, specify <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/> and stop after <see cref="Add(TJob)"/>.
/// </para>
/// <para>
/// An exception thrown while processing a job aborts only that job and is not reported anywhere, so handle or log errors in the processing code.
/// Jobs are taken from the queue in order, one at a time unless <see cref="MaxConcurrentTasks"/> is increased.
/// They run under the execution context captured when the worker was created, so <see cref="AsyncLocal{T}"/> values of the caller of <see cref="Add(TJob)"/> are not visible.
/// </para>
/// <para>
/// The worker is a <see cref="TaskCore"/>. When it is terminated, running jobs finish, pending jobs are aborted, and all waits end.
/// To finish the pending jobs first, await <see cref="WaitForCompletionAsync(CancellationToken)"/> before requesting termination.
/// <see cref="Rent(ReusableJobOptions)"/>, <see cref="Add(TJob)"/>, <see cref="Return(TJob)"/>, and the wait methods can be called from any thread.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var worker = new SquareWorker(root);
///
/// var job = worker.Rent();
/// job.Input = 3;
/// worker.Add(job);
/// await job.WaitAsync();
/// if (job.State == ReusableJobState.Completed)
/// {
///     Console.WriteLine(job.Output); // 9
/// }
///
/// worker.Return(job);
///
/// public record class SquareJob : ReusableTaskJob
/// {
///     public int Input { get; set; }
///
///     public int Output { get; set; }
/// }
///
/// public class SquareWorker : ReusableJobWorker&lt;SquareJob&gt;
/// {
///     public SquareWorker(ExecutionGroup parent)
///         : base(parent)
///     {
///     }
///
///     protected override async Task ProcessJobAsync(SquareJob job, CancellationToken cancellationToken)
///     {
///         await Task.Delay(10, cancellationToken);
///         job.Output = job.Input * job.Input;
///     }
/// }
/// </code>
/// </example>
public class ReusableJobWorker<TJob> : TaskCore<ReusableJobWorker<TJob>>, IDisposable
    where TJob : ReusableJob, new()
{
    private const int DefaultPoolCapacity = 32;
    private const int FallbackPollMilliseconds = 1_000; // Bounds a completion wait even if an idle notification is missed.

    /// <summary>
    /// Processes one job synchronously.
    /// </summary>
    /// <param name="worker">The <see cref="ReusableJobWorker{TJob}"/> that processes the job. Cast it if you need its members.</param>
    /// <param name="job">The job to process. Its state is <see cref="ReusableJobState.Running"/>.</param>
    /// <remarks>
    /// Runs on a background thread. An exception aborts the job and is not reported anywhere else.
    /// Do not pass an <c>async</c> lambda, because the job would finish at its first <c>await</c>; override <see cref="ProcessJobAsync(TJob, CancellationToken)"/> instead.
    /// </remarks>
    public delegate void JobProcessor(object worker, TJob job);

    #region FieldAndProperty

    /// <summary>
    /// Gets or sets the maximum number of jobs processed at the same time. The default is 1.
    /// </summary>
    /// <remarks>
    /// Set it before adding jobs. An increase takes effect when a job is added or taken from the queue, and a decrease does not interrupt running jobs.
    /// With a value greater than 1, the processing code and <see cref="OnJobFinished(TJob)"/> run concurrently and must be thread-safe, and jobs may finish in any order.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxConcurrentTasks
    {
        get
        {
            return Volatile.Read(ref this.maxConcurrentTasks);
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref this.maxConcurrentTasks, value);
        }
    }

    /// <summary>
    /// Gets a value indicating whether no job is pending or running.
    /// </summary>
    public bool IsIdle
        => Volatile.Read(ref this.numberOfOutstandingJobs) == 0 &&
           Volatile.Read(ref this.numberOfTasks) == 0;

    /// <summary>
    /// Gets the number of jobs in the queue, excluding running jobs.
    /// </summary>
    public int PendingJobCount => Volatile.Read(ref this.numberOfPendingJobs);

    // Initialized before the base constructor publishes this worker to its parent, so an early Start and termination can safely abort jobs.
    private readonly ConcurrentQueue<TJob> pendingJobs = new();
    private readonly ExecutionContext? executionContext = ExecutionContext.Capture(); // The context of the main processing loop.
    private readonly JobProcessor? processJob;
    private readonly ObjectPool<TJob> freeJobs;
    private readonly WorkerPulse addEvent = new();
    private TaskCompletionSource? concurrentTasksCompletion;
    private TaskCompletionSource? idleCompletion; // Completed when the worker becomes idle while a completion wait is pending.
    private ConcurrentProcessor? concurrentProcessor; // Created when the first additional processor is started, and then reused.
    private int numberOfPendingJobs;
    private int numberOfTasks;
    private int numberOfConcurrentTasks;
    private int maxConcurrentTasks = 1;
    private int numberOfOutstandingJobs;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableJobWorker{TJob}"/> class and starts it unless <see cref="ExecutionCoreOptions.DelayedStart"/> is set.
    /// </summary>
    /// <param name="parent">The parent group. Pass an <see cref="ExecutionRoot"/> for a top-level worker.</param>
    /// <param name="processJob">
    /// The delegate that processes each job synchronously, or <see langword="null"/> to call <see cref="ProcessJobAsync(TJob, CancellationToken)"/>.
    /// </param>
    /// <param name="poolCapacity">
    /// The maximum number of idle jobs kept for reuse, rounded up to a power of two (at least 2). It does not limit the queue; extra returned jobs are discarded.
    /// </param>
    /// <param name="options">Specifies when the worker starts and whether it disposes itself.</param>
    /// <remarks>
    /// If <paramref name="parent"/> is terminated, the worker never starts, and jobs added to it are aborted.
    /// With the default options, an instance of exactly this type is then disposed before the constructor returns.
    /// An instance of a derived type is not, so its owner must dispose it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    public ReusableJobWorker(ExecutionGroup parent, JobProcessor? processJob = default, int poolCapacity = DefaultPoolCapacity, ExecutionCoreOptions options = ExecutionCoreOptions.None)
        : base(parent, Process, options, true)
    {
        this.processJob = processJob;
        this.freeJobs = new(() => new(), poolCapacity);
        if ((options & ExecutionCoreOptions.DelayedStart) == 0)
        {
            this.StartFromConstructor(typeof(ReusableJobWorker<TJob>));
        }
        else
        {// A delayed worker terminated before Start never runs Process; release the jobs queued so far on cancellation.
            this.CancellationToken.UnsafeRegister(
                static state =>
                {
                    var worker = (ReusableJobWorker<TJob>)state!;
                    if (worker.IsTerminated)
                    {// Not started. A started worker aborts pending jobs in Process.
                        worker.AbortAllJobs();
                    }
                },
                this);
        }
    }

    /// <summary>
    /// Gets a job from the pool, or creates one if the pool is empty.
    /// </summary>
    /// <param name="options">
    /// <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/> for a fire-and-forget job that the worker returns by itself.
    /// </param>
    /// <returns>A job in the <see cref="ReusableJobState.Initial"/> state.</returns>
    /// <remarks>
    /// Your own properties keep the values of the previous use, so set all of them. A rented job that is never returned is simply garbage collected.
    /// </remarks>
    public TJob Rent(ReusableJobOptions options = default)
    {
        var job = this.freeJobs.Rent();
        job.State = ReusableJobState.Initial;
        job.Options = options;
        job._PrepareSynchronizationPrimitive(); // Options must be assigned first.
        return job;
    }

    /// <summary>
    /// Returns a finished job to the pool. Do not use the job afterwards.
    /// </summary>
    /// <param name="job">A job that was used with this worker.</param>
    /// <remarks>
    /// <para>
    /// Call it once, after all waits for the job have finished and the results have been read. A final <see cref="ReusableJob.State"/> alone is not enough,
    /// because the worker may still be using the job.
    /// </para>
    /// <para>
    /// A job that is not <see cref="ReusableJobState.Completed"/> or <see cref="ReusableJobState.Aborted"/> is ignored.
    /// Do not call it for a job rented with <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is <see langword="null"/>.</exception>
    public void Return(TJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var currentState = Volatile.Read(ref job.state);
        if (currentState == (byte)ReusableJobState.Completed ||
            currentState == (byte)ReusableJobState.Aborted)
        {// Completed -> Pooled, Aborted -> Pooled
            if (Interlocked.CompareExchange(ref job.state, (byte)ReusableJobState.Pooled, currentState) == currentState)
            {
                job.Options = default;
                job._ResetSynchronizationPrimitive();
                // job.OnReturnToPool();
                this.freeJobs.Return(job);
            }
        }
    }

    /// <summary>
    /// Adds a job to the queue and returns immediately.
    /// </summary>
    /// <param name="job">A job in the <see cref="ReusableJobState.Initial"/> state, from <see cref="Rent(ReusableJobOptions)"/> or a constructor.</param>
    /// <remarks>
    /// <para>
    /// The queue has no size limit. A finished job cannot be added again; return it and rent another one.
    /// </para>
    /// <para>
    /// If the worker is terminated or disposed, the job is aborted and its waits end; this method does not throw.
    /// A worker created with <see cref="ExecutionCoreOptions.DelayedStart"/> keeps the job pending until it is started or terminated.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="job"/> is not in the <see cref="ReusableJobState.Initial"/> state.</exception>
    public void Add(TJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        // Initial -> Pending
        if (Interlocked.CompareExchange(ref job.state, (byte)ReusableJobState.Pending, (byte)ReusableJobState.Initial) != (byte)ReusableJobState.Initial)
        {
            throw new InvalidOperationException("A job can be enqueued only when it is in ReusableJobState.Initial");
        }

        Interlocked.Increment(ref this.numberOfOutstandingJobs);
        Interlocked.Increment(ref this.numberOfPendingJobs);
        this.pendingJobs.Enqueue(job);
        this.addEvent.Pulse();

        if (this.MaxConcurrentTasks > 1 && Volatile.Read(ref this.numberOfTasks) != 0)
        {
            this.TryAddConcurrentTask(Volatile.Read(ref this.numberOfPendingJobs));
        }

        if (!this.CanContinue)
        {
            this.AbortAllJobs();
        }
    }

    /// <summary>
    /// Waits without a time limit until no job is pending or running. Does not stop the worker.
    /// </summary>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the worker became idle; <see langword="false"/> if the wait was canceled, or if the worker was disposed or stopped with unfinished jobs.
    /// </returns>
    /// <remarks>
    /// Aborted jobs count as finished, so <see langword="true"/> does not mean that every job succeeded. Jobs can be added again at any time.
    /// </remarks>
    public Task<bool> WaitForCompletionAsync(CancellationToken cancellationToken = default)
        => this.WaitForCompletionAsync(Timeout.Infinite, cancellationToken);

    /// <summary>
    /// Waits up to the specified time until no job is pending or running. Does not stop the worker.
    /// </summary>
    /// <param name="timeout">The maximum time to wait, <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, or <see cref="TimeSpan.Zero"/> to check once.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the worker became idle;
    /// <see langword="false"/> if the timeout elapsed, the wait was canceled, or the worker was disposed or stopped with unfinished jobs.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than -1 ms, or exceeds <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <remarks>
    /// Aborted jobs count as finished, so <see langword="true"/> does not mean that every job succeeded. Jobs can be added again at any time.
    /// </remarks>
    public Task<bool> WaitForCompletionAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            return this.WaitForCompletionAsync(Timeout.Infinite, cancellationToken);
        }
        else if (timeout < TimeSpan.Zero ||
            timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        return this.WaitForCompletionAsync((int)timeout.TotalMilliseconds, cancellationToken);
    }

    /// <summary>
    /// Waits up to the specified time until no job is pending or running. Does not stop the worker.
    /// </summary>
    /// <param name="millisecondsTimeout">The maximum number of milliseconds to wait, -1 to wait indefinitely, or 0 to check once.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the worker became idle;
    /// <see langword="false"/> if the timeout elapsed, the wait was canceled, or the worker was disposed or stopped with unfinished jobs.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="millisecondsTimeout"/> is less than -1.</exception>
    /// <remarks>
    /// Aborted jobs count as finished, so <see langword="true"/> does not mean that every job succeeded. Jobs can be added again at any time.
    /// </remarks>
    public async Task<bool> WaitForCompletionAsync(int millisecondsTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, Timeout.Infinite);
        if (this.IsDisposed)
        {
            // throw new ObjectDisposedException(this.GetType().Name);
            return false;
        }

        long startTimestamp = 0;
        if (millisecondsTimeout != Timeout.Infinite)
        {
            startTimestamp = Stopwatch.GetTimestamp();
        }

        CancellationTokenSource? linkedSource = null;
        try
        {
            while (true)
            {
                if (this.IsIdle)
                {
                    return true;
                }
                else if (cancellationToken.IsCancellationRequested || this.IsCancellationRequested || this.IsTerminated)
                {// Canceled, or the worker is stopping (including disposal) with jobs outstanding.
                    return false;
                }

                var waitMilliseconds = FallbackPollMilliseconds;
                if (millisecondsTimeout != Timeout.Infinite)
                {
                    var remainingMilliseconds = millisecondsTimeout - (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    if (remainingMilliseconds <= 0)
                    {
                        return false;
                    }
                    else if (waitMilliseconds > remainingMilliseconds)
                    {
                        waitMilliseconds = (int)remainingMilliseconds;
                    }
                }

                var idleTask = this.GetIdleTask();
                if (this.IsIdle)
                {// Re-check after publishing the completion source (pairs with NotifyIfIdle).
                    return true;
                }

                CancellationToken token;
                if (!cancellationToken.CanBeCanceled || cancellationToken == this.CancellationToken)
                {
                    token = this.CancellationToken;
                }
                else
                {// One linked source per call, not per wake-up.
                    linkedSource ??= CancellationTokenSource.CreateLinkedTokenSource(this.CancellationToken, cancellationToken);
                    token = linkedSource.Token;
                }

                await idleTask.WaitAsync(TimeSpan.FromMilliseconds(waitMilliseconds), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            linkedSource?.Dispose();
        }
    }

    /// <summary>
    /// Starts the worker when <see cref="ExecutionSignal.Start"/> is received for the first time. Other signals are ignored.
    /// </summary>
    /// <param name="signal">The received signal.</param>
    /// <remarks>If the worker was terminated before it started, it does not start, and the pending jobs are aborted.</remarks>
    /// <exception cref="InvalidOperationException">The task cannot be started, for example because it was started directly instead of through this signal.</exception>
    public override void OnSignalReceived(ExecutionSignal signal)
    {
        base.OnSignalReceived(signal);
        if (signal == ExecutionSignal.Start && this.IsTerminated)
        {// Covers a cancellation that raced with the start, which the cancellation callback cannot observe.
            this.AbortAllJobs();
        }
    }

    /// <summary>
    /// Processes one job. Override it to implement the work; the base implementation does nothing.
    /// </summary>
    /// <param name="job">The job to process. Its state is <see cref="ReusableJobState.Running"/>.</param>
    /// <param name="cancellationToken">The token of the worker. It is canceled when the worker is terminated or disposed.</param>
    /// <returns>A task that represents the processing. The job finishes when it completes.</returns>
    /// <remarks>
    /// Called on background threads, and concurrently if <see cref="MaxConcurrentTasks"/> is greater than 1.
    /// An exception, including a cancellation, aborts the job and is not reported anywhere else.
    /// This method is not called if a <see cref="JobProcessor"/> was passed to the constructor.
    /// </remarks>
    protected virtual Task ProcessJobAsync(TJob job, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Called after each job is completed or aborted, before its waits end. Override it to handle results in one place.
    /// </summary>
    /// <param name="job">The finished job. Do not keep a reference to it.</param>
    /// <remarks>
    /// May be called concurrently and on any thread, including the thread that adds a job to a stopped worker or that terminates or disposes the worker.
    /// If this method throws, the job becomes <see cref="ReusableJobState.Aborted"/> and its waits still end.
    /// </remarks>
    protected virtual void OnJobFinished(TJob job)
    {
    }

    /*/// <summary>
    /// Called before the worker begins processing currently pending jobs.
    /// </summary>
    protected virtual void OnBeforeProcessJob()
    {
    }

    /// <summary>
    /// Called after the worker finishes processing the current batch of pending jobs.
    /// </summary>
    protected virtual void OnAfterProcessJob()
    {
    }*/

    /// <summary>
    /// Called once when the worker stops, after all running jobs have finished and all pending jobs were aborted. Override it to clean up.
    /// </summary>
    /// <remarks>Not called if the worker is terminated or disposed before it starts.</remarks>
    protected virtual void OnTerminated()
    {
    }

    /// <summary>
    /// Terminates the worker and aborts the pending jobs. Does not wait for running jobs.
    /// </summary>
    /// <param name="disposing"><see langword="true"/> to release both managed and unmanaged resources; <see langword="false"/> to release only unmanaged resources.</param>
    /// <remarks>Running jobs continue and can observe the canceled token. An override must call the base method.</remarks>
    protected override void Dispose(bool disposing)
    {
        if (!this.IsDisposed)
        {
            base.Dispose(disposing); // Cancel first, so the processing loop can exit only after CanContinue is false.

            if (disposing)
            {// Release the jobs which will never be processed (e.g. the worker has not been started).
                this.AbortAllJobs();
            }
        }
    }

    private static async Task Process(ReusableJobWorker<TJob> worker)
    {
        while (await worker.addEvent.WaitAsync(worker.CancellationToken).ConfigureAwait(false))
        {// The wait returns false once the worker is canceled, which includes disposal.
            // worker.OnBeforeProcessJob();
            Interlocked.Increment(ref worker.numberOfTasks);
            while (worker.pendingJobs.TryDequeue(out var job))
            {
                Debug.Assert(job.State == ReusableJobState.Pending);
                var numberOfPendingJobs = Interlocked.Decrement(ref worker.numberOfPendingJobs);

                if (worker.MaxConcurrentTasks > 1)
                {
                    worker.TryAddConcurrentTask(numberOfPendingJobs);
                }

                await ProcessJob(worker, job).ConfigureAwait(false);

                if (!worker.CanContinue)
                {// To prevent the job from freezing, complete the acquired job first, then check whether it has been terminated.
                    worker.DecrementTasks();
                    goto Terminated;
                }
            }

            worker.DecrementTasks();
            // worker.OnAfterProcessJob();
        }

Terminated:
        worker.AbortAllJobs();
        if (Volatile.Read(ref worker.numberOfTasks) != 0)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Full fence: the publication must be visible before re-reading the counter (pairs with Interlocked.Decrement in DecrementTasks).
            Interlocked.Exchange(ref worker.concurrentTasksCompletion, completion);
            if (Volatile.Read(ref worker.numberOfTasks) != 0)
            {
                await completion.Task.ConfigureAwait(false);
            }
        }

        worker.OnTerminated();
    }

    // Pooled builder: avoids a state machine allocation for each job that completes asynchronously. Each result is awaited exactly once.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask ProcessJob(ReusableJobWorker<TJob> worker, TJob job)
    {
        try
        {
            if (!worker.CanContinue)
            {
                job.State = ReusableJobState.Aborted;
                return;
            }

            job.State = ReusableJobState.Running;
            if (worker.processJob is null)
            {
                await worker.ProcessJobAsync(job, worker.CancellationToken).ConfigureAwait(false);
            }
            else
            {
                worker.processJob(worker, job);
            }

            job.State = ReusableJobState.Completed;
        }
        catch
        {
            job.State = ReusableJobState.Aborted;
        }
        finally
        {
            worker.FinishJob(job);
        }
    }

    private void TryAddConcurrentTask(int numberOfPendingJobs)
    {// Let each processor recruit another until the queue or concurrency limit is exhausted.
        while (true)
        {
            var currentTasks = Volatile.Read(ref this.numberOfConcurrentTasks);
            if (numberOfPendingJobs <= 0 || !this.CanContinue ||
                currentTasks >= this.MaxConcurrentTasks - 1)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref this.numberOfConcurrentTasks, currentTasks + 1, currentTasks) == currentTasks)
            {
                break;
            }
        }

        Interlocked.Increment(ref this.numberOfTasks);
        if (!this.CanContinue)
        {// Add may race with shutdown; reserve the processor before the final cancellation check.
            this.CompleteConcurrentTask();
            return;
        }

        // Do not flow the recruiting thread's context: jobs from other producers would observe its AsyncLocal values.
        ThreadPool.UnsafeQueueUserWorkItem(this.concurrentProcessor ??= new(this), preferLocal: false);
    }

    private void StartConcurrentProcessor()
    {
        if (this.executionContext is { } context)
        {// Run additional processors under the same context as the main processing loop.
            ExecutionContext.Run(context, static state => _ = ((ReusableJobWorker<TJob>)state!).ProcessConcurrentJobsAsync(), this);
        }
        else
        {
            _ = this.ProcessConcurrentJobsAsync();
        }
    }

    private async Task ProcessConcurrentJobsAsync()
    {
        try
        {
            while (this.pendingJobs.TryDequeue(out var job))
            {
                var numberOfPendingJobs = Interlocked.Decrement(ref this.numberOfPendingJobs);
                this.TryAddConcurrentTask(numberOfPendingJobs);
                await ProcessJob(this, job).ConfigureAwait(false);

                if (!this.CanContinue)
                {// To prevent the job from freezing, complete the acquired job first, then check whether it has been terminated.
                    return;
                }
            }
        }
        finally
        {
            this.CompleteConcurrentTask();
        }
    }

    private void CompleteConcurrentTask()
    {
        Interlocked.Decrement(ref this.numberOfConcurrentTasks);

        // A submission may have seen a full worker after this processor found the queue empty.
        // Hand off that work while this processor is still counted for termination.
        if (!this.pendingJobs.IsEmpty)
        {
            this.TryAddConcurrentTask(Volatile.Read(ref this.numberOfPendingJobs));
        }

        this.DecrementTasks();
    }

    private void DecrementTasks()
    {
        if (Interlocked.Decrement(ref this.numberOfTasks) == 0)
        {
            Volatile.Read(ref this.concurrentTasksCompletion)?.TrySetResult();
            this.NotifyIfIdle();
        }
    }

    private Task GetIdleTask()
    {
        var source = Volatile.Read(ref this.idleCompletion);
        if (source is null)
        {
            var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source = Interlocked.CompareExchange(ref this.idleCompletion, created, null) ?? created;
        }

        Interlocked.MemoryBarrier(); // The publication must be visible before the caller re-checks IsIdle.
        return source.Task;
    }

    private void NotifyIfIdle()
    {// Called right after a counter reaches 0 through an Interlocked decrement, which is a full fence.
        if (Volatile.Read(ref this.idleCompletion) is not null && this.IsIdle)
        {
            Interlocked.Exchange(ref this.idleCompletion, null)?.TrySetResult();
        }
    }

    private void AbortAllJobs()
    {
        while (this.pendingJobs.TryDequeue(out var job))
        {// Mark pending jobs as Aborted and return control.
            Interlocked.Decrement(ref this.numberOfPendingJobs);
            job.State = ReusableJobState.Aborted;
            this.FinishJob(job);
        }
    }

    private void FinishJob(TJob job)
    {
        var returnToPool = job.ReturnsToPoolOnCompletion;
        try
        {
            this.OnJobFinished(job);
        }
        catch
        {
            job.State = ReusableJobState.Aborted;
        }
        finally
        {
            job._SetSynchronizationPrimitive();
            if (returnToPool)
            {
                this.Return(job);
            }

            if (Interlocked.Decrement(ref this.numberOfOutstandingJobs) == 0)
            {
                this.NotifyIfIdle();
            }
        }
    }

    /// <summary>
    /// Starts an additional processor on the thread pool. One stateless instance per worker serves every start.
    /// </summary>
    private sealed class ConcurrentProcessor : IThreadPoolWorkItem
    {
        private readonly ReusableJobWorker<TJob> worker;

        public ConcurrentProcessor(ReusableJobWorker<TJob> worker)
        {
            this.worker = worker;
        }

        public void Execute()
            => this.worker.StartConcurrentProcessor();
    }
}
