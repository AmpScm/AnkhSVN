using System;
using System.Threading;
using Ankh.Scc;
using Ankh.UI;
using NUnit.Framework;

namespace AnkhSvn_UnitTestProject.PendingChanges
{
    [TestFixture]
    public class BatchStartedEventArgsTests
    {
        sealed class WaitService : IAnkhThreadedWaitService, IAnkhThreadedWaitDialog
        {
            public int Starts;
            public int Updates;
            public int Ends;

            public IAnkhThreadedWaitDialog Start(string caption, string message)
            {
                Starts++;
                return this;
            }

            public void Tick()
            {
                Updates++;
            }

            public void Dispose()
            {
                Ends++;
            }
        }

        [Test]
        public void FastBatchDoesNotStartWaitDialog()
        {
            var service = new WaitService();
            bool disposed = false;

            using (var batch = new BatchStartedEventArgs(service))
            {
                batch.Disposers += () => disposed = true;
                for (int i = 0; i < 256; i++)
                    batch.Tick();
            }

            Assert.That(service.Starts, Is.Zero);
            Assert.That(service.Ends, Is.Zero);
            Assert.That(disposed, Is.True);
        }

        [Test]
        public void SlowBatchStartsWaitDialogOnceAndClosesIt()
        {
            var service = new WaitService();

            using (var batch = new BatchStartedEventArgs(service))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(2100));
                batch.Tick();
                Assert.That(service.Starts, Is.EqualTo(1));

                for (int i = 1; i < 256; i++)
                    batch.Tick();

                Assert.That(service.Starts, Is.EqualTo(1));
                Assert.That(service.Updates, Is.EqualTo(1));
            }

            Assert.That(service.Ends, Is.EqualTo(1));
        }
    }
}
