using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace ValorantApp.Valorant
{
    /// <summary>Runs poll ticks on a loop, and owns the tick deadline, the health check and the stall watchdog.</summary>
    internal class PollLoop
    {
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly Func<CancellationToken, Task> _tick;
        internal static readonly TimeSpan DefaultPollInitialDelay = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(0.5);
        private static readonly TimeSpan DefaultTickDeadline = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DefaultStallLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan HealthStallLimit = TimeSpan.FromMinutes(15);
        private TimeSpan _pollInterval = DefaultPollInterval;
        private long _lastTickFinished;
        private readonly ManualResetEventSlim _watchdogStop = new();
        internal TimeSpan TickDeadline { get; set; } = DefaultTickDeadline;

        internal PollLoop(ILogger<BaseValorantProgram> logger, Func<CancellationToken, Task> tick)
        {
            Logger = logger;
            _tick = tick;
        }

        internal void SetInterval(TimeSpan? interval) => _pollInterval = interval ?? DefaultPollInterval;

        internal void StartWatchdog(TimeSpan? stallLimit, Action? onStall)
        {
            _lastTickFinished = Stopwatch.GetTimestamp();
            new Thread(() => WatchPolling(stallLimit ?? DefaultStallLimit, onStall ?? ExitForRestart)) { IsBackground = true, Name = "PollWatchdog" }.Start();
        }

        internal void StopWatchdog() => _watchdogStop.Set();

        internal void RecordProgress() => Interlocked.Exchange(ref _lastTickFinished, Stopwatch.GetTimestamp());

        internal double SecondsSinceLastTick()
        {
            long last = Interlocked.Read(ref _lastTickFinished);
            return last == 0 ? 0 : Stopwatch.GetElapsedTime(last).TotalSeconds;
        }

        internal CancellationTokenSource CreateDeadline(CancellationToken cancellationToken)
        {
            CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TickDeadline);
            return deadline;
        }

        internal async Task PollLoopAsync(TimeSpan initialDelay, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(initialDelay, cancellationToken);
                while (true)
                {
                    await SendScheduledMessageTimer(cancellationToken);
                    // Not a PeriodicTimer: the interval runs from the end of a tick, so a slow tick doesn't bunch up HenrikDev calls.
                    await Task.Delay(_pollInterval, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        private async Task SendScheduledMessageTimer(CancellationToken cancellationToken)
        {
            try
            {
                await _tick(cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(SendScheduledMessageTimer)} - {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _lastTickFinished, Stopwatch.GetTimestamp());
            }
        }

        // A dedicated thread, not a Timer: timer callbacks need the thread pool, which a hang can exhaust.
        private void WatchPolling(TimeSpan stallLimit, Action onStall)
        {
            while (!_watchdogStop.Wait(stallLimit / 10))
            {
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastTickFinished)) < stallLimit)
                {
                    continue;
                }

                onStall();
                return;
            }
        }

        /// <summary>
        /// For the /healthz probe (#257). Unhealthy once no poll tick has finished within <paramref name="limit"/> (default 15 minutes,
        /// longer than the 10-minute watchdog so the watchdog acts first; this is the backstop if it dies). Healthy before Start.
        /// </summary>
        internal bool IsPollHealthy(TimeSpan? limit = null)
        {
            long last = Interlocked.Read(ref _lastTickFinished);
            return last == 0 || Stopwatch.GetElapsedTime(last) < (limit ?? HealthStallLimit);
        }

        // A non-zero exit makes systemd restart the bot (deploy/valorantapp.service: Restart=on-failure).
        private void ExitForRestart()
        {
            if (Debugger.IsAttached)
            {
                return; // paused at a breakpoint is not a hang
            }

            // Bounded: the log drive may be what hung, and that must not block the exit.
            Thread log = new(() =>
            {
                Logger.LogError($"Poll watchdog: no poll tick finished in {DefaultStallLimit.TotalMinutes:0} minutes. Exiting.");
                Serilog.Log.CloseAndFlush();
            }) { IsBackground = true };
            log.Start();
            log.Join(TimeSpan.FromSeconds(10));
            Environment.Exit(1);
        }
    }
}
