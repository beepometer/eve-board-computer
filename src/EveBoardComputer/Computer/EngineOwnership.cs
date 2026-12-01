using Microsoft.Extensions.Logging;
#if WINDOWS
using System.Security.AccessControl;
using System.Security.Principal;
#else
using System.Diagnostics;
#endif

namespace EveBoardComputer.Computer;

/// <summary>Holds the cross-process mutex until all admitted engine work has finished.</summary>
internal sealed class EngineOwnership
{
#if WINDOWS
    internal static string MutexName => $@"Global\{EngineChannel.PipeName}";

    internal static Mutex OpenMutex(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new MutexSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(false, name, out _, security);
    }

#else
    internal const string MutexName = "EveBoardComputer-Engine";

    internal static Mutex OpenMutex(string name) => ProcessMutex.Open(name);
#endif

    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _accepting;
    private bool _closed;
    private int _running;
    private CancellationToken _stop;

    public bool Active
    {
        get { lock (_gate) return _accepting && !_stop.IsCancellationRequested; }
    }

    public IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (!_accepting || _stop.IsCancellationRequested) return null;
            _running++;
            return new Lease(this);
        }
    }

    public bool TryStart(Func<CancellationToken, Task> work, ILogger logger, bool withoutOwnership = false)
    {
        var lease = TryEnter();
        if (lease is null && !withoutOwnership) return false;
        var stop = lease is null ? CancellationToken.None : _stop;
        _ = Task.Run(async () =>
        {
            using (lease)
            {
                try { await work(stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) { logger.LogWarning(ex, "Background engine work failed"); }
            }
        });
        return true;
    }

    private sealed class Lease(EngineOwnership owner) : IDisposable
    {
        public void Dispose() => owner.Leave();
    }

    private void Leave()
    {
        lock (_gate)
            if (--_running == 0 && _closed) _drained.TrySetResult();
    }

    private void Close()
    {
        lock (_gate)
        {
            _accepting = false;
            _closed = true;
            if (_running == 0) _drained.TrySetResult();
        }
    }

    public async Task<bool> RunAsync(string mutexName, TimeSpan wait, Action prepare, Func<CancellationToken, Task> run, CancellationToken stop,
        Func<CancellationToken, Task>? requestYield = null)
    {
        using var release = new ManualResetEvent(false);
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ownedStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var closing = stop.Register(Close);
        var owner = new Thread(() =>
        {
            try
            {
                using (var mutex = OpenMutex(mutexName))
                {
                    var held = false;
                    try
                    {
                        if (requestYield is not null && !stop.IsCancellationRequested)
                        {
                            held = mutex.WaitOne(0);
                            if (!held) contended.TrySetResult();
                        }
                        if (!held) held = WaitForOwnership(mutex, wait, stop);
                    }
                    catch (AbandonedMutexException) { held = true; }
                    acquired.TrySetResult(held);
                    if (held)
                    {
                        try { release.WaitOne(); }
                        finally { mutex.ReleaseMutex(); }
                    }
                }
                exited.TrySetResult();
            }
            catch (Exception ex)
            {
                if (acquired.TrySetException(ex)) exited.TrySetResult();
                else exited.TrySetException(ex);
            }
        }) { IsBackground = true, Name = "board-computer-mutex" };
        owner.Start();

        try
        {
            var retries = requestYield is null ? Task.CompletedTask : RetryYieldAsync(contended.Task, requestYield, waiting.Token);
            bool held;
            try { held = await acquired.Task.ConfigureAwait(false); }
            finally
            {
                waiting.Cancel();
                await retries.ConfigureAwait(false);
            }
            if (!held) return false;
            if (stop.IsCancellationRequested) return true;
            prepare();
            lock (_gate)
            {
                if (_closed) return true;
                _stop = ownedStop.Token;
                _accepting = true;
            }
            await run(ownedStop.Token).ConfigureAwait(false);
            return true;
        }
        finally
        {
            Close();
            try { ownedStop.Cancel(); }
            finally
            {
                await _drained.Task.ConfigureAwait(false);
                release.Set();
                await exited.Task.ConfigureAwait(false);
            }
        }
    }

    private static bool WaitForOwnership(Mutex mutex, TimeSpan wait, CancellationToken stop)
    {
#if WINDOWS
        return WaitHandle.WaitAny([mutex, stop.WaitHandle], wait) == 0;
#else
        // Unix named mutexes cannot be combined with the stop handle in WaitAny.
        var started = Stopwatch.GetTimestamp();
        var slice = TimeSpan.FromMilliseconds(100);
        while (!stop.IsCancellationRequested)
        {
            var remaining = wait == Timeout.InfiniteTimeSpan ? slice : wait - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return mutex.WaitOne(0);
            if (mutex.WaitOne(remaining < slice ? remaining : slice)) return true;
        }
        return false;
#endif
    }

    private static async Task RetryYieldAsync(Task contended, Func<CancellationToken, Task> requestYield, CancellationToken stop)
    {
        try
        {
            await contended.WaitAsync(stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                await requestYield(stop).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(500), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
