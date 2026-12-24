// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Represents a <see cref="TaskCore"/> whose delegate receives the derived instance. Derive from this class to give a task its own fields and methods.
/// </summary>
/// <typeparam name="TSelf">
/// The derived class itself, as in <c>class MyCore : TaskCore&lt;MyCore&gt;</c>.
/// </typeparam>
/// <remarks>
/// The public constructor starts the delegate before the derived constructor body runs. If the delegate uses fields that the derived constructor sets,
/// pass <c>delayStart: true</c> to the protected constructor and send <see cref="ExecutionSignal.Start"/> at the end of the derived constructor.
/// See <see cref="TaskCore"/> for how the delegate runs and ends.
/// </remarks>
/// <example>
/// <code>
/// _ = new CounterCore(root, intervalMilliseconds: 100);
///
/// sealed class CounterCore : TaskCore&lt;CounterCore&gt;
/// {
///     private readonly int intervalMilliseconds;
///
///     public CounterCore(ExecutionGroup parent, int intervalMilliseconds)
///         : base(parent, Process, ExecutionCoreOptions.None, delayStart: true)
///     {
///         this.intervalMilliseconds = intervalMilliseconds;
///         this.SendSignal(ExecutionSignal.Start); // The fields are ready.
///     }
///
///     private static async Task Process(CounterCore core)
///     {
///         while (await core.TryDelay(core.intervalMilliseconds))
///         {
///             Console.WriteLine("Tick");
///         }
///     }
/// }
/// </code>
/// </example>
public class TaskCore<TSelf> : TaskCore
    where TSelf : TaskCore<TSelf>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCore{TSelf}"/> class and starts it unless <see cref="ExecutionCoreOptions.DelayedStart"/> is set.
    /// </summary>
    /// <param name="parent">The parent group.</param>
    /// <param name="method">The asynchronous delegate to run. It receives this instance.</param>
    /// <param name="options">Specifies when the core starts and whether it disposes itself.</param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> or <paramref name="method"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <exception cref="InvalidOperationException">This instance is not a <typeparamref name="TSelf"/>.</exception>
    /// <remarks>
    /// <para>
    /// The delegate may start before the derived constructor body runs. Use the protected constructor if it needs fields set there.
    /// </para>
    /// <para>
    /// If <paramref name="parent"/> is terminated, the delegate never runs and <see cref="TaskCore.Task"/> is already completed.
    /// This core is then terminated but not disposed, so its owner must dispose it.
    /// </para>
    /// </remarks>
    public TaskCore(ExecutionGroup parent, Func<TSelf, Task> method, ExecutionCoreOptions options = ExecutionCoreOptions.None)
        : this(parent, method, options, false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCore{TSelf}"/> class, and optionally leaves the start to the derived constructor.
    /// </summary>
    /// <param name="parent">The parent group.</param>
    /// <param name="method">The asynchronous delegate to run. It receives this instance.</param>
    /// <param name="options">Specifies when the core starts and whether it disposes itself.</param>
    /// <param name="delayStart">
    /// <see langword="true"/> to not start here. The derived constructor must then send <see cref="ExecutionSignal.Start"/> after it has set its fields,
    /// unless <paramref name="options"/> contains <see cref="ExecutionCoreOptions.DelayedStart"/> and the start is left to the owner.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> or <paramref name="method"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <exception cref="InvalidOperationException">This instance is not a <typeparamref name="TSelf"/>. It is disposed before the exception is thrown.</exception>
    protected TaskCore(ExecutionGroup parent, Func<TSelf, Task> method, ExecutionCoreOptions options, bool delayStart)
        : base(ValidateArguments(parent, method), options)
    {
        if (this is not TSelf self)
        {
            this.Dispose();
            throw new InvalidOperationException($"{this.GetType().Name} must use itself as the {nameof(TSelf)} type argument.");
        }

        this.Initialize(CreateLongRunningTask(self, method), !delayStart);
    }
}

