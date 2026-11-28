#if PROTO_PROMISE_DEBUG_ENABLE || (!PROTO_PROMISE_DEBUG_DISABLE && DEBUG)
#define PROMISE_DEBUG
#else
#undef PROMISE_DEBUG
#endif

using Proto.Timers;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Proto.Promises
{
    partial class Internal
    {
        // Disposes the timer without waiting for its dispose promise. The timer is the user's code, called from the library's code (e.g. while a promise is completing),
        // so its exception must not escape into it. Instead, we report it, the same as if its dispose promise was rejected.
        private static void ForgetTimerDisposal(Timers.Timer timer, object traceable)
        {
            Promise timerDisposePromise;
            try
            {
                timerDisposePromise = timer.DisposeAsync();
            }
            catch (Exception e)
            {
                ReportRejection(e, traceable);
                return;
            }

            try
            {
                timerDisposePromise.Forget();
            }
            catch (InvalidOperationException)
            {
                ReportRejection(new InvalidReturnException("Timer.DisposeAsync() returned an invalid Promise.", string.Empty), traceable);
            }
        }

        partial class PromiseRefBase
        {
#if !PROTO_PROMISE_DEVELOPER_MODE
            [DebuggerNonUserCode, StackTraceHidden]
#endif
            internal sealed partial class DelayPromise : SingleAwaitPromise<VoidResult>
            {
                [MethodImpl(InlineOption)]
                private static DelayPromise GetFromPoolOrCreate()
                {
                    var obj = ObjectPool.TryTakeOrInvalid<DelayPromise>();
                    return obj == InvalidAwaitSentinel.s_instance
                        ? new DelayPromise()
                        : obj.UnsafeAs<DelayPromise>();
                }

                [MethodImpl(InlineOption)]
                internal static Promise New(TimeSpan delay, TimerFactory timerFactory)
                {
                    var promise = GetFromPoolOrCreate();
                    promise.Reset();
                    promise._timerUseCounter = 2;
                    using (SuppressExecutionContextFlow())
                    {
                        Timers.Timer timer;
                        try
                        {
                            timer = timerFactory.CreateTimer(obj => obj.UnsafeAs<DelayPromise>().OnTimerCallback(), promise, delay, Timeout.InfiniteTimeSpan);
                        }
                        catch
                        {
                            // The timer factory is the user's code. The promise is not returned to the user, so we discard it.
                            Discard(promise);
                            throw;
                        }
                        if (timer == default)
                        {
                            Discard(promise);
                            throw new InvalidReturnException("timerFactory returned a default Timer.", GetFormattedStacktrace());
                        }
                        promise._timerToken = timer._token;
                        promise._timerSource = timer._timerSource;
                    }
                    // In a rare race condition, the timer callback could be invoked before the fields are assigned.
                    // To avoid an invalid timer disposal, we decrement the counter after all fields are definitely assigned,
                    // and only dispose when the counter reaches 0.
                    promise.MaybeDisposeTimer();
                    return new Promise(promise);
                }

                private void MaybeDisposeTimer()
                {
                    ThrowIfInPool(this);
                    if (InterlockedAddWithUnsignedOverflowCheck(ref _timerUseCounter, -1) == 0)
                    {
                        ForgetTimerDisposal(new Timers.Timer(_timerSource, _timerToken), this);
                    }
                }

                internal override void MaybeDispose()
                {
                    Dispose();
                    _timerSource = null;
                    ObjectPool.MaybeRepool(this);
                }

                private void OnTimerCallback()
                {
#if PROMISE_DEBUG || PROTO_PROMISE_DEVELOPER_MODE
                    // Due to object pooling, this is not a fool-proof check, but object pooling is disabled in DEBUG mode.
                    // It's good enough to protect against accidental non-compliant timer implementations.
                    if (_disposed)
                    {
                        throw new InvalidOperationException("Timer callback may not be invoked after its DisposeAsync Promise has completed.", GetFormattedStacktrace());
                    }
#endif
                    MaybeDisposeTimer();
                    HandleNextInternal(Promise.State.Resolved);
                }
            }

#if !PROTO_PROMISE_DEVELOPER_MODE
            [DebuggerNonUserCode, StackTraceHidden]
#endif
            internal sealed partial class DelayWithCancelationPromise : SingleAwaitPromise<VoidResult>, ICancelable
            {
                [MethodImpl(InlineOption)]
                private static DelayWithCancelationPromise GetOrCreate()
                {
                    var obj = ObjectPool.TryTakeOrInvalid<DelayWithCancelationPromise>();
                    return obj == InvalidAwaitSentinel.s_instance
                        ? new DelayWithCancelationPromise()
                        : obj.UnsafeAs<DelayWithCancelationPromise>();
                }

                [MethodImpl(InlineOption)]
                internal static Promise New(TimeSpan delay, TimerFactory timerFactory, CancelationToken cancelationToken)
                {
                    var promise = GetOrCreate();
                    promise.Reset();
                    promise._cancelationHelper.Reset();
                    // IMPORTANT - must hookup callbacks after promise is fully setup.
                    using (SuppressExecutionContextFlow())
                    {
                        try
                        {
                            promise._timer = timerFactory.CreateTimer(obj => obj.UnsafeAs<DelayWithCancelationPromise>().OnTimerCallback(), promise, delay, Timeout.InfiniteTimeSpan);
                        }
                        catch
                        {
                            // The timer factory is the user's code. The promise is not returned to the user, so we discard it.
                            Discard(promise);
                            throw;
                        }
                        if (promise._timer == default)
                        {
                            Discard(promise);
                            throw new InvalidReturnException("timerFactory returned a default Timer.", GetFormattedStacktrace());
                        }
                    }
                    // IMPORTANT - must register cancelation callback after everything else.
                    promise._cancelationHelper.Register(cancelationToken, promise);
                    // In a rare race condition, either callback could be invoked before the fields are assigned.
                    // To avoid invalid disposal, we release the cancelation helper after all fields are definitely assigned,
                    // and only dispose when it is completely released.
                    promise.MaybeDisposeFields();
                    return new Promise(promise);
                }

                private void MaybeDisposeFields()
                {
                    ThrowIfInPool(this);
                    if (_cancelationHelper.TryRelease())
                    {
                        _cancelationHelper.UnregisterAndWait();
                        ForgetTimerDisposal(_timer, this);
                    }
                }

                internal override void MaybeDispose()
                {
                    Dispose();
                    _cancelationHelper = default;
                    _timer = default;
                    ObjectPool.MaybeRepool(this);
                }

                private void OnTimerCallback()
                {
#if PROMISE_DEBUG || PROTO_PROMISE_DEVELOPER_MODE
                    // Due to object pooling, this is not a fool-proof check, but object pooling is disabled in DEBUG mode.
                    // It's good enough to protect against accidental non-compliant timer implementations.
                    if (_disposed)
                    {
                        throw new InvalidOperationException("Timer callback may not be invoked after its DisposeAsync Promise has completed.", GetFormattedStacktrace());
                    }
#endif
                    ThrowIfInPool(this);

                    if (_cancelationHelper.TrySetCompleted())
                    {
                        MaybeDisposeFields();
                        HandleNextInternal(Promise.State.Resolved);
                    }
                }

                void ICancelable.Cancel()
                {
                    ThrowIfInPool(this);
                    if (!_cancelationHelper.TrySetCompleted())
                    {
                        return;
                    }

                    // We don't call MaybeDisposeFields in this path. There is no need,
                    // as disposing the cancelation registration is pointless because it's being invoked now,
                    // and we are explicitly disposing the timer here.

                    // The _timer field is assigned before the cancelation registration is hooked up, so we know it's valid here.
                    // The timer is the user's code, so if disposing it throws, we report it and cancel, the same as if its dispose promise was rejected (see Handle).
                    Promise timerDisposePromise;
                    try
                    {
                        timerDisposePromise = _timer.DisposeAsync();
                    }
                    catch (Exception e)
                    {
                        ReportRejection(e, this);
                        HandleNextInternal(Promise.State.Canceled);
                        return;
                    }

                    try
                    {
                        if (timerDisposePromise._ref?.State == Promise.State.Pending)
                        {
                            timerDisposePromise._ref.HookupExistingWaiter(timerDisposePromise._id, this);
                            return;
                        }
                        timerDisposePromise._ref?.MaybeMarkAwaitedAndDispose(timerDisposePromise._id);
                    }
                    catch (InvalidOperationException)
                    {
                        ReportRejection(new InvalidReturnException("Timer.DisposeAsync() returned an invalid Promise.", string.Empty), this);
                    }
                    HandleNextInternal(Promise.State.Canceled);
                }

                internal override void Handle(PromiseRefBase handler, Promise.State state)
                {
                    ThrowIfInPool(this);
                    handler.SetCompletionState(state);
                    handler.MaybeReportUnhandledAndDispose(state);
                    HandleNextInternal(Promise.State.Canceled);
                }
            }
        } // class PromiseRef
    } // class Internal
} // namespace Proto.Promises