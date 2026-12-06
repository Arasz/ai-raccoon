using System.Diagnostics;
using System.Text.Json;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Observability;
using Microsoft.Extensions.Logging.Abstractions;
using LogEntry = AiRaccoon.Core.Observability.LogEntry;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Sends warning-or-higher records to the bank sink. It captures version and trace data when the
///     record is created and rejects the sink's own category to prevent feedback.
/// </summary>
internal sealed class BankLogLoggerProvider(
    ILogBuffer buffer,
    LogLevelFloor floor,
    IBuildStamp buildStamp,
    TimeProvider timeProvider) : ILoggerProvider
{
    /// <summary>The log sink's own namespace: serving these categories to the bank is a feedback loop.</summary>
    internal const string SelfCategoryPrefix = "AiRaccoon.Infrastructure.Logging";

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith(SelfCategoryPrefix, StringComparison.Ordinal)
            ? NullLogger.Instance
            : new BankLogLogger(categoryName, buffer, floor, buildStamp, timeProvider);

    public void Dispose()
    {
    }

    private sealed class BankLogLogger(
        string categoryName,
        ILogBuffer buffer,
        LogLevelFloor floor,
        IBuildStamp buildStamp,
        TimeProvider timeProvider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= LogLevel.Warning && logLevel >= floor.Level;

        /// <summary>The enclosing tool call's project; a line logged under a child span still belongs to it.</summary>
        private static string? BankProjectIdOf(Activity? activity)
        {
            for (; activity is not null; activity = activity.Parent)
            {
                if (activity.GetCustomProperty(ToolExecutionActivity.BankProjectIdsProperty) is IReadOnlyList<string> projectIds)
                {
                    return projectIds.Any(static id => !string.IsNullOrWhiteSpace(id))
                        ? JsonSerializer.Serialize(projectIds)
                        : null;
                }
            }

            return null;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var activity = Activity.Current;
            var entry = new LogEntry(
                timeProvider.GetUtcNow(),
                logLevel.ToString(),
                eventId.Id,
                categoryName,
                formatter(state, exception),
                ExceptionType: exception?.GetType().FullName,
                ExceptionText: exception?.ToString(),
                ProjectId: BankProjectIdOf(activity),
                TraceId: activity?.TraceId.ToHexString(),
                SpanId: activity?.SpanId.ToHexString(),
                AppVersion: buildStamp.Version);

            try
            {
                buffer.TryEnqueue(entry);
            }
            catch (Exception)
            {
                // An observability sink must never fail the caller that was trying to log. The pump
                // counts its own refusals at capacity; this path is the pump itself being broken.
            }
        }
    }
}
