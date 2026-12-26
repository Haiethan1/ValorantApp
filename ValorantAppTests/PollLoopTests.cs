using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    public class PollLoopTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [TestMethod]
        public async Task HungTick_FiresWatchdogAndBecomesUnhealthy()
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loop = new PollLoop(NullLogger<BaseValorantProgram>.Instance, async _ => { entered.TrySetResult(); await release.Task; });
            Assert.IsTrue(loop.IsPollHealthy(TimeSpan.Zero));
            Assert.AreEqual(0d, loop.SecondsSinceLastTick());
            using var stop = new CancellationTokenSource();
            loop.StartWatchdog(TimeSpan.FromMilliseconds(300), () => stalled.TrySetResult());
            Task running = loop.PollLoopAsync(TimeSpan.Zero, stop.Token);
            try
            {
                await entered.Task.WaitAsync(Timeout);
                await stalled.Task.WaitAsync(Timeout);
                Assert.IsFalse(loop.IsPollHealthy(TimeSpan.FromMilliseconds(150)));
            }
            finally
            {
                loop.StopWatchdog();
                stop.Cancel();
                release.TrySetResult();
                await running.WaitAsync(Timeout);
            }
        }

        [TestMethod]
        public async Task ProgressDuringLongTick_KeepsWatchdogQuiet()
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loop = new PollLoop(NullLogger<BaseValorantProgram>.Instance, async _ => { entered.TrySetResult(); await release.Task; });
            using var stop = new CancellationTokenSource();
            loop.StartWatchdog(TimeSpan.FromSeconds(1), () => stalled.TrySetResult());
            Task running = loop.PollLoopAsync(TimeSpan.Zero, stop.Token);
            try
            {
                await entered.Task.WaitAsync(Timeout);
                for (int i = 0; i < 15; i++)
                {
                    await Task.Delay(100);
                    loop.RecordProgress();
                }
                Assert.IsFalse(stalled.Task.IsCompleted);
                Assert.IsTrue(loop.IsPollHealthy(TimeSpan.FromSeconds(1)));
            }
            finally
            {
                loop.StopWatchdog();
                stop.Cancel();
                release.TrySetResult();
                await running.WaitAsync(Timeout);
            }
        }

        [TestMethod]
        public async Task ThrowingTick_IsLoggedAndLoopContinuesUntilCancelled()
        {
            var logger = new Mock<ILogger<BaseValorantProgram>>();
            var secondTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int count = 0;
            var loop = new PollLoop(logger.Object, _ =>
            {
                if (Interlocked.Increment(ref count) == 1) throw new InvalidOperationException("tick failed");
                secondTick.TrySetResult();
                return Task.CompletedTask;
            });
            loop.SetInterval(TimeSpan.FromMilliseconds(20));
            using var stop = new CancellationTokenSource();
            loop.StartWatchdog(TimeSpan.FromSeconds(5), () => secondTick.TrySetException(new Exception("watchdog fired")));
            Task running = loop.PollLoopAsync(TimeSpan.Zero, stop.Token);
            try
            {
                await secondTick.Task.WaitAsync(Timeout);
                logger.Verify(x => x.Log(LogLevel.Error, It.IsAny<EventId>(), It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("Error: SendScheduledMessageTimer - tick failed")), It.IsAny<InvalidOperationException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
            }
            finally
            {
                loop.StopWatchdog();
                stop.Cancel();
                await running.WaitAsync(Timeout);
            }
        }

        [TestMethod]
        public async Task Deadline_CancelsLinkedToken()
        {
            var loop = new PollLoop(NullLogger<BaseValorantProgram>.Instance, _ => Task.CompletedTask) { TickDeadline = TimeSpan.FromMilliseconds(50) };
            using var parent = new CancellationTokenSource();
            using var deadline = loop.CreateDeadline(parent.Token);
            await Task.Delay(Timeout, deadline.Token).ContinueWith(_ => { });
            Assert.IsTrue(deadline.IsCancellationRequested);
            Assert.IsFalse(parent.IsCancellationRequested);
        }
    }
}
