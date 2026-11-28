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
    }
}
