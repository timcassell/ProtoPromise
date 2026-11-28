using NUnit.Framework;
using Proto.Promises;
using System.Collections.Generic;

namespace ProtoPromise.Tests
{
    // Records what is reported to the UncaughtRejectionHandler while it's in use.
    public sealed class ReportRecorder : System.IDisposable
    {
        private readonly System.Action<UnhandledException> _previousHandler = Promise.Config.UncaughtRejectionHandler;
        private readonly List<UnhandledException> _reported = new List<UnhandledException>();

        public ReportRecorder()
        {
            Promise.Config.UncaughtRejectionHandler = ex =>
            {
#if PROTO_PROMISE_DEVELOPER_MODE
                // Developer mode wraps the report in an exception that is traced where it was reported.
                ex = (UnhandledException) ex.InnerException;
#endif
                lock (_reported)
                {
                    _reported.Add(ex);
                }
            };
        }

        // Returns the reports, and clears them.
        public UnhandledException[] TakeReports()
        {
            lock (_reported)
            {
                var reports = _reported.ToArray();
                _reported.Clear();
                return reports;
            }
        }

        // Asserts that the value was reported the number of times, and nothing else was reported.
        public void AssertReported(object expected, int count)
        {
            var reports = TakeReports();
            Assert.AreEqual(count, reports.Length, string.Join("\n", System.Linq.Enumerable.Select(reports, e => e.ToString())));
            foreach (var report in reports)
            {
                Assert.AreSame(expected, report.Value);
            }
        }

        public void Dispose()
            => Promise.Config.UncaughtRejectionHandler = _previousHandler;
    }
}
