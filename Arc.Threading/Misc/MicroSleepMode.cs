// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Arc.Threading;

/// <summary>
/// Specifies how a <see cref="MicroSleep"/> instance sleeps.
/// </summary>
public enum MicroSleepMode
{
    /// <summary>
    /// The instance has been disposed and cannot sleep.
    /// </summary>
    Disposed,

    /// <summary>
    /// The POSIX nanosleep function. Used on non-Windows platforms.
    /// </summary>
    Nanosleep,

    /// <summary>
    /// A high-resolution waitable timer. Used on Windows.
    /// </summary>
    WaitableTimerEx,

    /// <summary>
    /// <see cref="System.Threading.Thread.Sleep(int)"/> with the system timer resolution raised to 1 ms. Used on Windows if the high-resolution timer is not available.
    /// </summary>
    /// <remarks>Sleep times are rounded up to whole milliseconds.</remarks>
    TimeBeginPeriod,
}
