using System.Text;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tests.Unit.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;
using LogEntry = AiRaccoon.Core.Observability.LogEntry;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     LogFlusher's contract, all of it ADR-0156 (d): it does not drain while the store is
///     unavailable, a pass is bounded by a row cap and a deadline, a store failure is swallowed and
///     counted on stderr and in the measurement buffer — never through the store that failed — and
///     shutdown counts the rows it abandoned. Written before the implementation, because an
///     implementation that drains first and catches afterwards passes every assertion that only
///     counts rows at the end.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogFlusherTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    ///     Room for the thread pool to run the pass's continuation after the injected clock fires, not a
    ///     wall-clock budget: the pass's own bound is <see cref="LogFlusher.PassDeadline" /> on fake time,
    ///     and this allowance is eight times shorter than that deadline.
    /// </summary>
    private static readonly TimeSpan CompletionAllowance = TimeSpan.FromSeconds(1);

    private static LogEntry AnEntry(string message = "boom") => new(FixedNow, "Error", 0, "Test.Category", message);

    private static LogFlusher CreateFlusher(
        ILogBuffer buffer,
        ILogStore store,
        ISettingsStore? settings = null,
        FakeTimeProvider? time = null,
        IOperationTelemetry? telemetry = null,
        AiRaccoon.Core.Metrics.IMeasurementRecorder? recorder = null,
        TextWriter? standardError = null,
        LogLevelFloor? minimumLevel = null) =>
        new(buffer, store, settings ?? new InMemorySettings(),
            minimumLevel ?? new LogLevelFloor(), time ?? new FakeTimeProvider(FixedNow),
            telemetry ?? TestTelemetry.None, recorder ?? NoOpMeasurementRecorder.Instance,
            NullLogger<LogFlusher>.Instance)
        {
            StandardError = standardError ?? TextWriter.Null
        };

    private static LogBuffer BufferWith(int entries)
    {
        var buffer = new LogBuffer(LogConfigKeys.MaxBufferCapacity);
        for (var i = 0; i < entries; i++)
        {
            buffer.TryEnqueue(AnEntry($"failure {i}")).ShouldBeTrue();
        }

        return buffer;
    }

    // ── AC a1: the availability gate. Draining a failing pass consumes the entries and loses them. ──

    [RetryFact]
    public async Task PreOpenEntries_LandOnTheFirstSuccessfulFlush()
    {
        var buffer = BufferWith(3);
        var store = new ScriptedLogStore { UnavailableTimes = 2 };
        var flusher = CreateFlusher(buffer, store);

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        store.BatchSaveCalls.ShouldBe(0,
            "the first pass must not reach the store at all — draining against a closed bank is what loses the entries");

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        store.BatchSaveCalls.ShouldBe(0);

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        store.FailedAvailabilityCalls.ShouldBe(2, "two passes found the bank closed");
        store.AvailabilityCalls.ShouldBe(3);
        store.BatchSaveCalls.ShouldBe(1);
        store.Saved.Count.ShouldBe(3,
            "the three startup failures logged while the bank was closed landed on the first successful flush");
        store.Saved.ShouldAllBe(e => e.SnapshotId == ScriptedLogStore.SnapshotId);
        buffer.EnqueuedCount.ShouldBe(3, "nothing was ever re-queued behind the failures");
    }

    // ── AC a2: an always-failing store, counted everywhere but through itself. ──

    [RetryFact]
    public async Task StoreFailure_IsSwallowedAndCountedEverywhere()
    {
        var buffer = BufferWith(3);
        var store = new ScriptedLogStore { FailSaves = true };
        var recorder = new RecordingMeasurementRecorder();
        var stderr = new StringWriter();
        var flusher = CreateFlusher(buffer, store, recorder: recorder, standardError: stderr);

        await Should.NotThrowAsync(() => flusher.FlushOnceAsync(TestContext.Current.CancellationToken));

        store.BatchSaveCalls.ShouldBe(1, "one attempt per pass: a store failure is not retried");
        recorder.Recorded.ShouldHaveSingleItem("the loss is recorded in the measurement buffer, not through the store");
        recorder.Recorded[0].Name.ShouldBe(LogConfigKeys.DroppedMetricName);
        recorder.Recorded[0].Value.ShouldBe(3);
        recorder.Recorded[0].ProjectId.ShouldBe(MetricsConfigKeys.SelfMetricsProjectId,
            "a bank-wide loss belongs to the self-metrics sentinel, not a project");
        stderr.ToString().ShouldContain("3");

        // A second storm: the count is cumulative, so every drop is counted, not just the first.
        buffer.TryEnqueue(AnEntry("later 1")).ShouldBeTrue();
        buffer.TryEnqueue(AnEntry("later 2")).ShouldBeTrue();

        await Should.NotThrowAsync(() => flusher.FlushOnceAsync(TestContext.Current.CancellationToken));

        recorder.Recorded.Count.ShouldBe(2);
        recorder.Recorded[1].Value.ShouldBe(5, "3 + 2: the counter only ever grows");
        buffer.EnqueuedCount.ShouldBe(5,
            "nothing is re-queued — a re-queue into a full pump is how a sink becomes a leak");
        buffer.DrainUpTo(int.MaxValue).ShouldBeEmpty("the failed batches were consumed and counted, not put back");
    }

    // ── AC a3: a pass is bounded by a row cap and a deadline. ──

    [RetryFact]
    public async Task Pass_StopsAtTheDeadline()
    {
        var buffer = BufferWith(LogConfigKeys.PassRowCap + 3_000);
        var store = new ScriptedLogStore { HangSaves = true };
        var recorder = new RecordingMeasurementRecorder();
        var time = new FakeTimeProvider(FixedNow);
        var flusher = CreateFlusher(buffer, store, time: time, recorder: recorder);

        var pass = flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        time.Advance(LogFlusher.PassDeadline - TimeSpan.FromSeconds(1));
        pass.IsCompleted.ShouldBeFalse(
            "one second short of the deadline the store still has not answered, so the pass is still waiting on it");

        time.Advance(TimeSpan.FromSeconds(2));
        await pass.WaitAsync(CompletionAllowance, TestContext.Current.CancellationToken);

        store.BatchSaveCalls.ShouldBe(1,
            "the pass is bounded by the deadline, so a store that never answers does not hold the pass forever");
        recorder.Recorded.ShouldHaveSingleItem();
        recorder.Recorded[0].Value.ShouldBe(LogConfigKeys.PassRowCap,
            "the row cap bounded what the pass took, even though the buffer held more");
        buffer.DrainUpTo(int.MaxValue).Count.ShouldBe(3_000,
            "what the pass did not take stayed queued for the next pass");
    }

    // ── AC a4: shutdown counts what it abandoned. ──

    [RetryFact]
    public async Task StopAsync_MidFlush_CountsWhatItAbandoned()
    {
        var buffer = BufferWith(4);
        var store = new ScriptedLogStore { HangSaves = true };
        var recorder = new RecordingMeasurementRecorder();
        var stderr = new StringWriter();
        var time = new FakeTimeProvider(FixedNow);
        var flusher = CreateFlusher(buffer, store, time: time, recorder: recorder, standardError: stderr);

        var stop = flusher.StopAsync(CancellationToken.None);
        time.Advance(LogFlusher.ShutdownFlushTimeout + TimeSpan.FromSeconds(1));
        await stop.WaitAsync(TestContext.Current.CancellationToken);

        store.BatchSaveCalls.ShouldBe(1, "the shutdown flush is bounded, so it never hangs past its timeout");
        recorder.Recorded.ShouldHaveSingleItem();
        recorder.Recorded[0].Name.ShouldBe(LogConfigKeys.DroppedMetricName);
        recorder.Recorded[0].Value.ShouldBe(4,
            "four rows were drained and left unwritten by shutdown — silent loss is what this test exists to stop");
        stderr.ToString().ShouldContain("4");
    }

    /// <summary>
    ///     A save that fails on a later chunk leaves the earlier chunks committed. Counting the whole
    ///     batch as dropped inflates the loss by every row the bank already holds — the same defect
    ///     <c>MetricsSaveResult</c> exists to prevent on the metrics side.
    /// </summary>
    [RetryFact]
    public async Task StoreFailureOnALaterChunk_CountsOnlyTheUnwrittenRemainder()
    {
        var buffer = BufferWith(3);
        var store = new ScriptedLogStore { CommitsBeforeFailure = 2 };
        var recorder = new RecordingMeasurementRecorder();
        var stderr = new StringWriter();
        var flusher = CreateFlusher(buffer, store, recorder: recorder, standardError: stderr);

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        recorder.Recorded.ShouldHaveSingleItem();
        recorder.Recorded[0].Name.ShouldBe(LogConfigKeys.DroppedMetricName);
        recorder.Recorded[0].Value.ShouldBe(1,
            "two of the three rows committed, so only the remainder is a loss");
        stderr.ToString().ShouldContain("1");
    }

    /// <summary>
    ///     ADR-0156 (d): "StopAsync does one bounded final flush and counts what it abandoned". When the
    ///     store is unavailable that pass returns before draining, so every queued entry died with the
    ///     process unrecorded. The queue is counted where the store cannot swallow it: stderr and the
    ///     measurement buffer.
    /// </summary>
    [RetryFact]
    public async Task StopAsync_StoreUnavailable_CountsWhatStayedQueued()
    {
        var buffer = BufferWith(4);
        var store = new ScriptedLogStore { UnavailableTimes = int.MaxValue };
        var recorder = new RecordingMeasurementRecorder();
        var stderr = new StringWriter();
        var flusher = CreateFlusher(buffer, store, recorder: recorder, standardError: stderr);

        await flusher.StopAsync(TestContext.Current.CancellationToken);

        store.BatchSaveCalls.ShouldBe(0, "an unavailable store is never drained into");
        buffer.QueuedCount.ShouldBe(4, "the final pass left the entries in the pump");
        recorder.Recorded.ShouldHaveSingleItem("the entries the process died with are a loss, and it is recorded");
        recorder.Recorded[0].Name.ShouldBe(LogConfigKeys.DroppedMetricName);
        recorder.Recorded[0].Value.ShouldBe(4);
        stderr.ToString().ShouldContain("4", customMessage: "the stderr line names how many were abandoned");
    }

    /// <summary>
    ///     ADR-0156 (d)'s hardest half: the sink cannot take the process down. A store failure is
    ///     already caught, but the loss report itself writes to stderr, and a closed or broken pipe
    ///     throws there — inside the catch, outside every guard. Nothing that escapes a pass may leave
    ///     the flush loop, because <c>BackgroundServiceExceptionBehavior</c> defaults to `StopHost`.
    /// </summary>
    [RetryFact]
    public async Task APassWhoseStandardErrorThrows_DoesNotEscapeThePass()
    {
        var buffer = BufferWith(2);
        var store = new ScriptedLogStore { FailSaves = true };
        var flusher = CreateFlusher(buffer, store, standardError: new BrokenPipeWriter());

        await Should.NotThrowAsync(() => flusher.FlushOnceAsync(TestContext.Current.CancellationToken));

        store.BatchSaveCalls.ShouldBe(1, "the store was still tried exactly once and the loss still counted");
    }

    /// <summary>
    ///     The loop, not the pass, is what the host watches: the default
    ///     <c>BackgroundServiceExceptionBehavior</c> stops the host on an exception out of
    ///     <c>ExecuteAsync</c>, so the second tick has to still arrive after a pass that threw. The
    ///     first pass fails its save and its stderr write; the second must run and save.
    /// </summary>
    [RetryFact]
    public async Task ThePeriodicLoop_KeepsFlushingAfterAPassThrew()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(FixedNow);
        var buffer = BufferWith(1);
        var store = new ScriptedLogStore { FailSaves = true };
        var flusher = CreateFlusher(buffer, store, time: time, standardError: new BrokenPipeWriter());

        await flusher.StartAsync(ct);
        // ADR-0062: wait for the observable, never for the clock. Advancing before the timer is
        // armed drops the tick, and the test then waits forever for a pass that was never due.
        await flusher.TimerArmed.WaitAsync(1, ct);
        time.Advance(TimeSpan.FromSeconds(LogConfigKeys.DefaultFlushIntervalSeconds));
        (await flusher.Flushes.WaitAsync(1, TimeSpan.FromSeconds(10), ct))
            .ShouldBeTrue($"the first pass must run; availability={store.AvailabilityCalls} saves={store.BatchSaveCalls}");

        store.FailSaves = false;
        buffer.TryEnqueue(AnEntry("after the throwing pass")).ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(LogConfigKeys.DefaultFlushIntervalSeconds));

        (await flusher.Flushes.WaitAsync(2, TimeSpan.FromSeconds(10), ct))
            .ShouldBeTrue("a pass that threw must not end the loop — the next tick has to flush");
        store.Saved.ShouldContain(e => e.Message == "after the throwing pass",
            "the loop's second pass wrote the entry queued after the failure");

        await flusher.StopAsync(ct);
    }

    // ── AC a4: NoteWork exactly once on a pass that drained, never on an empty one. ──

    [RetryFact]
    public async Task Pass_NotesWorkOnlyWhenItDrained()
    {
        using var probe = new BackgroundTelemetryProbe(LogFlusher.OperationName);
        var buffer = BufferWith(1);
        var flusher = CreateFlusher(buffer, new ScriptedLogStore(), telemetry: probe.Telemetry);

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        probe.Spans.ShouldHaveSingleItem("a pass that drained rows is worth reading");

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        probe.Spans.ShouldHaveSingleItem("an empty pass records its measurements but stays quiet on purpose");
        probe.Passes.Count.ShouldBe(2);
    }

    // ── AC a5: the bank sink's floor, read once per pass so a change needs no restart. ──

    [RetryFact]
    public async Task MinimumLevel_IsReadEveryPass_SoTheBankSinkCanChangeWithoutARestart()
    {
        var settings = new InMemorySettings();
        settings.Values[LogConfigKeys.MinimumLevelGlobal] = "Error";
        var floor = new LogLevelFloor();
        var flusher = CreateFlusher(new LogBuffer(LogConfigKeys.MaxBufferCapacity), new ScriptedLogStore(),
            settings: settings, minimumLevel: floor);

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        floor.Level.ShouldBe(LogLevel.Error);

        settings.Values[LogConfigKeys.MinimumLevelGlobal] = "Critical";

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        floor.Level.ShouldBe(LogLevel.Critical, "the next pass picks the new floor up without a restart");
    }

    [RetryFact]
    public async Task MinimumLevel_UnreadableSetting_FallsBackToWarningAndLogs986()
    {
        var floor = new LogLevelFloor { Level = LogLevel.Error };
        var logger = new FakeLogger<LogFlusher>();
        var flusher = new LogFlusher(new LogBuffer(LogConfigKeys.MaxBufferCapacity), new ScriptedLogStore(),
                new ThrowingSettings(), floor, new FakeTimeProvider(FixedNow), TestTelemetry.None,
                NoOpMeasurementRecorder.Instance, logger)
            { StandardError = TextWriter.Null };

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        floor.Level.ShouldBe(LogLevel.Warning, "an unreadable floor is Warning — the sink's documented default");
        logger.Collector.GetSnapshot().Count(r => r.Id.Id == 986).ShouldBe(1);
    }

    [RetryFact]
    public async Task PumpRefusals_AreRecordedAsDropped_EvenWhenEveryWriteSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var buffer = new LogBuffer(2);
        var recorder = new RecordingMeasurementRecorder();
        var flusher = CreateFlusher(buffer, new ScriptedLogStore(), recorder: recorder);

        Overfill(3);
        await flusher.FlushOnceAsync(ct);
        await flusher.FlushOnceAsync(ct);

        var first = recorder.Recorded.ShouldHaveSingleItem("a pass with no new refusal records nothing");
        first.Name.ShouldBe(LogConfigKeys.DroppedMetricName);
        first.Value.ShouldBe(1);

        Overfill(4);
        await flusher.FlushOnceAsync(ct);

        recorder.Recorded.Count.ShouldBe(2);
        recorder.Recorded[1].Value.ShouldBe(3, "the counter is the total since start, not the last pass's share");

        void Overfill(int entries)
        {
            for (var i = 0; i < entries; i++)
            {
                buffer.TryEnqueue(AnEntry());
            }
        }
    }

    [RetryFact]
    public async Task ARefusalArrivingWhileAPassReports_IsRecordedByTheNextPass()
    {
        var ct = TestContext.Current.CancellationToken;
        var recorder = new RecordingMeasurementRecorder();
        var flusher = CreateFlusher(new RefusingWhileReadBuffer(), new ScriptedLogStore(), recorder: recorder);

        await flusher.FlushOnceAsync(ct);
        await flusher.FlushOnceAsync(ct);

        recorder.Recorded.Select(measurement => measurement.Value).ShouldBe([1, 2]);
    }

    [RetryFact]
    public async Task StopAsync_MoreQueuedThanOnePassTakes_WritesThemAll()
    {
        var store = new ScriptedLogStore();
        var flusher = CreateFlusher(BufferWith(LogConfigKeys.PassRowCap + 48), store);

        await flusher.StopAsync(TestContext.Current.CancellationToken);

        store.Saved.Count.ShouldBe(LogConfigKeys.PassRowCap + 48);
    }

    [RetryFact]
    public async Task AnOlderRefusalReportFinishingLast_DoesNotReportTheNewerRefusalsAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var buffer = new LogBuffer(1);
        var recorder = new RecordingMeasurementRecorder();
        var stderr = new OverlappingPassWriter();
        var flusher = CreateFlusher(buffer, new ScriptedLogStore(), recorder: recorder, standardError: stderr);
        stderr.DuringFirstLine = () =>
        {
            buffer.TryEnqueue(AnEntry());
            buffer.TryEnqueue(AnEntry());
            flusher.FlushOnceAsync(ct).GetAwaiter().GetResult();
        };
        buffer.TryEnqueue(AnEntry());
        buffer.TryEnqueue(AnEntry());

        await flusher.FlushOnceAsync(ct);
        await flusher.FlushOnceAsync(ct);

        recorder.Recorded.Count.ShouldBe(2, "each pass that found new refusals records once, and the last found none");
    }

    /// <summary>Runs a second pass while the first is still writing its report line.</summary>
    private sealed class OverlappingPassWriter : TextWriter
    {
        public Action? DuringFirstLine { get; set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            var during = DuringFirstLine;
            DuringFirstLine = null;
            during?.Invoke();
        }
    }

    /// <summary>A second entry is refused right after the first read of the count, as a busy producer would.</summary>
    private sealed class RefusingWhileReadBuffer : ILogBuffer
    {
        private int _reads;

        public int Capacity => 1;
        public long EnqueuedCount => 0;
        public long DroppedCount => ++_reads == 1 ? 1 : 2;
        public long QueuedCount => 0;
        public bool TryEnqueue(LogEntry entry) => false;
        public IReadOnlyList<LogEntry> DrainUpTo(int budget) => [];

        public void ApplyCapacity(int capacity)
        {
        }
    }

    /// <summary>
    ///     The store the flusher has to survive: closed for the first N passes (as at startup), or
    ///     failing every save, or hanging inside one save the way a bank holding the write lock does.
    /// </summary>
    private sealed class ScriptedLogStore : ILogStore
    {
        public const long SnapshotId = 7;

        private int _unavailableLeft;

        public int UnavailableTimes
        {
            get => _unavailableLeft;
            init => _unavailableLeft = value;
        }

        public bool FailSaves { get; set; }

        public bool HangSaves { get; init; }

        public int AvailabilityCalls { get; private set; }

        public int FailedAvailabilityCalls { get; private set; }

        public int BatchSaveCalls { get; private set; }

        public List<LogEntry> Saved { get; } = [];

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        {
            AvailabilityCalls++;
            if (_unavailableLeft-- > 0)
            {
                FailedAvailabilityCalls++;
                throw new InvalidOperationException("bank is closed");
            }

            return Task.FromResult(true);
        }

        public Task<long> GetOrCreateSnapshotAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(SnapshotId);
        }

        /// <summary>When set, this many rows commit before the save fails — a failure on a later chunk.</summary>
        public int? CommitsBeforeFailure { get; init; }

        public async Task<LogSaveResult> SaveBatchAsync(IReadOnlyList<LogEntry> entries,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatchSaveCalls++;
            if (HangSaves)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new LogSaveResult(0, null);
            }

            if (FailSaves)
            {
                throw new InvalidOperationException("writer boom");
            }

            if (CommitsBeforeFailure is { } committed)
            {
                Saved.AddRange(entries.Take(committed));
                return new LogSaveResult(committed, new InvalidOperationException("chunk boom"));
            }

            Saved.AddRange(entries);
            return new LogSaveResult(entries.Count, null);
        }
    }

    /// <summary>
    ///     A stderr whose reader is gone: the write throws <see cref="IOException" />, the way a closed
    ///     or broken pipe does in a real process.
    /// </summary>
    private sealed class BrokenPipeWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(string? value) => throw new IOException("broken pipe");
    }

    private sealed class ThrowingSettings : ISettingsStore
    {
        public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("settings boom");

        public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("settings boom");

        public Task<IReadOnlyDictionary<string, string>> GetSettingsByPrefixAsync(string prefix,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("settings boom");

        public Task DeleteSettingAsync(string key, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("settings boom");
    }
}
