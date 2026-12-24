// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Provides a number that identifies the current asynchronous flow, for example to correlate log entries.
/// </summary>
/// <remarks>This value is not related to <see cref="ExecutionCore.Id"/>.</remarks>
public static class ExecutionId
{
    private static readonly AsyncLocal<long> AsyncLocalInstance = new();
    private static long currentId;

    /// <summary>
    /// Gets the identifier of the current asynchronous flow, and assigns a new one on the first call.
    /// </summary>
    /// <returns>A nonzero identifier that is unique within the process.</returns>
    /// <remarks>
    /// Tasks and methods started after the first call share the identifier.
    /// An identifier first assigned inside an <c>async</c> method is not visible to its caller, so call this method at the start of the logical operation.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Get()
    {
        var id = AsyncLocalInstance.Value;
        if (id != 0)
        {
            return id;
        }
        else
        {
            return NewId();
        }
    }

    private static long NewId()
    {
        long id;
        do
        {
            id = Interlocked.Increment(ref currentId);
        }
        while (id == 0);

        AsyncLocalInstance.Value = id;
        return id;
    }
}
