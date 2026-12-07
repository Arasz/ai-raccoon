using System.ComponentModel;
using AiRaccoon.Core.Decisions;
using JetBrains.Annotations;

namespace AiRaccoon.Tools;

/// <summary>get_decision's reply: the decision's details, and its graph when the call asked for one.</summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record DecisionReading(
    [property: Description("The decision's identity record; its currentVersion points at the newest version, whichever version was selected.")]
    DecisionRecord Record,
    [property: Description("Every version when includeHistory was set; otherwise only the selected version.")]
    IReadOnlyList<DecisionVersion> Versions,
    [property: Description("The version selected in Versions: the requested version, or the current one when none was requested.")]
    int SelectedVersion,
    [property: Description("The edges around the decision; null unless includeGraph was set.")]
    DecisionGraph? Graph = null)
{
    internal static DecisionReading From(DecisionDetails details) => new(details.Record, details.Versions, details.SelectedVersion);
}
