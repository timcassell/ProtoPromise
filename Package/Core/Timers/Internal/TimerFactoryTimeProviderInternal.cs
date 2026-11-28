#if PROTO_PROMISE_DEBUG_ENABLE || (!PROTO_PROMISE_DEBUG_DISABLE && DEBUG)
#define PROMISE_DEBUG
#else
#undef PROMISE_DEBUG
#endif

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable IDE0090 // Use 'new(...)'
#pragma warning disable IDE0290 // Use primary constructor

namespace Proto.Timers
{
    partial class TimerFactory
    {
        // TimeProvider that implements ITimers by wrapping the Timer returned from TimerFactory.CreateTimer.
        // Other methods use the default implementation (same as TimeProvider.System).
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        private sealed class TimerFactoryTimeProvider : TimeProvider
        {
            internal readonly TimerFactory _timerFactory;

            internal TimerFactoryTimeProvider(TimerFactory timerFactory)
            {
                _timerFactory = timerFactory;
            }

            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
                => new TimerFactoryTimeProviderTimer(_timerFactory.CreateTimer(callback, state, dueTime, period));

#if !PROTO_PROMISE_DEVELOPER_MODE
            [DebuggerNonUserCode, StackTraceHidden]
#endif
            private sealed class TimerFactoryTimeProviderTimer : ITimer
            {
                private readonly TaskCompletionSource<bool> _completionSource = new TaskCompletionSource<bool>();
                // ReaderWriterLock used to ensure that Change will not be called after DisposeAsync.
                private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim();
                private Timer _timer;

                internal TimerFactoryTimeProviderTimer(Timer timer)
                {
                    _timer = timer;
                }

                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    _lock.EnterReadLock();
                    var timer = _timer;
                    if (timer == default)
                    {
                        _lock.ExitReadLock();
                        return false;
                    }
                    try
                    {
                        // The timer is the user's code, so if it throws, the lock must still be exited.
                        timer.Change(dueTime, period);
                    }
                    finally
                    {
                        _lock.ExitReadLock();
                    }
                    return true;
                }

                private Task<bool> MaybeDisposeAsync()
                {
                    // Check if this was already disposed before entering the write lock.
                    if (_timer == default)
                    {
                        return _completionSource.Task;
                    }

                    _lock.EnterWriteLock();
                    // Cache the timer to dispose if it was not already disposed.
                    var timer = _timer;
                    _timer = default;
                    _lock.ExitWriteLock();

                    if (timer != default)
                    {
                        // The timer is the user's code, so if disposing it throws or its dispose promise is rejected, we report it, and the timer is still disposed.
                        Promises.Promise timerDisposePromise;
                        try
                        {
                            timerDisposePromise = timer.DisposeAsync();
                        }
                        catch (Exception e)
                        {
                            Promises.Internal.ReportRejection(e, null);
                            _completionSource.SetResult(true);
                            return _completionSource.Task;
                        }

                        try
                        {
                            // Forget reports the rejection.
                            timerDisposePromise
                                .Finally(_completionSource, cs => cs.SetResult(true))
                                .Forget();
                        }
                        catch (InvalidOperationException)
                        {
                            Promises.Internal.ReportRejection(new Promises.InvalidReturnException("Timer.DisposeAsync() returned an invalid Promise.", string.Empty), null);
                            _completionSource.SetResult(true);
                        }
                    }
                    return _completionSource.Task;
                }

                public void Dispose()
                    => _ = MaybeDisposeAsync();

#if UNITY_2021_2_OR_NEWER || !UNITY_2018_3_OR_NEWER
                public ValueTask DisposeAsync()
                    => new ValueTask(MaybeDisposeAsync());
#endif
            }
        }
    }
} // namespace Proto.Timers