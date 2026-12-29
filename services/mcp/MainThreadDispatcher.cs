// Adapted from DebugToolbox, Copyright (c) 2023 WorldBoxOpenMods (MIT, see LICENSE).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NeoModLoader.Mcp;

internal sealed class MainThreadDispatcher
{
    private sealed class FrameWaiter
    {
        public TaskCompletionSource<bool> Completion { get; set; }
        public CancellationToken CancellationToken { get; set; }
    }

    private readonly object _frameLock = new();
    private List<FrameWaiter> _nextFrame = new();

    public Task NextFrame(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var completion = new TaskCompletionSource<bool>();
        lock (_frameLock)
        {
            _nextFrame.Add(new FrameWaiter
            {
                Completion = completion,
                CancellationToken = cancellationToken
            });
        }
        return completion.Task;
    }

    public void Update()
    {
        List<FrameWaiter> due;
        lock (_frameLock)
        {
            if (_nextFrame.Count == 0) return;
            due = _nextFrame;
            _nextFrame = new List<FrameWaiter>();
        }

        foreach (var waiter in due)
        {
            if (waiter.CancellationToken.IsCancellationRequested)
            {
                waiter.Completion.TrySetCanceled(waiter.CancellationToken);
            }
            else
            {
                waiter.Completion.TrySetResult(true);
            }
        }
    }
}