/// <summary>
/// Runs an asynchronous delegate on a dedicated long-running task, as a node of an execution tree. Use it for background loops and long operations.
/// </summary>
/// <remarks>
/// <para>
/// The delegate starts in the constructor unless <see cref="ExecutionCoreOptions.DelayedStart"/> is set.
/// A dedicated background thread is occupied until the delegate exits, and continuations after an <c>await</c> run on the thread pool.
/// For many short operations, use one <see cref="ReusableJobWorker{TJob}"/> instead of one core per operation.
/// </para>
/// <para>
/// The delegate must exit when termination is requested. An <see cref="OperationCanceledException"/> that escapes after the request is a normal exit.
/// Any other exception faults <see cref="Task"/> and is not reported anywhere else,
/// so handle errors inside the delegate or await <see cref="Task"/>.
/// </para>
/// <para>
/// The core disposes itself when the delegate exits, unless <see cref="ExecutionCoreOptions.NoDisposeOnCompletion"/> is set.
/// You do not need to keep a reference to it. Derive from <see cref="TaskCore{TSelf}"/> to add fields and methods.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var ticker = new TaskCore(root, async core =>
/// {
///     while (await core.TryDelay(100)) // false once termination is requested.
///     {
///         Console.WriteLine("Working");
///     }
/// });
///
/// ticker.RequestTermination();
/// await ticker.WaitForTerminationAsync();
/// </code>
/// </example>
public class TaskCore : ExecutionCore
{
    private const int StateCreated = 0;
    private const int StateStarted = 1;
    private const int StateAbandoned = 2; // Cancellation won the start race; the task never starts.
    private const int StateStartFailed = 3; // Task.Start threw and the task is no longer unstarted; it is never started again.

    private int state;
    private bool keepAbandonedCore; // Set while a base-type constructor starts a derived instance, whose constructor has not run yet.
    private Task? task;
    private Delegate? startMethod; // Func<TCore, Task> run by a constructor-created task; cleared once it runs or is abandoned.

    /// <summary>
    /// Gets a value indicating whether the delegate has exited, or will never run because this core was canceled before it started.
    /// </summary>
    public override bool IsTerminated
    {
        get
        {
            var task = Volatile.Read(ref this.task);
            if (task is null)
            {
                return this.IsCancellationRequested;
            }

            if (task.IsCompleted)
            {
                return true;
            }

            // Read cancellation before the state: a start claimed after this read observes the cancellation and abandons the task.
            var canceled = this.IsCancellationRequested;
            var state = Volatile.Read(ref this.state);
            return state == StateAbandoned || (canceled && state != StateStarted);
        }
    }

    /// <summary>
    /// Gets the task that represents the delegate. Await it to observe exceptions thrown by the delegate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The task completes successfully if the delegate returns, or throws an <see cref="OperationCanceledException"/> after termination was requested. Other exceptions fault it.
    /// </para>
    /// <para>
    /// Do not start this task yourself; send <see cref="ExecutionSignal.Start"/>. If the core is canceled before a delayed start, the task never completes,
    /// so use <see cref="ExecutionCore.WaitForTerminationAsync(TerminationOptions, CancellationToken)"/> to wait for shutdown.
    /// If the core was already terminated when the task was created, the task is already completed.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A derived type has not called <see cref="Initialize(System.Threading.Tasks.Task)"/> yet.
    /// </exception>
    public Task Task => Volatile.Read(ref this.task) ?? throw new InvalidOperationException("The task has not been initialized.");

