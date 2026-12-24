// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Measures the size of value types and the memory allocated by object construction. Intended for diagnostics and tests.
/// </summary>
public static class EstimateSize
{
    private static object? sink; // Prevents the JIT from eliminating the allocations (escape analysis).

    /// <summary>
    /// Gets the size of a value of the specified type, in bytes.
    /// </summary>
    /// <typeparam name="TStruct">The type to measure. It can be a ref struct.</typeparam>
    /// <returns>The size of the value including padding. For a reference type, this is the size of a reference, not of the object.</returns>
    public static int Struct<TStruct>()
        where TStruct : allows ref struct
    {
        return Unsafe.SizeOf<TStruct>();
    }

    /// <summary>
    /// Measures the memory allocated by the parameterless constructor of a class, in bytes.
    /// </summary>
    /// <typeparam name="TClass">The class to measure.</typeparam>
    /// <returns>The average number of bytes allocated per instance, including objects that the constructor allocates.</returns>
    /// <remarks>
    /// The constructor runs 1,001 times, and the first call is not measured. Only allocations on the current thread are counted.
    /// </remarks>
    public static int Class<TClass>()
        where TClass : class, new()
    {
        const int N = 1000;
        try
        {
            Volatile.Write(ref sink, new TClass()); // Warm-up.
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < N; i++)
            {
                Volatile.Write(ref sink, new TClass());
            }

            return (int)((GC.GetAllocatedBytesForCurrentThread() - before) / N);
        }
        finally
        {
            Volatile.Write(ref sink, null);
        }
    }

    /// <summary>
    /// Measures the memory allocated by a factory delegate, in bytes. Use it for classes without a parameterless constructor.
    /// </summary>
    /// <param name="factory">A delegate that creates an object, such as <c>() => new MyClass(1)</c>.</param>
    /// <returns>The average number of bytes allocated per call, including everything that the factory allocates.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The factory runs 1,001 times, and the first call is not measured. Only allocations on the current thread are counted.
    /// </remarks>
    public static int Constructor(Func<object> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        const int N = 1000;
        try
        {
            Volatile.Write(ref sink, factory()); // Warm-up.
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < N; i++)
            {
                Volatile.Write(ref sink, factory());
            }

            return (int)((GC.GetAllocatedBytesForCurrentThread() - before) / N);
        }
        finally
        {
            Volatile.Write(ref sink, null);
        }
    }
}
