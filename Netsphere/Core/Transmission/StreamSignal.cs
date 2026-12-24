// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Tasks.Sources;

namespace Netsphere.Core;

/// <summary>
/// Resumes the reader or writer that waits on a stream transmission, without allocating for each wait.
/// </summary>
/// <remarks>
/// Only one operation may wait at a time; the stream classes serialize reads and writes.<br/>
/// A wait may end early, so check the awaited condition again after each wait.
/// </remarks>
internal sealed class StreamSignal : IValueTaskSource<bool>
{
    public StreamSignal()
    {
        this.core.RunContinuationsAsynchronously = true; // Set() is called while transmission locks are held.
    }

    #region FieldAndProperty

    private readonly Lock lockObject = new();
    private ManualResetValueTaskSourceCore<bool> core;
    private Timer? timer;
    private bool isWaiting;
    private bool isSet; // Set while nobody was waiting: the next wait completes immediately.
    private bool isClosed;

    #endregion

    /// <summary>
    /// Resumes the current wait, or completes the next one if there is none.
    /// </summary>
    public void Set()
    {
        using (this.lockObject.EnterScope())
        {
            this.SetInternal();
        }
    }

    /// <summary>
    /// Resumes the current wait, completes every later wait immediately, and releases the timer.
    /// </summary>
    public void Close()
    {
        using (this.lockObject.EnterScope())
        {
            this.isClosed = true;
            this.timer?.Dispose();
            this.SetInternal();
        }
    }

    /// <summary>
    /// Waits for <see cref="Set"/>.
    /// </summary>
    /// <param name="milliseconds">The time after which the wait ends without a signal.</param>
    /// <returns><see langword="true"/> if the signal was set; <see langword="false"/> if the time elapsed. Await it once, before waiting again.</returns>
    public ValueTask<bool> Wait(int milliseconds)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.isSet || this.isClosed)
            {
                this.isSet = false;
                return new(true);
            }

            this.core.Reset();
            this.isWaiting = true;
            this.timer ??= new(static x => ((StreamSignal)x!).Elapse(), this, Timeout.Infinite, Timeout.Infinite);
            this.timer.Change(milliseconds, Timeout.Infinite);
            return new(this, this.core.Version);
        }
    }

    bool IValueTaskSource<bool>.GetResult(short token)
        => this.core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
        => this.core.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => this.core.OnCompleted(continuation, state, token, flags);

    private void SetInternal()
    {// using (this.lockObject.EnterScope())
        if (this.isWaiting)
        {
            this.isWaiting = false;
            this.core.SetResult(true);
        }
        else
        {
            this.isSet = true;
        }
    }

    private void Elapse()
    {
        using (this.lockObject.EnterScope())
        {
            if (this.isWaiting)
            {
                this.isWaiting = false;
                this.core.SetResult(false);
            }
        }
    }
}
