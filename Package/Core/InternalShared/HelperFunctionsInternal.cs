#if PROTO_PROMISE_DEBUG_ENABLE || (!PROTO_PROMISE_DEBUG_DISABLE && DEBUG)
#define PROMISE_DEBUG
#else
#undef PROMISE_DEBUG
#endif

#pragma warning disable IDE0074 // Use compound assignment
#pragma warning disable IDE0090 // Use 'new(...)'
#pragma warning disable IDE0290 // Use primary constructor

using Proto.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Proto.Promises
{
#if !PROTO_PROMISE_DEVELOPER_MODE
    [DebuggerNonUserCode, StackTraceHidden]
#endif
    internal static partial class Internal
    {
        internal static void ScheduleContextCallback(SynchronizationContext context, object state, SendOrPostCallback contextCallback, WaitCallback threadpoolCallback)
        {
            if (!CausalityTrace.IsEnabled)
            {
                ScheduleContextCallbackDirect(context, state, contextCallback, threadpoolCallback);
                return;
            }
            ScheduleContextCallbackInScope(context, state, contextCallback, threadpoolCallback);
        }

        // The callback is invoked in the scope of a trace of where it was scheduled, because what scheduled it (e.g. the code that completed an awaited promise)
        // is not on the stack when the callback runs on the context. If the callback enters its own scope, its own trace is the Previous trace
        // of traces captured inside it, and the trace of where it was scheduled is one of their outer traces (see CausalityTrace.OuterTraces).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ScheduleContextCallbackInScope(SynchronizationContext context, object state, SendOrPostCallback contextCallback, WaitCallback threadpoolCallback)
            => ScheduleContextCallbackDirect(context,
                new ScopedContextCallback(state, contextCallback, threadpoolCallback, CausalityTrace.CaptureInternal()),
                ScopedContextCallback.s_contextCallback, ScopedContextCallback.s_threadpoolCallback);

        // Schedules the callback without capturing where it was scheduled. Used for callbacks that are scheduled when their object is created
        // (e.g. Promise.Run), whose own trace already shows where they were scheduled, and for hand-offs inside the library (e.g. between parallel workers).
        internal static void ScheduleContextCallbackDirect(SynchronizationContext context, object state, SendOrPostCallback contextCallback, WaitCallback threadpoolCallback)
        {
#if PROMISE_DEBUG || PROTO_PROMISE_DEVELOPER_MODE
            if (context == null)
            {
                throw new System.InvalidOperationException("context cannot be null");
            }
#endif
#if PROTO_PROMISE_DEVELOPER_MODE
            // Callbacks are wrapped to catch bugs in the library, so that they are reported instead of crashing the test process.
            if (context == BackgroundSynchronizationContextSentinel.s_instance)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    // In case this is executed from a background thread, catch the exception and report it instead of crashing the app.
                    try
                    {
                        threadpoolCallback.Invoke(state);
                    }
                    catch (Exception e)
                    {
                        // This should never happen.
                        ScopedContextCallback.Report(e, state);
                    }
                }, null);
            }
            else
            {
                PostOrReport(context, _ =>
                {
                    // In case this is executed from a background thread, catch the exception and report it instead of crashing the app.
                    try
                    {
                        contextCallback.Invoke(state);
                    }
                    catch (Exception e)
                    {
                        // This should never happen.
                        ScopedContextCallback.Report(e, state);
                    }
                }, null);
            }
#else
            if (context == BackgroundSynchronizationContextSentinel.s_instance)
            {
                ThreadPool.QueueUserWorkItem(threadpoolCallback, state);
            }
            else
            {
                PostOrReport(context, contextCallback, state);
            }