    /// <summary>
    /// Gets the options passed to the constructor.
    /// </summary>
    public ExecutionCoreOptions Options { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCore"/> class and starts it unless <see cref="ExecutionCoreOptions.DelayedStart"/> is set.
    /// </summary>
    /// <param name="parent">The parent group. Pass an <see cref="ExecutionRoot"/> for top-level work.</param>
    /// <param name="method">The asynchronous delegate to run. It receives this core.</param>
    /// <param name="options">Specifies when the core starts and whether it disposes itself.</param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> or <paramref name="method"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>
    /// If <paramref name="parent"/> is terminated, the delegate never runs and <see cref="Task"/> is already completed.
    /// With the default options, an instance of exactly <see cref="TaskCore"/> is then disposed before the constructor returns.
    /// An instance of a derived type is not, so its owner must dispose it.
    /// </remarks>
    public TaskCore(ExecutionGroup parent, Func<TaskCore, Task> method, ExecutionCoreOptions options = ExecutionCoreOptions.None)
        : base(ValidateArguments(parent, method))
    {
        this.Options = options;
        this.Initialize(CreateLongRunningTask(this, method));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCore"/> class without a task, for derived types that create their own.
    /// </summary>
    /// <param name="parent">The parent group.</param>
    /// <param name="options">Specifies when the core starts and whether it disposes itself.</param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>
    /// The derived constructor must call <see cref="Initialize(System.Threading.Tasks.Task)"/> with a task created by <see cref="CreateLongRunningTask(TaskCore, Func{System.Threading.Tasks.Task})"/>.
    /// In most cases, <see cref="TaskCore{TSelf}"/> is simpler.
    /// </remarks>
    protected TaskCore(ExecutionGroup parent, ExecutionCoreOptions options)
        : base(parent)
    {
        this.Options = options;
    }

    /// <summary>
    /// Starts the task when <see cref="ExecutionSignal.Start"/> is received for the first time. Other signals are ignored.
    /// </summary>
    /// <param name="signal">The received signal.</param>
    /// <remarks>
    /// If this core was canceled before it started, the delegate never runs.
    /// The core is then disposed unless <see cref="ExecutionCoreOptions.NoDisposeOnCompletion"/> is set, or unless this is the automatic start of a derived instance in a base constructor.
    /// The signal is ignored after disposal and before the task is initialized.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The task cannot be started, for example because it was started directly instead of through this signal.
    /// </exception>
    public override void OnSignalReceived(ExecutionSignal signal)
    {
        if (signal != ExecutionSignal.Start || this.IsDisposed)
        {
            return;
        }

        var task = Volatile.Read(ref this.task);
        if (task is null)
        {
            return;
        }

        if (this.IsCancellationRequested)
        {// Canceled before start: the delegate never runs, so its self-dispose never runs either.
            if (Interlocked.CompareExchange(ref this.state, StateAbandoned, StateCreated) == StateCreated)
            {
                this.DisposeUnstarted();
            }

            return;
        }

        if (Interlocked.CompareExchange(ref this.state, StateStarted, StateCreated) != StateCreated)
        {
            return;
        }

        if (this.IsCancellationRequested)
        {// Canceled after the check above; IsTerminated may already have reported this core as terminated.
            Volatile.Write(ref this.state, StateAbandoned);
            this.DisposeUnstarted();
            return;
        }

        try
        {
            task.Start(TaskScheduler.Default);
        }
        catch
        {
            // Task.Start() fails if the task has already been started or completed, or if the scheduler faults it.
            // Restore the state only while the task is still unstarted, so later Start signals do not retry a start that cannot succeed.
            // A core whose start failed is terminated once it is canceled.
            Interlocked.CompareExchange(ref this.state, task.Status == TaskStatus.Created ? StateCreated : StateStartFailed, StateStarted);
            throw;
        }
    }

    /// <summary>
    /// Sets the task of this core, and starts it unless <see cref="Options"/> contains <see cref="ExecutionCoreOptions.DelayedStart"/>.
    /// </summary>
    /// <param name="task">An unstarted task, normally created by <see cref="CreateLongRunningTask(TaskCore, Func{System.Threading.Tasks.Task})"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="task"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The task has already been set.</exception>
    /// <remarks>
    /// Call it once, at the end of the derived constructor. If this core is already canceled, the task is not started, and the owner must dispose the derived instance.
    /// </remarks>
    [MemberNotNull(nameof(task))]
    protected void Initialize(Task task)
        => this.Initialize(task, true);

    /// <summary>
    /// Sets the task of this core, and optionally starts it.
    /// </summary>
    /// <param name="task">An unstarted task, normally created by <see cref="CreateLongRunningTask(TaskCore, Func{System.Threading.Tasks.Task})"/>.</param>
    /// <param name="startAutomatically">
    /// <see langword="true"/> to start the task now unless <see cref="Options"/> contains <see cref="ExecutionCoreOptions.DelayedStart"/>;
    /// <see langword="false"/> to wait for <see cref="ExecutionSignal.Start"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="task"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The task has already been set.</exception>
    /// <remarks>
    /// If this core is already canceled, the task is not started, and the owner must dispose the derived instance.
    /// </remarks>
    [MemberNotNull(nameof(task))]
    protected void Initialize(Task task, bool startAutomatically)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (Interlocked.CompareExchange(ref this.task, task, null) is not null)
        {
            throw new InvalidOperationException("The task has already been initialized.");
        }

        if (startAutomatically && (this.Options & ExecutionCoreOptions.DelayedStart) == 0)
        {
            this.StartFromConstructor(typeof(TaskCore));
        }
    }

    /// <summary>
    /// Creates an unstarted long-running task that runs the delegate and then disposes the core as its options specify.
    /// </summary>
    /// <param name="core">The core that owns the task, normally <see langword="this"/>.</param>
    /// <param name="method">The asynchronous delegate to run.</param>
    /// <returns>An unstarted task to pass to <see cref="Initialize(System.Threading.Tasks.Task)"/>, or a completed task if <paramref name="core"/> is already terminated.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="core"/> or <paramref name="method"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// An <see cref="OperationCanceledException"/> that escapes the delegate after <paramref name="core"/> was canceled completes the task successfully.
    /// </remarks>
    protected Task CreateLongRunningTask(TaskCore core, Func<Task> method)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(method);

        if (core.IsTerminated)
        {
            return Task.CompletedTask;
        }

        // Capture the delegate instead of storing it, so a repeated call cannot replace the delegate of an earlier task.
        return new Task(() => Run(core, _ => method()), TaskCreationOptions.LongRunning);
    }

