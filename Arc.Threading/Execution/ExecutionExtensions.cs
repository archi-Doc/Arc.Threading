// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Provides <c>Task.TryDelay</c> and conversions between <see cref="CancellationToken"/> and <see cref="ExecutionCore"/>.
/// </summary>
public static class ExecutionExtensions
{
    extension(Task)
    {
        /// <summary>
        /// Waits for the specified time, and returns <see langword="false"/> on cancellation instead of throwing. Call it as <c>Task.TryDelay(...)</c>.
        /// </summary>
        /// <param name="delay">The time to wait, or <see cref="Timeout.InfiniteTimeSpan"/> to wait until canceled.</param>
        /// <param name="cancellationToken">A token that ends the wait.</param>
        /// <returns>
        /// <see langword="true"/> if the time elapsed; <see langword="false"/> if <paramref name="cancellationToken"/> was canceled.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="delay"/> is negative other than <see cref="Timeout.InfiniteTimeSpan"/>, or exceeds the range supported by <see cref="Task.Delay(TimeSpan)"/>.
        /// </exception>
        /// <remarks>Inside an execution, prefer <see cref="ExecutionCore.TryDelay(TimeSpan, CancellationToken)"/>, which also observes its termination.</remarks>
        public static async Task<bool> TryDelay(TimeSpan delay, CancellationToken cancellationToken = default)
        {
            var delayTask = Task.Delay(delay, cancellationToken);
            await delayTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // Avoids the cost of throwing on cancellation.
            return delayTask.IsCompletedSuccessfully;
        }

        /// <summary>
        /// Waits for the specified time, and returns <see langword="false"/> on cancellation instead of throwing. Call it as <c>Task.TryDelay(...)</c>.
        /// </summary>
        /// <param name="millisecondsDelay">
        /// The number of milliseconds to wait, or <see cref="Timeout.Infinite"/> to wait until canceled.
        /// </param>
        /// <param name="cancellationToken">A token that ends the wait.</param>
        /// <returns>
        /// <see langword="true"/> if the time elapsed; <see langword="false"/> if <paramref name="cancellationToken"/> was canceled.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="millisecondsDelay"/> is less than <see cref="Timeout.Infinite"/>.
        /// </exception>
        /// <remarks>Inside an execution, prefer <see cref="ExecutionCore.TryDelay(int, CancellationToken)"/>, which also observes its termination.</remarks>
        public static async Task<bool> TryDelay(int millisecondsDelay, CancellationToken cancellationToken = default)
        {
            var delayTask = Task.Delay(millisecondsDelay, cancellationToken);
            await delayTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // Avoids the cost of throwing on cancellation.
            return delayTask.IsCompletedSuccessfully;
        }
    }

    /// <summary>
    /// Gets the execution that a cancellation token belongs to, as the specified type.
    /// </summary>
    /// <typeparam name="TExecution">The execution type to get.</typeparam>
    /// <param name="cancellationToken">A token, normally one obtained from <see cref="ExecutionCore.CancellationToken"/>.</param>
    /// <returns>
    /// The execution if it is the source of the token and is a <typeparamref name="TExecution"/>; otherwise, <see langword="null"/>.
    /// Linked tokens and <see cref="CancellationToken.None"/> also give <see langword="null"/>.
    /// </returns>
    /// <remarks>Use it to reach the current execution in a method that receives only a <see cref="CancellationToken"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TExecution? AsExecution<TExecution>(this CancellationToken cancellationToken)
        where TExecution : ExecutionCore
    {// In my opinion, CancellationToken should have been named something like TaskContext, with added features for managing parent-child dependencies and for canceling or terminating processing.
        // CancellationToken is a struct that holds a single CancellationTokenSource reference (null for CancellationToken.None).
        var cts = Unsafe.As<CancellationToken, CancellationTokenSource?>(ref cancellationToken);
        return cts as TExecution;
    }

    /// <summary>
    /// Gets the execution that a cancellation token belongs to.
    /// </summary>
    /// <param name="cancellationToken">A token, normally one obtained from <see cref="ExecutionCore.CancellationToken"/>.</param>
    /// <returns>
    /// The execution if it is the source of the token; otherwise, <see langword="null"/>.
    /// Linked tokens and <see cref="CancellationToken.None"/> also give <see langword="null"/>.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ExecutionCore? AsExecutionCore(this CancellationToken cancellationToken)
    {
        return AsExecution<ExecutionCore>(cancellationToken);
    }

    /*public static Task<bool> Delay(this CancellationToken cancellationToken, TimeSpan delay)
    {
        if (cancellationToken.ExtractCore() is { } core)
        {
            return core.Delay(delay);
        }
        else
        {
            return DelayTask(delay, cancellationToken);
        }

        static async Task<bool> DelayTask(TimeSpan ts, CancellationToken ct)
        {
            try
            {
                await Task.Delay(ts, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public static Task<bool> Delay(this CancellationToken cancellationToken, int millisecondsToWait)
    {
        if (cancellationToken.ExtractCore() is { } core)
        {
            return core.Delay(millisecondsToWait);
        }
        else
        {
            return DelayTask(millisecondsToWait, cancellationToken);
        }

        static async Task<bool> DelayTask(int ms, CancellationToken ct)
        {
            try
            {
                await Task.Delay(ms, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }*/

    /// <summary>
    /// Gets the cancellation token of an execution. This is the same token as <see cref="ExecutionCore.CancellationToken"/>.
    /// </summary>
    /// <param name="executionCore">The execution.</param>
    /// <returns>A token that is canceled when termination of the execution is requested.</returns>
    /// <remarks>Unlike <see cref="CancellationTokenSource.Token"/>, this method does not throw after the execution is disposed.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CancellationToken ToCancellationToken(this ExecutionCore executionCore)
    {
        return Unsafe.As<ExecutionCore, CancellationToken>(ref executionCore);
    }

    /// <summary>
    /// Removes an execution from a list that contains it, searching from the end.
    /// </summary>
    /// <param name="list">The list. The order of the remaining executions is kept.</param>
    /// <param name="core">The instance to remove.</param>
    internal static void RemoveLastReference(List<ExecutionCore> list, ExecutionCore core)
    {// Compares references: List<T>.LastIndexOf() calls Equals(), which a derived type may override to equate different executions.
        var span = CollectionsMarshal.AsSpan(list);
        var index = span.Length - 1;
        while (!ReferenceEquals(span[index], core))
        {
            index--;
        }

        list.RemoveAt(index);
    }

    [DoesNotReturn]
    internal static void ThrowDifferentRootException()
        => throw new InvalidOperationException("The stack and parent objects must be created from the same Root.");

    [DoesNotReturn]
    internal static void ThrowDifferentParentException()
        => throw new InvalidOperationException("The parent and child objects must be created from the same Root.");
}
