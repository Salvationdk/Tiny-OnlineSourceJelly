using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

/// <summary>Cooperative gate. A pause is effective only after every admitted unit drains.</summary>
public sealed class SyncRunControl : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private TaskCompletionSource? resumed;
    private Task cancellation = Task.CompletedTask;
    private int inFlight;
    private bool stopping;
    private bool finished;

    internal SyncRunControl(bool supportsPause = true) => SupportsPause = supportsPause;
    internal bool SupportsPause { get; }
    internal CancellationToken Token => stop.Token;

    internal (bool PauseRequested, bool IsPaused, bool StopRequested) Status
    {
        get { lock (gate) return (!stopping && resumed != null, !stopping && resumed != null && inFlight == 0, stopping); }
    }

    internal bool Pause()
    {
        lock (gate)
        {
            if (finished || stopping || !SupportsPause || resumed != null) return false;
            resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    internal bool Resume()
    {
        lock (gate)
        {
            if (finished || stopping || resumed == null) return false;
            resumed.TrySetResult();
            resumed = null;
            return true;
        }
    }

    internal bool Stop()
    {
        lock (gate)
        {
            if (finished || stopping) return false;
            stopping = true;
            cancellation = stop.CancelAsync();
            resumed?.TrySetResult();
            resumed = null;
            return true;
        }
    }

    public async ValueTask<IDisposable> EnterAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (stopping) throw new OperationCanceledException(stop.Token);
                if (finished) throw new ObjectDisposedException(nameof(SyncRunControl));
                if (resumed == null)
                {
                    inFlight++;
                    return new Lease(this);
                }
                wait = resumed.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    internal static async ValueTask<IDisposable?> EnterAsync(SyncRunControl? control, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return control == null ? null : await control.EnterAsync(token).ConfigureAwait(false);
    }

    private sealed class Lease(SyncRunControl owner) : IDisposable
    {
        private SyncRunControl? control = owner;
        public void Dispose()
        {
            var active = Interlocked.Exchange(ref control, null);
            if (active == null) return;
            lock (active.gate) active.inFlight--;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task stopped;
        lock (gate)
        {
            finished = true;
            resumed?.TrySetResult();
            resumed = null;
            stopped = cancellation;
        }
        try { await stopped.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