#endif
        }

        // Post is the user's code, called from the library's code (e.g. while a promise is completing), so its exception must not escape into it.
        // Instead, we report it and continue as if it posted, the same way the BCL's async method builders handle an exception from a foreign awaiter.
        // The callback is not invoked.
        internal static void PostOrReport(SynchronizationContext context, SendOrPostCallback callback, object state)
        {
            try
            {
                context.Post(callback, state);
            }
            catch (Exception e)
            {
                // The trace is where the callback was scheduled, which is still on the stack.
                ReportUnhandledValue(e, CausalityTrace.CaptureInternal());
            }
        }

#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        private sealed class ScopedContextCallback
        {
            internal static readonly SendOrPostCallback s_contextCallback = InvokeContextCallback;
            internal static readonly WaitCallback s_threadpoolCallback = InvokeThreadpoolCallback;

            private readonly object _state;
            private readonly SendOrPostCallback _contextCallback;
            private readonly WaitCallback _threadpoolCallback;
            private readonly CausalityTrace _trace;

#if PROTO_PROMISE_DEVELOPER_MODE
            // Reports an exception that a scheduled callback threw (which should never happen) with the trace of what was scheduled,
            // or with the trace of where it was scheduled if it doesn't have one.
            internal static void Report(Exception exception, object state)
            {
                if (state is ScopedContextCallback callback)
                {
                    state = callback._state;
                    if (GetTrace(state) == null && !(exception is ICantHandleException))
                    {
                        ReportUnhandledValue(exception, callback._trace);
                        return;
                    }
                }
                ReportRejection(exception, state);
            }
#endif

            internal ScopedContextCallback(object state, SendOrPostCallback contextCallback, WaitCallback threadpoolCallback, CausalityTrace trace)
            {
                _state = state;
                _contextCallback = contextCallback;
                _threadpoolCallback = threadpoolCallback;
                _trace = trace;
            }

            private static void InvokeContextCallback(object obj)
            {
                var callback = obj.UnsafeAs<ScopedContextCallback>();
                var scope = CausalityTrace.EnterScopeInternal(callback._trace);
                try
                {
                    callback._contextCallback.Invoke(callback._state);
                }
                finally
                {
                    scope.Dispose();
                }
            }

            private static void InvokeThreadpoolCallback(object obj)
            {
                var callback = obj.UnsafeAs<ScopedContextCallback>();
                var scope = CausalityTrace.EnterScopeInternal(callback._trace);
                try
                {
                    callback._threadpoolCallback.Invoke(callback._state);
                }
                finally
                {
                    scope.Dispose();
                }
            }
        }

        // Wraps an enumerator that the user passed to the library (e.g. to Promise.All). Its MoveNext, Current, and Dispose are the user's code, so if they throw,
        // the exception is caught and the enumeration stops, instead of the exception escaping after the promises that it already returned were consumed.
        // Finish then forgets the result, which releases those promises, and returns a promise that is rejected with the exception
        // (or canceled, if it's an OperationCanceledException, the same as an async function).
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal struct UserEnumerator<T, TEnumerator> where TEnumerator : IEnumerator<T>
        {
            private TEnumerator _enumerator;
            private Exception _exception;
            private bool _isDisposed;

            [MethodImpl(InlineOption)]
            internal UserEnumerator(TEnumerator enumerator)
            {
                _enumerator = enumerator;
                _exception = null;
                _isDisposed = false;
            }

            internal bool IsFaulted
            {
                [MethodImpl(InlineOption)]
                get => _exception != null;
            }

            internal bool MoveNext()
            {
                if (_exception != null)
                {
                    return false;
                }
                try
                {
                    return _enumerator.MoveNext();
                }
                catch (Exception e)
                {
                    _exception = e;
                    return false;
                }
            }

            // If it throws, this returns default, and MoveNext returns false.
            internal T Current
            {
                get
                {
                    if (_exception != null)
                    {
                        return default;
                    }
                    try
                    {
                        return _enumerator.Current;
                    }
                    catch (Exception e)
                    {
                        _exception = e;
                        return default;
                    }
                }
            }

            internal void Dispose()
            {
                if (_isDisposed)
                {
                    return;
                }
                _isDisposed = true;
                try
                {
                    _enumerator.Dispose();
                }
                catch (Exception e)
                {
                    if (_exception == null)
                    {
                        _exception = e;
                    }
                }
            }

            internal Promise Finish(Promise result)
            {
                Dispose();
                if (_exception == null)
                {
                    return result;
                }
                result.Forget();
                return Promise.FromException(_exception);
            }

            internal Promise<TResult> Finish<TResult>(Promise<TResult> result)
            {
                Dispose();
                if (_exception == null)
                {
                    return result;
                }
                result.Forget();
                return Promise<TResult>.FromException(_exception);
            }

            internal Linq.AsyncEnumerable<TResult> Finish<TResult>(Linq.AsyncEnumerable<TResult> result)
            {
                Dispose();
                if (_exception == null)
                {
                    return result;
                }
                // Disposing it before it's iterated releases the promises.
                result.GetAsyncEnumerator().DisposeAsync().Forget();
                return _exception is OperationCanceledException ? Linq.AsyncEnumerable<TResult>.Canceled() : Linq.AsyncEnumerable<TResult>.Rejected(_exception);
            }
        }

        // Reports an exception that user code threw, with a trace captured where it was caught, which shows what invoked the code.
        // The scope of the operation that invoked the code must still be entered, so that it's the trace's cause.
        internal static void ReportCaughtException(Exception exception, object traceable)
        {
            if (exception is ICantHandleException ex)
            {
                ex.ReportUnhandled(traceable);
                return;
            }
            // The exception may have been rethrown, so we use the trace of where it was originally rejected or thrown (see ExceptionRejectionContainer).
            if (!TryGetExceptionTrace(exception, out var trace))
            {
                trace = CausalityTrace.CaptureInternal();
            }
            ReportUnhandledValue(exception, trace);
        }

        // Invokes a timer's callback, in the scope of the timer's trace if causality traces are enabled, and reports an exception that it throws.
        [MethodImpl(InlineOption)]
        internal static void InvokeTimerCallback(TimerCallback callback, object state, object timer)
        {
            if (!CausalityTrace.IsEnabled)
            {
                // Common case: no causality trace.
                try
                {
                    callback.Invoke(state);
                }
                catch (Exception e)
                {
                    ReportRejection(e, timer);
                }
                return;
            }
            InvokeTimerCallbackInScope(callback, state, timer);
        }

        // NoInlining to keep the common case small.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InvokeTimerCallbackInScope(TimerCallback callback, object state, object timer)
        {
            // A timer that wasn't traced doesn't enter a scope, the same as the common case.
            var scope = CausalityTrace.EnterScopeInternal(GetTrace(timer));
            try
            {
                callback.Invoke(state);
            }
            catch (Exception e)
            {
                // Reported inside the scope, the same as other callbacks (see ReportCaughtException).
                ReportCaughtException(e, timer);
            }
            finally
            {
                scope.Dispose();
            }
        }

        internal static void ReportRejection(object unhandledValue, object traceable)
        {
            if (unhandledValue is ICantHandleException ex)
            {
                ex.ReportUnhandled(traceable);
                return;
            }

            ReportUnhandledValue(unhandledValue, GetTrace(traceable));
        }

        // For an unhandled value whose causality trace is not stored on a traceable object.
        internal static void ReportUnhandledValue(object unhandledValue, CausalityTrace causalityTrace)
        {
            if (unhandledValue == null)
            {
                // unhandledValue is null, behave the same way .Net behaves if you throw null.
                unhandledValue = new NullReferenceException();
            }

            Exception innerException = unhandledValue as Exception;
            string message = innerException != null
                ? "An exception was not handled."
                : GetRejectedValueMessage(unhandledValue);

            ReportUnhandledException(new UnhandledExceptionInternal(unhandledValue, message, causalityTrace, innerException));
        }

        // The message of an UnhandledException for a rejected value that is not an Exception.
        // The value's ToString is the user's code, called from the library's code (e.g. while a promise is completing), so its exception must not escape into it.
        // Instead, the message says that it threw, with the exception's details.
        internal static string GetRejectedValueMessage(object value)
        {
            string valueString;
            try
            {
                valueString = value.ToString();
            }
            catch (Exception e)
            {
                valueString = $"(its ToString threw {GetExceptionDetails(e)})";
            }
            return $"A rejected value was not handled, type: {value.GetType()}, value: {valueString}";
        }

        // The exception's ToString may be overridden by the user's code, so it may throw too. If it does, we fall back to its type.
        private static string GetExceptionDetails(Exception exception)
        {
            try
            {
                return exception.ToString();
            }
            catch (Exception)
            {
                return exception.GetType().ToString();
            }
        }

        internal static void ReportUnhandledException(UnhandledException exception)
        {
#if PROTO_PROMISE_DEVELOPER_MODE
            exception = new UnhandledExceptionInternal(exception.Value, "Unhandled Exception added at (stacktrace in this exception)", new Proto.Diagnostics.CausalityTrace(1, false), exception);
#endif
            // Send to the handler if it exists.
            Action<UnhandledException> handler = Promise.Config.UncaughtRejectionHandler;
            if (handler != null)
            {
                try
                {
                    handler.Invoke(exception);
                }
                catch (Exception e)
                {
                    // The handler is called from the library's code (e.g. while a promise is completing), so its exception must not escape into it.
                    // Instead, we report it the same way as if there was no handler.
                    PostThrow(state => ((System.Runtime.ExceptionServices.ExceptionDispatchInfo) state).Throw(),
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e));
                }
                return;
            }

            PostThrow(e => { throw (UnhandledException) e; }, exception);
        }

        // Throws the exception in the ForegroundContext if it exists, or background if it doesn't.
        private static void PostThrow(SendOrPostCallback throwCallback, object exception)
        {
            SynchronizationContext synchronizationContext = Promise.Config.ForegroundContext ?? Promise.Config.BackgroundContext;
            if (synchronizationContext != null)
            {
                try
                {
                    synchronizationContext.Post(throwCallback, exception);
                    return;
                }
                catch (Exception e)
                {
                    // Reporting Post's exception would post to the same context again, and dropping the callback would lose the exception,
                    // so we throw both on the thread pool, as if neither context was set.
                    ThreadPool.QueueUserWorkItem(state => ((System.Runtime.ExceptionServices.ExceptionDispatchInfo) state).Throw(),
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e));
                }
            }
            ThreadPool.QueueUserWorkItem(throwCallback.Invoke, exception);
        }

        [MethodImpl(InlineOption)]
        internal static int InterlockedAddWithUnsignedOverflowCheck(ref int location, int value)
        {
            // ints are treated as uints, we just use int because Interlocked does not support uint on old runtimes.
#if PROMISE_DEBUG || PROTO_PROMISE_DEVELOPER_MODE
            unchecked
            {
                // This is also used to subtract, so we have to convert it to a subtraction so the checked context won't throw for a uint add overflow.
                uint addOrSubtract = value == int.MinValue
                    ? int.MaxValue + 1u
                    : (uint) Math.Abs(value);
                int initialValue, newValue;
                do
                {
                    initialValue = Volatile.Read(ref location);
                    uint uValue = (uint) initialValue;
                    checked
                    {
                        if (value >= 0)
                        {
                            uValue += addOrSubtract;
                        }
                        else
                        {
                            uValue -= addOrSubtract;
                        }
                    }
                    newValue = (int) uValue;
                } while (Interlocked.CompareExchange(ref location, newValue, initialValue) != initialValue);
                return newValue;
            }
#else
            return Interlocked.Add(ref location, value);
#endif
        }

        [MethodImpl(InlineOption)]
        internal static T UnsafeAs<T>(this object o) where T : class
        {
#if PROMISE_DEBUG || PROTO_PROMISE_DEVELOPER_MODE
            return (T) o;
#elif UNITY_2020_1_OR_NEWER
            return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<object, T>(ref o);
#elif NET5_0_OR_GREATER
            return Unsafe.As<T>(o);
#else
            return (T) o;
#endif
        }

        internal static MaybeJoinedCancelationSource MaybeJoinCancelationTokens(CancelationToken first, CancelationToken second, out CancelationToken maybeJoinedToken)
        {
            if (first == second | !first.CanBeCanceled)
            {
                maybeJoinedToken = second;
                return default;
            }
            if (!second.CanBeCanceled)
            {
                maybeJoinedToken = first;
                return default;
            }
            if (first.IsCancelationRequested | second.IsCancelationRequested)
            {
                maybeJoinedToken = CancelationToken.Canceled();
                return default;
            }
            var source = CancelationSource.New(first, second);
            maybeJoinedToken = source.Token;
            return new MaybeJoinedCancelationSource(source);
        }

