using NUnit.Framework;
using Proto.Promises;
using System.Collections.Generic;

namespace ProtoPromise.Tests
{
    // Records what the callbacks that are posted to it throw, by running them immediately.
    public sealed class ThrowRecordingContext : System.Threading.SynchronizationContext, System.IDisposable
    {
        private readonly System.Threading.SynchronizationContext _previousContext = Promise.Config.ForegroundContext;
        private readonly List<System.Exception> _thrown = new List<System.Exception>();

        public ThrowRecordingContext()
            => Promise.Config.ForegroundContext = this;

        public override void Post(System.Threading.SendOrPostCallback d, object state)
        {
            System.Exception thrown = null;
            try
            {
                d(state);
            }
            catch (System.Exception e)
            {
                thrown = e;
            }
            lock (_thrown)
            {
                _thrown.Add(thrown);
            }
        }

        // Asserts that each posted callback threw the exception.
        public void AssertThrown(System.Exception expected, int count)
        {
            System.Exception[] thrown;
            lock (_thrown)
            {
                thrown = _thrown.ToArray();
            }
            Assert.AreEqual(count, thrown.Length);
            foreach (var e in thrown)
            {
                Assert.IsNotNull(e);
                TestHelper.AssertRejection(expected, e);
            }
        }

        public void Dispose()
            => Promise.Config.ForegroundContext = _previousContext;
    }
}
