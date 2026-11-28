#if PROTO_PROMISE_DEBUG_ENABLE || (!PROTO_PROMISE_DEBUG_DISABLE && DEBUG)
#define PROMISE_DEBUG
#else
#undef PROMISE_DEBUG
#endif

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Proto.Promises
{
    partial class Internal
    {
        partial class PromiseRefBase
        {
            [MethodImpl(InlineOption)]
            internal void GetResultForAwaiterVoid(short promiseId)
            {
                ValidateId(promiseId, this);
                MaybeDispose();
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal ExceptionDispatchInfo GetExceptionDispatchInfo(Promise.State state, short promiseId)
            {
                ValidateId(promiseId, this);
                if (state == Promise.State.Canceled)
                {
                    MaybeDispose();
                    throw Promise.CancelException();
                }
                if (state == Promise.State.Rejected)
                {
                    SuppressRejection = true;
                    var exceptionDispatchInfo = RejectContainer.GetExceptionDispatchInfo();
                    MaybeDispose();
                    return exceptionDispatchInfo;
                }
                throw new InvalidOperationException("PromiseAwaiter.GetResult() is only valid when the promise is completed.", GetFormattedStacktrace());
            }

            [MethodImpl(InlineOption)]
            internal void OnCompleted(Action continuation, short promiseId)
                => HookupNewWaiter(promiseId, AwaiterContinuer.GetOrCreate(continuation));

            internal void OnCompleted(Action continuation, SynchronizationContext context, short promiseId)
            {
                var continuer = ConfiguredAsyncGenericContinuer.GetOrCreate(continuation, context);

                // The same as HookupNewWaiter, except that if this already completed, the continuation doesn't capture where it was scheduled (see ConfiguredAsyncGenericContinuer.HandleAfterCompleted).
                try
                {
                    PromiseRefBase promiseSingleAwait = AddWaiter(promiseId, continuer, out var previousWaiter);
                    if (previousWaiter != PendingAwaitSentinel.s_instance)
                    {
                        VerifyAndHandleCompletedContinuer(continuer, promiseSingleAwait);
                    }
                }
                catch (InvalidOperationException)
                {
                    // We're already throwing InvalidOperationException here, so we don't want the waiter object to also add exceptions from its finalizer.
                    Discard(continuer);
                    throw;
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void VerifyAndHandleCompletedContinuer(ConfiguredAsyncGenericContinuer continuer, PromiseRefBase promiseSingleAwait)
            {
                VerifyCompletedAwait(promiseSingleAwait);
                continuer.HandleAfterCompleted();
            }

            [MethodImpl(InlineOption)]
            internal Promise.ResultContainer GetResultContainerAndMaybeDispose(short promiseId)
            {
                if (promiseId != Id | State == Promise.State.Pending)
                {
                    ValidateId(promiseId, this);
                    throw new InvalidOperationException("PromiseAwaiter.GetResult() is only valid when the promise is completed.", GetFormattedStacktrace());
                }
                return GetResultContainerAndMaybeDispose();
            }

            [MethodImpl(InlineOption)]
            internal Promise.ResultContainer GetResultContainerAndMaybeDispose()
            {
                var resultContainer = new Promise.ResultContainer(RejectContainer, State);
                SuppressRejection = true;
                MaybeDispose();
                return resultContainer;
            }

            partial class PromiseRef<TResult>
            {
                [MethodImpl(InlineOption)]
                internal TResult GetResultForAwaiter(short promiseId)
                {
                    ValidateId(promiseId, this);
                    return GetResultAndMaybeDispose();
                }

                [MethodImpl(InlineOption)]
                internal TResult GetResultAndMaybeDispose()
                {
                    TResult result = _result;
                    MaybeDispose();
                    return result;
                }

                [MethodImpl(InlineOption)]
                new internal Promise<TResult>.ResultContainer GetResultContainerAndMaybeDispose(short promiseId)
                {
                    if (promiseId != Id | State == Promise.State.Pending)
                    {
                        ValidateId(promiseId, this);
                        throw new InvalidOperationException("PromiseAwaiter.GetResult() is only valid when the promise is completed.", GetFormattedStacktrace());
                    }
                    return GetResultContainerAndMaybeDispose();
                }

                [MethodImpl(InlineOption)]
                new internal Promise<TResult>.ResultContainer GetResultContainerAndMaybeDispose()
                {
                    var resultContainer = new Promise<TResult>.ResultContainer(_result, RejectContainer, State);
                    SuppressRejection = true;
                    MaybeDispose();
                    return resultContainer;
                }
            }

#if !PROTO_PROMISE_DEVELOPER_MODE
            [DebuggerNonUserCode, StackTraceHidden]
#endif
            private sealed class AwaiterContinuer : HandleablePromiseBase, IAwaitWaiter
            {
                private Action _continuation;

                private AwaiterContinuer() { }

                [MethodImpl(InlineOption)]
                private static AwaiterContinuer GetOrCreate()
                {
                    var obj = ObjectPool.TryTakeOrInvalid<AwaiterContinuer>();
                    return obj == InvalidAwaitSentinel.s_instance
                        ? new AwaiterContinuer()
                        : obj.UnsafeAs<AwaiterContinuer>();
                }

                [MethodImpl(InlineOption)]
                internal static AwaiterContinuer GetOrCreate(Action continuation)
                {
                    var continuer = GetOrCreate();
                    continuer._next = null;
                    continuer._continuation = continuation;
                    return continuer;
                }

                [MethodImpl(InlineOption)]
                private void Dispose()
                {
                    _continuation = null;
                    ObjectPool.MaybeRepool(this);
                }

                // The awaiting function (e.g. an async Task function) isn't traced, so this doesn't capture where it awaited, the same as an async Promise function
                // without await traces (see Promise.Config.AwaitTracesEnabled). What completed the promise is already on its stack.
                internal override void Handle(PromiseRefBase handler, Promise.State state)
                {
                    ThrowIfInPool(this);
                    handler.SetCompletionState(state);
                    var callback = _continuation;
#if !PROMISE_DEBUG
                    Dispose();
#endif
                    try
                    {
                        callback.Invoke();
                    }
                    catch (Exception e)
                    {
                        // This should never hit if the `await` keyword is used, but a user manually subscribing to OnCompleted could throw.
                        ReportCaughtException(e, this);
                    }
#if PROMISE_DEBUG
                    Dispose();
#endif
                }
            }
        }

        internal interface IPromiseAwareAwaiter
        {
            void AwaitOnCompletedInternal(PromiseRefBase asyncPromiseRef);
        }

        // A waiter that continues an await (an async Promise function, or the continuation from an awaiter's OnCompleted). If the promise already completed,
        // it's scheduled where it awaited, which isn't captured (see ConfiguredPromise.ScheduleContinuationOnContextWhenHookedUp).
        internal interface IAwaitWaiter { }

        // A foreign awaiter's OnCompleted is the user's code, called from the library's code (the async method builder), so its exception must not escape into it.
        // Instead, we report it and continue as if it scheduled the continuation, the same way the BCL's async method builders do (Task.ThrowAsync).
        // The async function is not resumed.
        internal static void AwaitOnCompletedForeign<TAwaiter>(ref TAwaiter awaiter, Action continuation)
            where TAwaiter : INotifyCompletion
        {
            try
            {
                awaiter.OnCompleted(continuation);
            }
            catch (Exception e)
            {
                // The trace is where the async function awaited, which is still on the stack.
                ReportUnhandledValue(e, Diagnostics.CausalityTrace.CaptureInternal());
            }
        }

        // See AwaitOnCompletedForeign.
        internal static void AwaitUnsafeOnCompletedForeign<TAwaiter>(ref TAwaiter awaiter, Action continuation)
            where TAwaiter : ICriticalNotifyCompletion
        {
            try
            {
                awaiter.UnsafeOnCompleted(continuation);
            }
            catch (Exception e)
            {
                ReportUnhandledValue(e, Diagnostics.CausalityTrace.CaptureInternal());
            }
        }

#if !NETCOREAPP
        // Override AwaitOnCompleted implementation to prevent boxing in Unity.
#if UNITY_2021_2_OR_NEWER || NETSTANDARD2_1_OR_GREATER // Even though CIL has always had function pointers, Unity did not properly support the CIL instructions until C# 9/ .Net Standard 2.1 support was added.
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal unsafe static class AwaitOverrider<TAwaiter> where TAwaiter : INotifyCompletion
        {
            internal static delegate*<ref TAwaiter, PromiseRefBase, Action, void> s_awaitFunc = &DefaultAwaitOnCompleted;

            [MethodImpl(InlineOption)]
            private static void DefaultAwaitOnCompleted(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
                => AwaitOnCompletedForeign(ref awaiter, continuation);

            [MethodImpl(InlineOption)]
            internal static void AwaitOnCompleted(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
                // We call the function without a branch. If the awaiter is not a known awaiter type, the default function will be called.
                => s_awaitFunc(ref awaiter, asyncPromiseRef, continuation);
        }
        
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal unsafe static class CriticalAwaitOverrider<TAwaiter> where TAwaiter : ICriticalNotifyCompletion
        {
            internal static delegate*<ref TAwaiter, PromiseRefBase, Action, void> s_awaitFunc = &DefaultAwaitOnCompleted;

            [MethodImpl(InlineOption)]
            private static void DefaultAwaitOnCompleted(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
                => AwaitUnsafeOnCompletedForeign(ref awaiter, continuation);

            [MethodImpl(InlineOption)]
            internal static void AwaitOnCompleted(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
                // We call the function without a branch. If the awaiter is not a known awaiter type, the default function will be called.
                => s_awaitFunc(ref awaiter, asyncPromiseRef, continuation);
        }
        
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal unsafe static class AwaitOverriderImpl<TAwaiter> where TAwaiter : struct, ICriticalNotifyCompletion, IPromiseAwareAwaiter
        {
            [MethodImpl(InlineOption)]
            internal static void Create()
            {
                // This is called multiple times in IL2CPP, but we don't need a null check since the function pointer doesn't allocate.
                AwaitOverrider<TAwaiter>.s_awaitFunc = &AwaitOnCompletedOverride;
                CriticalAwaitOverrider<TAwaiter>.s_awaitFunc = &AwaitOnCompletedOverride;
            }

            [MethodImpl(InlineOption)]
            private static void AwaitOnCompletedOverride(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
                => awaiter.AwaitOnCompletedInternal(asyncPromiseRef);
        }
#else // UNITY_2021_2_OR_NEWER || NETSTANDARD2_1_OR_GREATER
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal abstract class AwaitOverrider<TAwaiter> where TAwaiter : INotifyCompletion
        {
            internal static AwaitOverrider<TAwaiter> s_awaitOverrider;

            [MethodImpl(InlineOption)]
            internal static void AwaitOnCompleted(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
            {
                if (s_awaitOverrider != null)
                {
                    s_awaitOverrider.AwaitOnCompletedVirt(ref awaiter, asyncPromiseRef);
                }
                else
                {
                    AwaitOnCompletedForeign(ref awaiter, continuation);
                }
            }

            internal abstract void AwaitOnCompletedVirt(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef);
        }

#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal static class CriticalAwaitOverrider<TAwaiter> where TAwaiter : ICriticalNotifyCompletion
        {
            [MethodImpl(InlineOption)]
            internal static void AwaitOnCompleted(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef, Action continuation)
            {
                if (AwaitOverrider<TAwaiter>.s_awaitOverrider != null)
                {
                    AwaitOverrider<TAwaiter>.s_awaitOverrider.AwaitOnCompletedVirt(ref awaiter, asyncPromiseRef);
                }
                else
                {
                    AwaitUnsafeOnCompletedForeign(ref awaiter, continuation);
                }
            }
        }
        
#if !PROTO_PROMISE_DEVELOPER_MODE
        [DebuggerNonUserCode, StackTraceHidden]
#endif
        internal sealed class AwaitOverriderImpl<TAwaiter> : AwaitOverrider<TAwaiter> where TAwaiter : struct, ICriticalNotifyCompletion, IPromiseAwareAwaiter
        {
            [MethodImpl(InlineOption)]
            internal static void Create()
            {
#if ENABLE_IL2CPP // This is called multiple times in IL2CPP, so check for null.
                if (s_awaitOverrider == null)
#endif
                {
                    s_awaitOverrider = new AwaitOverriderImpl<TAwaiter>();
                }
            }

            [MethodImpl(InlineOption)]
            internal override void AwaitOnCompletedVirt(ref TAwaiter awaiter, PromiseRefBase asyncPromiseRef)
            {
                awaiter.AwaitOnCompletedInternal(asyncPromiseRef);
            }
        }
#endif // UNITY_2021_2_OR_NEWER || NETSTANDARD2_1_OR_GREATER
#endif // !NETCOREAPP

        [MethodImpl(InlineOption)]
        internal static void ValidateId(short promiseId, PromiseRefBase _ref)
        {
            if (promiseId != _ref.Id)
            {
                ThrowInvalidAwait();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowInvalidAwait()
        {
            throw new InvalidOperationException("Cannot await a forgotten promise or a non-preserved promise more than once.", GetFormattedStacktrace());
        }
    } // class Internal
} // namespace Proto.Promises