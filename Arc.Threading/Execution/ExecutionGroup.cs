// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Represents a container of executions that are terminated, waited for, and signaled together. It has no thread or task of its own.
/// </summary>
/// <remarks>
/// <para>
/// Pass the group as the parent when you create an execution, or use <see cref="AddChild(ExecutionCore)"/> to move an existing one into it.
/// Children can be groups. Terminating the group cancels it and its non-independent descendants,
/// and waiting for the group waits for its non-group descendants.
/// </para>
/// <para>
/// A terminated group cannot be reused: work attached to it is terminated immediately. A disposed group rejects new children with an <see cref="ObjectDisposedException"/>.
/// A group is not disposed automatically, so dispose it when it is no longer needed.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var group = new ExecutionGroup(root, name: "Downloads");
/// _ = new TaskCore(group, core => core.TryDelay(Timeout.Infinite));
/// _ = new TaskCore(group, core => core.TryDelay(Timeout.Infinite));
///
/// group.RequestTermination(); // Cancels both tasks.
/// await group.WaitForTerminationAsync(); // Waits until both have exited.
/// group.Dispose();
/// </code>
/// </example>
public class ExecutionGroup : ExecutionCore
{
    #region FieldAndProperty

    private readonly List<ExecutionCore> childrenList = new(); // Root.SyncObject
    private ExecutionCore[]? childrenArray; // Root.SyncObject

    /// <summary>
    /// Gets the number of direct children. The value may be out of date if other threads add or remove children.
    /// </summary>
    public int ChildCount => this.childrenList.Count;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionGroup"/> class and attaches it to a parent group.
    /// </summary>
    /// <param name="parent">The parent group. Pass the <see cref="ExecutionRoot"/> for a top-level group.</param>
    /// <param name="isIndependent">
    /// <see langword="true"/> to exclude this group from termination requests and waits on its ancestors. Signals are still forwarded to it.
    /// </param>
    /// <param name="name">An optional display name. <see langword="null"/> means an empty name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>
    /// If <paramref name="parent"/> is terminated, this group is terminated before the constructor returns.
    /// This constructor always creates a new group; use <see cref="GetOrAddGroup(bool, string)"/> to share a group by name.
    /// </remarks>
    public ExecutionGroup(ExecutionGroup parent, bool isIndependent = false, string? name = default)
        : base(parent, isIndependent)
    {
        this.Name = name ?? string.Empty;
    }

    internal ExecutionGroup(ExecutionGroup parent, ExecutionStack stack, bool isIndependent, ExecutionSignalHandler? signalHandler = default)
        : base(parent, stack, isIndependent, signalHandler)
    {
    }

    private protected ExecutionGroup()
        : base()
    {
    }

    /// <summary>
    /// Moves an existing execution into this group. This is the same as setting its <see cref="ExecutionCore.Parent"/>.
    /// </summary>
    /// <param name="child">The execution to move. It must belong to the same root.</param>
    /// <exception cref="ArgumentNullException"><paramref name="child"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="child"/> belongs to a different root, or is this group or one of its ancestors.
    /// </exception>
    /// <exception cref="ObjectDisposedException">This group or <paramref name="child"/> has been disposed.</exception>
    /// <remarks>
    /// A new execution is attached by its constructor, so this method is not needed for it.
    /// If this group is terminated, termination of <paramref name="child"/> is requested immediately.
    /// Adding a current child or the root has no effect.
    /// </remarks>
    public void AddChild(ExecutionCore child)
    {
        ArgumentNullException.ThrowIfNull(child);
        child.Parent = this;
    }

