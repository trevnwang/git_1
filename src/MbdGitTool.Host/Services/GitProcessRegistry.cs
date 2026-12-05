using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MbdGitTool.Host.Services;

/// <summary>Tracks only processes started by this host until they have actually exited.</summary>
public static class GitProcessRegistry
{
    private static readonly object Sync = new();
    private static readonly HashSet<Registration> Active = new();

    internal static IDisposable TrackOwned(WindowsJobProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        var registration = new Registration(process);
        lock (Sync) Active.Add(registration);
        return registration;
    }

    public static async Task<bool> WaitForExitAsync(CancellationToken cancellationToken)
    {
        Registration[] pending;
        lock (Sync) pending = Active.ToArray();
        return await WaitForExitAsync(pending, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> StopAndWaitForExitAsync(CancellationToken cancellationToken)
    {
        Registration[] pending;
        lock (Sync) pending = Active.ToArray();
        foreach (var registration in pending)
        {
            if (!registration.StopOwnedJob()) return false;
        }
        return await WaitForExitAsync(pending, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForExitAsync(Registration[] pending, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAll(pending.Select(entry => entry.Exited)).WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private sealed class Registration : IDisposable
    {
        private readonly WindowsJobProcess _job;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _released;

        public Registration(WindowsJobProcess job) => _job = job;

        public Task Exited => _exited.Task;

        public bool StopOwnedJob()
        {
            if (_exited.Task.IsCompletedSuccessfully) return true;
            try { return _job.Terminate(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return _exited.Task.IsCompletedSuccessfully;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _ = CompleteWhenExitedAsync();
        }

        private async Task CompleteWhenExitedAsync()
        {
            try
            {
                await _job.WaitForAllProcessesAsync(CancellationToken.None).ConfigureAwait(false);
                lock (Sync)
                {
                    Active.Remove(this);
                    _exited.TrySetResult();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _exited.TrySetException(ex);
            }
            finally
            {
                _job.Dispose();
            }
        }
    }
}
