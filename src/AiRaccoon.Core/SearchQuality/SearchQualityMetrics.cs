using System.ComponentModel;

namespace AiRaccoon.Core.SearchQuality;

/// <summary>
///     Aggregated search-quality metrics over a time window. Returned by
///     <see cref="ISearchQualityService.GetMetricsAsync" />.
///     See docs/plans/2026-08-11-search-quality-metric-plan.md.
/// </summary>
public sealed record SearchQualityMetrics(
    [property: Description("Total number of searches in the window.")]
    int TotalSearches,
    [property: Description("Number of searches with a recorded follow-through item.")]
    int FollowThroughSearches,
    [property: Description("Number of searches with a recorded grade.")]
    int GradedSearches,
    [property: Description("Average usefulness grade for searches that have a grade.")]
    double AverageGrade,
    [property: Description("Fraction of searches with a recorded follow-through item.")]
    double FollowThroughRate,
    [property: Description("Fraction of searches with a recorded grade.")]
    double Coverage,
    [property: Description("Average number of searches per day in the window.")]
    int SearchesPerDay);
