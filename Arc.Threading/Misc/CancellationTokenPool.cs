// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;
using Arc.Collections;

namespace Arc.Threading;

/// <summary>
/// Provides a shared pool of <see cref="CancellationTokenSource"/> instances, to avoid an allocation for each short timeout.
/// </summary>
/// <remarks>
/// A rented source is yours alone until you return it. Return it once, after you have finished with its token and its registrations. Members can be called from any thread.
/// </remarks>
/// <example>
/// <code>
/// var source = CancellationTokenPool.Rent();
/// try
/// {
///     source.CancelAfter(TimeSpan.FromSeconds(1));
///     await Task.TryDelay(10, source.Token);
/// }
/// finally
/// {
///     CancellationTokenPool.Return(source);
/// }
/// </code>
/// </example>
public static class CancellationTokenPool
{
    /// <summary>
    /// The maximum number of idle sources kept in the pool.
    /// </summary>
    public const int PoolCapacity = 256;

    /// <summary>
    /// Provides a shared object pool of <see cref="CancellationTokenSource"/> instances to reduce allocation overhead.
    /// </summary>
    private static readonly ObjectPool<CancellationTokenSource> Pool = new(() => new CancellationTokenSource(), PoolCapacity);

    /// <summary>
    /// Rents a source that is not canceled. It may be new or reused.
    /// </summary>
    /// <returns>The source. Pass it to <see cref="Return"/> when you have finished, instead of disposing it.</returns>
    public static CancellationTokenSource Rent()
        => Pool.Rent();

    /// <summary>
    /// Returns a source to the pool, or disposes it if it cannot be reused.
    /// </summary>
    /// <param name="cancellationTokenSource">The source to return. Do not use it or its tokens afterwards.</param>
    /// <remarks>
    /// A source that is canceled, linked, or of a derived type is disposed instead of pooled, and so is any source while the pool is full.
    /// Remaining registrations are removed. Returning the same source twice would give it to two callers.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="cancellationTokenSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The source has been disposed. Not thrown for linked sources and derived types.</exception>
    public static void Return(CancellationTokenSource cancellationTokenSource)
    {
        ArgumentNullException.ThrowIfNull(cancellationTokenSource);
        if (cancellationTokenSource.GetType() == typeof(CancellationTokenSource) &&
            cancellationTokenSource.TryReset())
        {
            Pool.Return(cancellationTokenSource);
        }
        else
        {
            cancellationTokenSource.Dispose();
        }
    }
}
