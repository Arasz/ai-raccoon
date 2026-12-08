using System.ComponentModel;

namespace AiRaccoon.Core.Degradation;

/// <summary>An entry's TTL after a set, with the rating gate a sweep also checks before deleting it.</summary>
public sealed record TtlResult(
    [property: Description("Content hash of the entry whose TTL was set.")] string Hash,
    [property: Description("New time-to-live in days; null means no TTL.")] int? TtlDays,
    [property: Description("Current rating of the entry.")] double Rating,
    [property: Description("Rating threshold used by the sweep rule.")] double Threshold,
    [property: Description("True when the TTL and rating threshold allow this entry to expire.")] bool CanEverExpire);
