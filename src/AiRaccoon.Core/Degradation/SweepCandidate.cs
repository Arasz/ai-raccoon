using System.ComponentModel;

namespace AiRaccoon.Core.Degradation;

public sealed record SweepCandidate(
    [property: Description("Content hash of the entry that meets the sweep rule.")] string Hash,
    [property: Description("Current entry rating.")] double Rating,
    [property: Description("Entry age in days.")] double AgeDays);
