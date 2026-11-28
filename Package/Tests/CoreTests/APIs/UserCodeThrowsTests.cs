#if PROTO_PROMISE_DEBUG_ENABLE || (!PROTO_PROMISE_DEBUG_DISABLE && DEBUG)
#define PROMISE_DEBUG
#else
#undef PROMISE_DEBUG
#endif

using NUnit.Framework;
using Proto.Promises;
using Proto.Promises.Linq;
using Proto.Timers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ProtoPromise.Tests.APIs
{
    // Tests that an exception that the user's code throws when the library calls it doesn't escape into the library's code, or leave it in an invalid state.
    public class UserCodeThrowsTests
    {
        [SetUp]
        public void Setup()
        {
            TestHelper.Setup();
        }

        [TearDown]
        public void Teardown()
        {
            TestHelper.Cleanup();
        }

        private sealed class ToStringThrows
        {
            private readonly System.Exception _exception;

            internal ToStringThrows(System.Exception exception)
            {
                _exception = exception;
            }

            public override string ToString()
                => throw _exception;
        }

        private sealed class ExceptionWhoseToStringThrows : System.Exception
        {
            internal ExceptionWhoseToStringThrows() : base("ExceptionWhoseToStringThrows message") { }

            public override string ToString()
                => throw new System.InvalidOperationException("ExceptionWhoseToStringThrows.ToString");
        }

        [Test]
        public void RejectedValueWhoseToStringThrows_IsReportedWithAMessageThatSaysSoWithTheExceptionDetails()
        {
            using (var reports = new ReportRecorder())
            {
                var value = new ToStringThrows(new System.InvalidOperationException("ToString's message"));
                Promise.Rejected(value).Forget();

                var report = reports.TakeReports().Single();
                Assert.AreSame(value, report.Value);
                StringAssert.Contains("ToString threw", report.Message);
                StringAssert.Contains(typeof(System.InvalidOperationException).ToString(), report.Message);
                StringAssert.Contains("ToString's message", report.Message);
            }
        }

        [Test]
        public void RejectedValueWhoseToStringThrowsAnExceptionWhoseToStringThrows_IsReportedWithTheExceptionType()
        {
            using (var reports = new ReportRecorder())
            {
                var value = new ToStringThrows(new ExceptionWhoseToStringThrows());
                Promise.Rejected(value).Forget();

                var report = reports.TakeReports().Single();
                Assert.AreSame(value, report.Value);
                StringAssert.Contains("ToString threw", report.Message);
                StringAssert.Contains(typeof(ExceptionWhoseToStringThrows).ToString(), report.Message);
            }
        }

        [Test]
        public void AwaitRejectedValueWhoseToStringThrows_ThrowsAnUnhandledExceptionWithIt()
        {
            var value = new ToStringThrows(new System.InvalidOperationException("ToString's message"));
            UnhandledException caught = null;

            async Promise Func()
            {
                try
                {
                    await Promise.Rejected(value);
                }
                catch (UnhandledException e)
                {
                    caught = e;
                }
            }

            Func().Forget();
            Assert.IsNotNull(caught);
            Assert.AreSame(value, caught.Value);
        }

        // A timer factory whose timers are invoked manually, and whose methods throw when they're set to.
        private sealed class ThrowingTimerFactory : TimerFactory, ITimerSource
        {
            internal readonly System.Exception _exception = new System.InvalidOperationException("Timer");
            internal bool _createThrows;
            internal bool _changeThrows;
            internal bool _disposeThrows;
            internal bool _disposeRejects;
            internal int _disposeCount;
            private TimerCallback _callback;
            private object _state;

            public override Proto.Timers.Timer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
            {
                if (_createThrows)
                {
                    throw _exception;
                }
                _callback = callback;
                _state = state;
                return new Proto.Timers.Timer(this, 0);
            }

            void ITimerSource.Change(TimeSpan dueTime, TimeSpan period, int token)
            {
                if (_changeThrows)
                {
                    throw _exception;
                }
            }

            Promise ITimerSource.DisposeAsync(int token)
            {
                ++_disposeCount;
                _callback = null;
                _state = null;
                if (_disposeThrows)
                {
                    throw _exception;
                }
                return _disposeRejects ? Promise.Rejected(_exception) : Promise.Resolved();
            }

            internal void Invoke()
            {
                var callback = _callback;
                var state = _state;
                callback.Invoke(state);
            }
        }

        [Test]
        public void Delay_TimerDisposeAsyncThrows_ItIsReportedAndThePromiseResolves(
            [Values] bool withCancelationToken)
        {
            using (var reports = new ReportRecorder())
            {
                var factory = new ThrowingTimerFactory { _disposeThrows = true };
                var cancelationSource = CancelationSource.New();
                bool isResolved = false;
                (withCancelationToken
                    ? Promise.Delay(TimeSpan.FromSeconds(1), factory, cancelationSource.Token)
                    : Promise.Delay(TimeSpan.FromSeconds(1), factory))
                    .Then(() => isResolved = true)
                    .Forget();

                factory.Invoke();
                Assert.IsTrue(isResolved);
                reports.AssertReported(factory._exception, 1);
                cancelationSource.Dispose();
            }
        }

        [Test]
        public void DelayCanceled_TimerDisposeAsyncThrows_ItIsReportedAndThePromiseIsCanceled()
        {
            using (var reports = new ReportRecorder())
            {
                var factory = new ThrowingTimerFactory { _disposeThrows = true };
                var cancelationSource = CancelationSource.New();
                bool isCanceled = false;
                Promise.Delay(TimeSpan.FromSeconds(1), factory, cancelationSource.Token)
                    .CatchCancelation(() => isCanceled = true)
                    .Forget();

                cancelationSource.Cancel();
                Assert.IsTrue(isCanceled);
                reports.AssertReported(factory._exception, 1);
                cancelationSource.Dispose();
            }
        }

        public enum TimerApi
        {
            Delay,
            DelayWithCancelation,
            WaitAsync,
            WaitAsyncWithCancelation,
            CancelationSourceNew
        }

        [Test]
        public void CreateTimerThrows_ItIsThrownAndNothingIsLeaked(
            [Values] TimerApi api)
        {
            var factory = new ThrowingTimerFactory { _createThrows = true };
            var cancelationSource = CancelationSource.New();
            var deferred = Promise.NewDeferred();
            var timeout = TimeSpan.FromSeconds(1);

            var thrown = Assert.Throws<System.InvalidOperationException>(() =>
            {
                switch (api)
                {
                    case TimerApi.Delay:
                        Promise.Delay(timeout, factory).Forget();
                        break;
                    case TimerApi.DelayWithCancelation:
                        Promise.Delay(timeout, factory, cancelationSource.Token).Forget();
                        break;
                    case TimerApi.WaitAsync:
                        deferred.Promise.WaitAsync(timeout, factory).Forget();
                        break;
                    case TimerApi.WaitAsyncWithCancelation:
                        deferred.Promise.WaitAsync(timeout, factory, cancelationSource.Token).Forget();
                        break;
                    default:
                        CancelationSource.New(timeout, factory).Dispose();
                        break;
                }
            });
            Assert.AreSame(factory._exception, thrown);

            // The promise that WaitAsync was called on wasn't consumed.
            deferred.Promise.Forget();
            deferred.Resolve();
            cancelationSource.Dispose();
        }

        [Test]
        public void CancelAfter_DefaultTimerFactoryCreateTimerThrows_ItIsThrownAndCancelAfterStillWorks()
        {
            var previousFactory = Promise.Config.DefaultTimerFactory;
            var factory = new ThrowingTimerFactory { _createThrows = true };
            Promise.Config.DefaultTimerFactory = factory;
            try
            {
                var cancelationSource = CancelationSource.New();
                var thrown = Assert.Throws<System.InvalidOperationException>(() => cancelationSource.CancelAfter(TimeSpan.FromSeconds(1)));
                Assert.AreSame(factory._exception, thrown);

                // The source isn't left changing its timer, which would ignore CancelAfter.
                factory._createThrows = false;
                cancelationSource.CancelAfter(TimeSpan.FromSeconds(1));
                factory.Invoke();
                Assert.IsTrue(cancelationSource.IsCancelationRequested);
                cancelationSource.Dispose();
                Assert.AreEqual(1, factory._disposeCount);
            }
            finally
            {
                Promise.Config.DefaultTimerFactory = previousFactory;
            }
        }

        [Test]
        public void CancelAfter_TimerChangeThrows_ItIsThrownAndCancelAfterStillWorks()
        {
            var factory = new ThrowingTimerFactory();
            var cancelationSource = CancelationSource.New(TimeSpan.FromSeconds(1), factory);
            factory._changeThrows = true;

            var thrown = Assert.Throws<System.InvalidOperationException>(() => cancelationSource.CancelAfter(TimeSpan.FromSeconds(2)));
            Assert.AreSame(factory._exception, thrown);
            // The source isn't left changing its timer, which would ignore CancelAfter.
            thrown = Assert.Throws<System.InvalidOperationException>(() => cancelationSource.CancelAfter(TimeSpan.FromSeconds(2)));
            Assert.AreSame(factory._exception, thrown);

            factory._changeThrows = false;
            cancelationSource.CancelAfter(TimeSpan.FromSeconds(2));
            cancelationSource.Dispose();
            Assert.AreEqual(1, factory._disposeCount);
        }

        [Test]
        public void CancelationSourceDispose_TimerDisposeAsyncThrows_ItIsReported()
        {
            using (var reports = new ReportRecorder())
            {
                var factory = new ThrowingTimerFactory { _disposeThrows = true };
                var cancelationSource = CancelationSource.New(TimeSpan.FromSeconds(1), factory);

                cancelationSource.Dispose();
                reports.AssertReported(factory._exception, 1);
            }
        }

        // A time provider whose timers are invoked manually, and whose methods throw when they're set to.
        private sealed class ThrowingTimeProvider : TimeProvider
        {
            internal readonly System.Exception _exception = new System.InvalidOperationException("TimeProvider");
            internal bool _getTimestampThrows;
            internal bool _changeThrows;
            internal ManualTimer _timer;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp()
            {
                if (_getTimestampThrows)
                {
                    throw _exception;
                }
                return 0;
            }

            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
                => _timer = new ManualTimer(this, callback, state);

            internal sealed class ManualTimer : ITimer
            {
                private readonly ThrowingTimeProvider _timeProvider;
                private readonly TimerCallback _callback;
                private readonly object _state;
                internal bool _isDisposed;

                internal ManualTimer(ThrowingTimeProvider timeProvider, TimerCallback callback, object state)
                {
                    _timeProvider = timeProvider;
                    _callback = callback;
                    _state = state;
                }

                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    if (_timeProvider._changeThrows)
                    {
                        throw _timeProvider._exception;
                    }
                    return true;
                }

                public void Dispose()
                    => _isDisposed = true;

#if UNITY_2021_2_OR_NEWER || !UNITY_2018_3_OR_NEWER
                public System.Threading.Tasks.ValueTask DisposeAsync()
                {
                    Dispose();
                    return default;
                }
#endif

                internal void Invoke()
                    => _callback.Invoke(_state);
            }
        }

        [Test]
        public void TimerFromTimeProvider_TimeProviderThrowsWhenTheTimerFires_ItIsReportedAndTheCallbackIsInvoked(
            [Values] bool changeThrows)
        {
            using (var reports = new ReportRecorder())
            {
                var timeProvider = new ThrowingTimeProvider();
                var factory = TimerFactory.FromTimeProvider(timeProvider);
                bool isInvoked = false;
                var timer = factory.CreateTimer(_ => isInvoked = true, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

                // The due time hasn't elapsed, so the timer is changed to the rest of it, which throws (or getting the elapsed time throws).
                timeProvider._changeThrows = changeThrows;
                timeProvider._getTimestampThrows = !changeThrows;
                timeProvider._timer.Invoke();
                Assert.IsTrue(isInvoked);
                reports.AssertReported(timeProvider._exception, 1);

                timeProvider._changeThrows = false;
                timer.DisposeAsync().Forget();
                reports.AssertReported(timeProvider._exception, 0);
            }
        }

        [Test]
        public void TimerFromTimeProvider_ChangeThrowsWhenTheTimerIsDisposed_ItIsReportedAndTheTimerIsDisposed()
        {
            using (var reports = new ReportRecorder())
            {
                var timeProvider = new ThrowingTimeProvider();
                var factory = TimerFactory.FromTimeProvider(timeProvider);
                var timer = factory.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

                timeProvider._changeThrows = true;
                timeProvider._getTimestampThrows = true;
                bool isDisposed = false;
                timer.DisposeAsync()
                    .Then(() => isDisposed = true)
                    .Forget();
                Assert.IsTrue(isDisposed);
                // The underlying timer may still be running, so it's disposed.
                Assert.IsTrue(timeProvider._timer._isDisposed);
                reports.AssertReported(timeProvider._exception, 1);
            }
        }

        [Test]
        public void TimerFromTimeProvider_TimeProviderThrowsWhenTheTimerIsCreated_ItIsThrownAndTheFactoryStillWorks(
            [Values] bool changeThrows)
        {
            var timeProvider = new ThrowingTimeProvider();
            var factory = TimerFactory.FromTimeProvider(timeProvider);
            timeProvider._changeThrows = changeThrows;
            timeProvider._getTimestampThrows = !changeThrows;

            var thrown = Assert.Throws<System.InvalidOperationException>(() => factory.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
            Assert.AreSame(timeProvider._exception, thrown);
            // If the underlying timer was changed, it may be running, so it's disposed.
            Assert.AreEqual(changeThrows, timeProvider._timer._isDisposed);

            timeProvider._changeThrows = false;
            timeProvider._getTimestampThrows = false;
            bool isInvoked = false;
            var timer = factory.CreateTimer(_ => isInvoked = true, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            timeProvider._timer.Invoke();
            Assert.IsTrue(isInvoked);
            timer.DisposeAsync().Forget();
        }

        [Test]
        public void TimeProviderFromTimerFactory_TimerChangeThrows_ItIsThrownAndTheTimerCanBeDisposed()
        {
            var factory = new ThrowingTimerFactory();
            var timer = factory.ToTimeProvider().CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            factory._changeThrows = true;

            var thrown = Assert.Throws<System.InvalidOperationException>(() => timer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan));
            Assert.AreSame(factory._exception, thrown);

            // The lock was exited, so disposing doesn't throw a LockRecursionException (or deadlock on another thread).
            timer.Dispose();
            Assert.AreEqual(1, factory._disposeCount);
        }

        [Test]
        public void TimeProviderFromTimerFactory_TimerDisposeAsyncThrowsOrIsRejected_ItIsReportedAndDisposeCompletes(
            [Values] bool disposeRejects)
        {
            using (var reports = new ReportRecorder())
            {
                var factory = new ThrowingTimerFactory();
                var timer = factory.ToTimeProvider().CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                factory._disposeThrows = !disposeRejects;
                factory._disposeRejects = disposeRejects;

#if UNITY_2021_2_OR_NEWER || !UNITY_2018_3_OR_NEWER
                var disposeTask = timer.DisposeAsync();
                Assert.IsTrue(disposeTask.IsCompletedSuccessfully);
#else
                timer.Dispose();
#endif
                reports.AssertReported(factory._exception, 1);
            }
        }

        [Test]
        public void AsyncEnumerableCreate_IteratorThrowsSynchronously_MoveNextAsyncCompletesWithItsException(
            [Values] bool isCanceled)
        {
            var exception = isCanceled ? (System.Exception) new System.OperationCanceledException() : new System.InvalidOperationException("Iterator");
            var enumerator = AsyncEnumerable<int>.Create((writer, cancelationToken) => throw exception).GetAsyncEnumerator();

            var state = Promise.State.Pending;
            object reason = null;
            enumerator.MoveNextAsync()
                .ContinueWith(result =>
                {
                    state = result.State;
                    reason = result.Reason;
                })
                .Forget();
            Assert.AreEqual(isCanceled ? Promise.State.Canceled : Promise.State.Rejected, state);
            if (!isCanceled)
            {
                Assert.AreSame(exception, reason);
            }

            // The enumerator isn't left with a pending MoveNextAsync, which would make DisposeAsync throw.
            bool isDisposed = false;
            enumerator.DisposeAsync()
                .Then(() => isDisposed = true)
                .Forget();
            Assert.IsTrue(isDisposed);
        }

        public enum EnumeratorThrows
        {
            MoveNext,
            Current,
            Dispose
        }

        // Yields the items, then throws from MoveNext, Current, or Dispose.
        private sealed class ThrowingEnumerator<T> : IEnumerator<T>
        {
            private readonly T[] _items;
            private readonly EnumeratorThrows _throws;
            private readonly System.Exception _exception;
            private int _index = -1;

            internal ThrowingEnumerator(T[] items, EnumeratorThrows throws, System.Exception exception)
            {
                _items = items;
                _throws = throws;
                _exception = exception;
            }

            public T Current
            {
                get
                {
                    if (_index == _items.Length)
                    {
                        throw _exception;
                    }
                    return _items[_index];
                }
            }

            object System.Collections.IEnumerator.Current => Current;

            public bool MoveNext()
            {
                ++_index;
                if (_index < _items.Length)
                {
                    return true;
                }
                if (_throws == EnumeratorThrows.MoveNext)
                {
                    throw _exception;
                }
                return _throws == EnumeratorThrows.Current;
            }

            public void Dispose()
            {
                if (_throws == EnumeratorThrows.Dispose)
                {
                    throw _exception;
                }
            }

            public void Reset()
                => throw new System.NotSupportedException();
        }

        public enum GroupApi
        {
            All,
            AllT,
            AllSettled,
            AllSettledT,
            Race,
            RaceT,
            First,
            FirstT,
            Each,
            EachT,
            Sequence
        }

        [Test]
        public void PromiseGroup_EnumeratorThrows_TheResultIsRejectedAndThePromisesAreReleased(
            [Values] GroupApi api,
            [Values] EnumeratorThrows throws,
            [Values(0, 1)] int pendingCount)
        {
            var exception = new System.InvalidOperationException("Enumerator");
            var deferred = Promise<int>.NewDeferred();
            var pending = pendingCount == 0 ? new Promise<int>[0] : new[] { deferred.Promise };
            Promise.State state = Promise.State.Pending;
            object reason = null;

            Promise ObserveT<T>(Promise<T> promise)
                => promise.ContinueWith(result =>
                {
                    state = result.State;
                    reason = result.Reason;
                });

            Promise Observe(Promise promise)
                => promise.ContinueWith(result =>
                {
                    state = result.State;
                    reason = result.Reason;
                });

            ThrowingEnumerator<Promise> VoidEnumerator()
                => new ThrowingEnumerator<Promise>(pending.Select(p => (Promise) p).ToArray(), throws, exception);

            ThrowingEnumerator<Promise<int>> IntEnumerator()
                => new ThrowingEnumerator<Promise<int>>(pending, throws, exception);

            Promise Run()
            {
                switch (api)
                {
                    case GroupApi.All:
                        return Observe(Promise.All(VoidEnumerator()));
                    case GroupApi.AllT:
                        return ObserveT(Promise<int>.All(IntEnumerator()));
                    case GroupApi.AllSettled:
                        return ObserveT(Promise.AllSettled(VoidEnumerator()));
                    case GroupApi.AllSettledT:
                        return ObserveT(Promise<int>.AllSettled(IntEnumerator()));
                    case GroupApi.Race:
                        return Observe(Promise.Race(VoidEnumerator()));
                    case GroupApi.RaceT:
                        return ObserveT(Promise<int>.Race(IntEnumerator()));
                    case GroupApi.First:
                        return Observe(Promise.First(VoidEnumerator()));
                    case GroupApi.FirstT:
                        return ObserveT(Promise<int>.First(IntEnumerator()));
                    case GroupApi.Each:
                    {
                        var enumerator = Promise.Each(VoidEnumerator()).GetAsyncEnumerator();
                        return ObserveT(enumerator.MoveNextAsync())
                            .Finally(enumerator, e => e.DisposeAsync().Forget());
                    }
                    case GroupApi.EachT:
                    {
                        var enumerator = Promise<int>.Each(IntEnumerator()).GetAsyncEnumerator();
                        return ObserveT(enumerator.MoveNextAsync())
                            .Finally(enumerator, e => e.DisposeAsync().Forget());
                    }
                    default:
                    {
                        var funcs = pending.Select(p => (Func<Promise>) (() => p)).ToArray();
                        return Observe(Promise.Sequence(new ThrowingEnumerator<Func<Promise>>(funcs, throws, exception)));
                    }
                }
            }

            if (pendingCount == 0 & throws == EnumeratorThrows.Dispose & api >= GroupApi.Race & api <= GroupApi.FirstT)
            {
                // The enumerator is empty, which is invalid for Race and First, so it still throws.
                Assert.Throws<EmptyArgumentException>(() => Run());
                deferred.Promise.Forget();
                deferred.Resolve(1);
                return;
            }

            Run().Forget();

            // The enumerator's exception doesn't escape into the caller, and the result is rejected with it.
            Assert.AreEqual(Promise.State.Rejected, state);
            Assert.AreSame(exception, reason);

            // The promises that the enumerator already returned complete normally, and are released.
            if (pendingCount == 0)
            {
                deferred.Promise.Forget();
            }
            deferred.Resolve(1);
        }
    }
}
