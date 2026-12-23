// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Arc.Threading;

/// <summary>
/// Represents a collection of <see cref="ExecutionCore"/> instances managed as an execution stack.
/// </summary>
/// <remarks>
/// A stack tracks executions separately from their parent-child tree. An execution belongs to at most one stack.
/// Executions are kept in the order they were pushed and are removed when they are disposed.<br/>
/// Mutations and element lookups use <c>Root.SyncObject</c>.
/// Counts are advisory during concurrent changes.
/// </remarks>
public class ExecutionStack
{
    #region FieldAndProperty

    private readonly List<ExecutionCore> list = new(); // Root.SyncObject

    /// <summary>
    /// Gets the owning <see cref="ExecutionRoot"/> for this stack.
    /// </summary>
    public ExecutionRoot Root { get; }

    /// <summary>
    /// Gets the number of executions currently contained in the stack.
    /// </summary>
    public int Count => this.list.Count;

    /// <summary>
    /// Gets a value indicating whether the stack contains no executions.
    /// </summary>
    public bool IsEmpty => this.list.Count == 0;

    /// <summary>
    /// Gets the first (oldest) execution in the stack.
    /// </summary>
    /// <value>
    /// The first <see cref="ExecutionCore"/> when available; otherwise, <see langword="null"/>.
    /// </value>
    public ExecutionCore? FirstCore
    {
        get
        {
            using (this.Root.SyncObject.EnterScope())
            {
                return this.list.Count == 0 ? null : this.list[0];
            }
        }
    }

    /// <summary>
    /// Gets the last (most recently pushed) execution in the stack.
    /// </summary>
    /// <value>
    /// The last <see cref="ExecutionCore"/> when available; otherwise, <see langword="null"/>.
    /// </value>
    public ExecutionCore? LastCore
    {
        get
        {
            using (this.Root.SyncObject.EnterScope())
            {
                return this.list.Count == 0 ? null : this.list[^1];
            }
        }
    }

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionStack"/> class.
    /// </summary>
    /// <param name="root">The owning execution root.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="root"/> is <see langword="null"/>.</exception>
    public ExecutionStack(ExecutionRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        this.Root = root;
    }

    /// <summary>
    /// Creates and pushes a new <see cref="TaskCompletionGroup"/> onto the stack.
    /// </summary>
    /// <param name="parent">
    /// The owning group. Parent disposal cancels and detaches this group, without completing its completion task.
    /// </param>
    /// <param name="signalHandler">
    /// An optional handler for signals sent to the new group. It replaces the default forwarding of signals to the group's children.
    /// </param>
    /// <returns>The new non-independent group, attached to <paramref name="parent"/> and pushed onto this stack.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when <paramref name="parent"/> belongs to a different <see cref="ExecutionRoot"/>.
    /// </exception>
    /// <exception cref="System.ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>If <paramref name="parent"/> is terminated, the new group is terminated immediately.</remarks>
    public TaskCompletionGroup PushNew(ExecutionGroup parent, ExecutionSignalHandler? signalHandler = default)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (this.Root != parent.Root)
        {
            ExecutionExtensions.ThrowDifferentRootException();
        }

        return new TaskCompletionGroup(parent, this, false, signalHandler);
    }

    /// <summary>
    /// Attempts to push an existing execution onto this stack.
    /// </summary>
    /// <param name="core">The execution to push.</param>
    /// <returns>
    /// <see langword="true"/> when the execution is now associated with this stack;
    /// otherwise, <see langword="false"/> when it is already associated with another stack or has been disposed.
    /// </returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="core"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when <paramref name="core"/> belongs to a different <see cref="ExecutionRoot"/>.
    /// </exception>
    public bool TryPush(ExecutionCore core)
    {
        ArgumentNullException.ThrowIfNull(core);
        using (this.Root.SyncObject.EnterScope())
        {
            if (this.Root != core.Root)
            {
                ExecutionExtensions.ThrowDifferentRootException();
            }

            if (core.Stack is not null)
            {
                return core.Stack == this;
            }

            if (core.IsDisposed)
            {// Disposal detaches the core only once, so a disposed core added now would never be removed.
                return false;
            }

            this.AddInternal(core);
        }

        return true;
    }

    /// <summary>
    /// Finds the first execution with the specified identifier.
    /// </summary>
    /// <param name="id">The execution identifier.</param>
    /// <returns>The matching execution; otherwise, <see langword="null"/>.</returns>
    public ExecutionCore? Find(int id)
    {
        using (this.Root.SyncObject.EnterScope())
        {
            foreach (var x in this.list)
            {
                if (x.Id == id)
                {
                    return x;
                }
            }
        }

        return null;
    }

    internal void AddInternal(ExecutionCore core)
    {
        core.Stack = this;
        this.list.Add(core);
    }

    internal void RemoveInternal(ExecutionCore core)
    {
        Debug.Assert(core.Stack == this);

        core.Stack = null;
        ExecutionExtensions.RemoveLastReference(this.list, core); // The most recently pushed execution is usually removed first.
    }
}