#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal readonly struct MaybeJoinedCancelationSource: IDisposable
        {
            private readonly CancelationSource _source;

            [MethodImpl(InlineOption)]
            public MaybeJoinedCancelationSource(CancelationSource source)
            {
                _source = source;
            }

            [MethodImpl(InlineOption)]
            public void Dispose()
            {
                if (_source != default)
                {
                    _source.Dispose();
                }
            }
        }

        internal static void SetOrAdd<T>(this IList<T> list, in T value, int index)
        {
            if (index < list.Count)
            {
                list[index] = value;
            }
            else
            {
                list.Add(value);
            }
        }

        internal static void MaybeShrink<T>(this IList<T> list, int expectedCount)
        {
            int listCount = list.Count;
            while (listCount > expectedCount)
            {
                list.RemoveAt(--listCount);
            }
        }

        // SpinWait.SpinOnce(int sleep1Threshold) API was added in netcoreapp3.0. We just route it to SpinOnce() for older runtimes.
#if !NETCOREAPP3_0_OR_GREATER
        [MethodImpl(InlineOption)]
        internal static void SpinOnce(this ref SpinWait spinner, int sleep1Threshold)
            => spinner.SpinOnce();
#endif

        [MethodImpl(InlineOption)]
        internal static void ClearReferences<T>(ref T location)
        {
#if NETSTANDARD2_1_OR_GREATER || UNITY_2021_2_OR_NEWER || NETCOREAPP2_0_OR_GREATER
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
#endif
            {
                location = default;
            }
        }

        [MethodImpl(InlineOption)]
        internal static void ClearReferences<T>(T[] array, int index, int length)
        {
#if NETSTANDARD2_1_OR_GREATER || UNITY_2021_2_OR_NEWER || NETCOREAPP2_0_OR_GREATER
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
#endif
            {
                Array.Clear(array, index, length);
            }
        }

#if NETCOREAPP
        [MethodImpl(InlineOption)]
        internal static AsyncFlowControl SuppressExecutionContextFlow()
            => ExecutionContext.SuppressFlow();
#else
        // .Net Framework throws if ExecutionContext.SuppressFlow() is called recursively, so we need to check if it's already suppressed.
        [MethodImpl(InlineOption)]
        internal static WrappedAsyncFlowControl SuppressExecutionContextFlow()
            => ExecutionContext.IsFlowSuppressed() ? default : new WrappedAsyncFlowControl(ExecutionContext.SuppressFlow());

#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal readonly struct WrappedAsyncFlowControl : IDisposable
        {
            private readonly AsyncFlowControl _asyncFlowControl;

            [MethodImpl(InlineOption)]
            public WrappedAsyncFlowControl(AsyncFlowControl asyncFlowControl)
            {
                _asyncFlowControl = asyncFlowControl;
            }

            [MethodImpl(InlineOption)]
            public void Dispose()
            {
                if (_asyncFlowControl != default)
                {
                    _asyncFlowControl.Dispose();
                }
            }
        }
#endif
    } // class Internal
} // namespace Proto.Promises