    /// <summary>
    /// Gets the direct child group with the specified name, or creates it if there is none.
    /// </summary>
    /// <param name="isIndependent">
    /// Whether a new group is independent (see <see cref="ExecutionCore.IsIndependent"/>). An existing group must have the same setting.
    /// </param>
    /// <param name="name">The group name, compared using <see cref="StringComparison.Ordinal"/>.</param>
    /// <returns>The existing or new group.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A group with this name exists, but its <see cref="ExecutionCore.IsIndependent"/> differs from <paramref name="isIndependent"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">This group has been disposed.</exception>
    /// <remarks>
    /// The returned group may already be terminated, and work attached to it is then terminated immediately.
    /// Dispose a terminated group so that the next call creates a new one.
    /// </remarks>
    public ExecutionGroup GetOrAddGroup(bool isIndependent, string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        using (this.Root.SyncObject.EnterScope())
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            foreach (var x in this.childrenList)
            {
                if (x is ExecutionGroup group &&
                    string.Equals(x.Name, name, StringComparison.Ordinal))
                {
                    if (group.IsIndependent != isIndependent)
                    {
                        throw new InvalidOperationException("An ExecutionGroup with the same name already exists with different independence settings.");
                    }

                    return group;
                }
            }

            // ExecutionGroup's constructor re-enters Root.SyncObject through AddChildInternal.
            // System.Threading.Lock is reentrant, so this is safe.
            var newGroup = new ExecutionGroup(this, isIndependent, name);
            return newGroup;
        }
    }

    /// <summary>
    /// Gets a snapshot of the direct children.
    /// </summary>
    /// <returns>An array of the current children. Do not modify it: the array is cached and shared with other callers.</returns>
    /// <remarks>The array does not reflect later changes. No array is allocated while the children are unchanged.</remarks>
    public ExecutionCore[] GetChildren()
    {
        var array = Volatile.Read(ref this.childrenArray);
        if (array is not null)
        {
            return array;
        }

        using (this.Root.SyncObject.EnterScope())
        {
            return this.GetChildrenArrayInternal();
        }
    }

    /// <summary>
    /// Finds a direct child by its identifier. Deeper descendants are not searched.
    /// </summary>
    /// <param name="id">The <see cref="ExecutionCore.Id"/> to find.</param>
    /// <returns>The child, or <see langword="null"/> if there is none.</returns>
    public ExecutionCore? FindChild(int id)
    {
        using (this.Root.SyncObject.EnterScope())
        {
            foreach (var child in this.childrenList)
            {
                if (child.Id == id)
                {
                    return child;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Gets the cancellation token of a direct child by its identifier. Deeper descendants are not searched.
    /// </summary>
    /// <param name="id">The <see cref="ExecutionCore.Id"/> to find.</param>
    /// <param name="cancellationToken">
    /// The child's token if it was found; otherwise, <see cref="CancellationToken.None"/>.
    /// </param>
    /// <returns><see langword="true"/> if the child was found; otherwise, <see langword="false"/>.</returns>
    public bool TryGetChildCancellationToken(int id, out CancellationToken cancellationToken)
    {
        if (this.FindChild(id) is { } core)
        {
            cancellationToken = core.CancellationToken;
            return true;
        }
        else
        {
            cancellationToken = default;
            return false;
        }
    }

    /// <summary>
    /// Forwards a signal to all current children, including independent ones.
    /// </summary>
    /// <param name="signal">The signal to forward.</param>
    /// <remarks>
    /// Every child receives the signal, even if another child throws. After forwarding, a single exception is rethrown unchanged,
    /// and several exceptions are thrown as an <see cref="AggregateException"/>.
    /// </remarks>
    /// <exception cref="AggregateException">More than one child threw an exception.</exception>
    public override void OnSignalReceived(ExecutionSignal signal)
    {
        List<Exception>? exceptions = null;
        var children = this.GetChildren();
        foreach (var x in children)
        {
            try
            {
                x.SendSignal(signal);
            }
            catch (Exception ex)
            {
                (exceptions ??= new()).Add(ex);
            }
        }

        if (exceptions is not null)
        {
            if (exceptions.Count == 1)
            {
                ExceptionDispatchInfo.Throw(exceptions[0]);
            }

            throw new AggregateException(exceptions);
        }
    }

    /// <summary>
    /// Returns a short string for debugging.
    /// </summary>
    /// <returns>The name (or "Group" if empty), the number of children, and the lower 16 bits of the identifier in hexadecimal.</returns>
    public override string ToString()
    {
        var name = string.IsNullOrEmpty(this.Name) ? "Group" : this.Name;
        return $"{name}({this.ChildCount}) {(ushort)this.Id:x4}";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ClearChildrenArrayInternal()
    {
        Volatile.Write(ref this.childrenArray, null);
    }

    internal void ClearInternal()
    {
        this.childrenList.Clear();
        this.ClearChildrenArrayInternal();
    }

    /// <summary>
    /// Gets the current children without creating a snapshot. Requires <c>Root.SyncObject</c>.
    /// </summary>
    /// <returns>A span over the child list. Do not add or remove children while iterating it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<ExecutionCore> GetChildrenSpanInternal()
        => CollectionsMarshal.AsSpan(this.childrenList);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ExecutionCore[] GetChildrenArrayInternal()
    {
        var array = this.childrenArray;
        if (array is null)
        {
            array = this.childrenList.ToArray();
            Volatile.Write(ref this.childrenArray, array);
        }

        return array;
    }

    internal void AddChildInternal(ExecutionCore child)
    {
        Debug.Assert(child.Root == this.Root);
        Debug.Assert(child.parent is null);

        this.childrenList.Add(child);
        this.ClearChildrenArrayInternal();
        child.parent = this;
    }

    internal void RemoveChildInternal(ExecutionCore child)
    {
        Debug.Assert(child.parent == this);

        // Search from the end: short-lived executions are usually the most recently added ones.
        ExecutionExtensions.RemoveLastReference(this.childrenList, child);
        this.ClearChildrenArrayInternal();
        child.parent = null;
    }
}
