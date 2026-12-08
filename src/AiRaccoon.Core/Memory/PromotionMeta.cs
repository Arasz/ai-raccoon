using System.ComponentModel;

namespace AiRaccoon.Core.Memory;

/// <summary>What is waiting for the asking project right now; always present (zero is informative, never absent).</summary>
public sealed record PromotionMeta(
    [property: Description("Number of promotion candidates waiting for this project.")]
    int WaitingPromotionsCount,
    [property: Description("Estimated wait time in seconds for this project's pending promotions, when known.")]
    double? PromotionsWaitTimeSeconds)
{
    /// <summary>The asking project's queue capacity/eviction pressure; present only once it has queued rows.</summary>
    [Description("The project's reservation and use of shared-tier queue capacity; present only when it has queued rows.")]
    public PromotionCapacityInfo? Capacity { get; init; }

    /// <summary>
    ///     The project's single stalest queued row's age — nothing else drains a propose-only queue, and
    ///     an average wait can hide one very old row once enough fresh rows join the same queue.
    /// </summary>
    [Description("Age in seconds of the oldest queued promotion for this project.")]
    public double? OldestWaitSeconds { get; init; }

    /// <summary>Correlation id linking this search response to its quality record; set only on query.</summary>
    [Description("Identifier that links a query response to a usage record; set only on query.")]
    public string? CorrelationId { get; init; }
}