    /// <summary>
    /// Creates an unstarted task without allocating a separate delegate to bind its core argument.
    /// </summary>
    /// <typeparam name="TCore">The type passed to the execution delegate.</typeparam>
    /// <param name="core">The owning execution core.</param>
    /// <param name="method">The execution delegate.</param>
    /// <returns>An unstarted task, or a completed task if <paramref name="core"/> is already terminated.</returns>
    private protected static Task CreateLongRunningTask<TCore>(TCore core, Func<TCore, Task> method)
        where TCore : TaskCore
    {
        ArgumentNullException.ThrowIfNull(core);

        if (core.IsTerminated)
        {
            return Task.CompletedTask;
        }

        ((TaskCore)core).startMethod = method;
        return new Task(static state => RunStartMethod((TCore)state!), core, TaskCreationOptions.LongRunning);
    }

    /// <summary>
    /// Sends <see cref="ExecutionSignal.Start"/> on behalf of a constructor of <paramref name="constructingType"/>.
    /// </summary>
    /// <param name="constructingType">The type whose constructor sends the signal.</param>
    /// <remarks>
    /// If the start is skipped because this core is already canceled, an instance of a more derived type is not disposed,
    /// because its constructor has not run yet; its owner disposes it.
    /// </remarks>
    private protected void StartFromConstructor(Type constructingType)
    {
        this.keepAbandonedCore = this.GetType() != constructingType;
        try
        {
            this.SendSignal(ExecutionSignal.Start);
        }
        finally
        {
            this.keepAbandonedCore = false;
        }
    }

    private static void RunStartMethod<TCore>(TCore core)
        where TCore : TaskCore
    {
        var method = (Func<TCore, Task>)((TaskCore)core).startMethod!;
        ((TaskCore)core).startMethod = null;
        Run(core, method);
    }

    private static void Run<TCore>(TCore core, Func<TCore, Task> method)
        where TCore : TaskCore
    {
        try
        {
            method(core).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (core.IsCancellationRequested)
        {// Cooperative termination is a normal exit (no faulted task or UnobservedTaskException).
        }
        finally
        {
            if ((core.Options & ExecutionCoreOptions.NoDisposeOnCompletion) == 0)
            {
                // Do not wait for this.Task from Dispose().
                // Dispose is called from the task itself.
                core.Dispose();
            }
        }
    }

    private void DisposeUnstarted()
    {
        this.startMethod = null; // The delegate never runs.
        if ((this.Options & ExecutionCoreOptions.NoDisposeOnCompletion) == 0 && !this.keepAbandonedCore)
        {// A derived Dispose(bool) must not run before the derived constructor body.
            this.Dispose();
        }
    }
}
