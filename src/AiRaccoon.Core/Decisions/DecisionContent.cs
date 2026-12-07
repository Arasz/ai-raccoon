using System.ComponentModel;
using CommunityToolkit.Diagnostics;

namespace AiRaccoon.Core.Decisions;

/// <summary>One evidence source behind a decision.</summary>
public sealed record DecisionSource(
    [property: Description("Where the evidence lives: a URL or a repository path.")] string Uri,
    [property: Description("What the source shows.")] string Description);

/// <summary>The immutable rationale and evidence attached to one decision version.</summary>
public sealed record DecisionContent
{
    public DecisionContent(string title, string category, string scenario, string outcome, string reasoning,
        double? confidence = null, string? maker = null, IReadOnlyList<string>? alternatives = null,
        IReadOnlyList<string>? consequences = null, IReadOnlyList<DecisionSource>? sources = null,
        DateTimeOffset? validFrom = null, DateTimeOffset? validUntil = null)
    {
        DecisionText.Required(title, 200, nameof(title));
        DecisionText.Required(category, 100, nameof(category));
        DecisionText.Required(scenario, 16000, nameof(scenario));
        DecisionText.Required(outcome, 16000, nameof(outcome));
        DecisionText.Required(reasoning, 16000, nameof(reasoning));
        if (confidence.HasValue)
        {
            Guard.IsTrue(double.IsFinite(confidence.Value) && confidence.Value is >= 0 and <= 1, nameof(confidence));
        }

        if (maker is not null)
        {
            DecisionText.Identifier(maker, nameof(maker));
        }

        if (validFrom.HasValue && validUntil.HasValue)
        {
            Guard.IsTrue(validUntil.Value > validFrom.Value, nameof(validUntil));
        }

        var evidence = sources?.ToArray() ?? [];
        Guard.HasSizeLessThanOrEqualTo(evidence, 20, nameof(sources));
        foreach (var source in evidence)
        {
            Guard.IsNotNull(source, nameof(sources));
            DecisionText.Required(source.Uri, 2048, nameof(sources));
            DecisionText.Required(source.Description, 500, nameof(sources));
        }

        Title = title;
        Category = category;
        Scenario = scenario;
        Outcome = outcome;
        Reasoning = reasoning;
        Confidence = confidence;
        Maker = maker;
        Alternatives = CopyItems(alternatives, nameof(alternatives));
        Consequences = CopyItems(consequences, nameof(consequences));
        Sources = Array.AsReadOnly(evidence);
        ValidFrom = validFrom?.ToUniversalTime();
        ValidUntil = validUntil?.ToUniversalTime();
    }

    [Description("Short decision title.")] public string Title { get; }
    [Description("Decision category, e.g. architecture.")] public string Category { get; }
    [Description("The situation the decision answers.")] public string Scenario { get; }
    [Description("What was decided.")] public string Outcome { get; }
    [Description("Why it was decided.")] public string Reasoning { get; }
    [Description("Confidence from 0 to 1.")] public double? Confidence { get; }
    [Description("Who made the decision.")] public string? Maker { get; }
    [Description("Alternatives considered (up to 20).")] public IReadOnlyList<string> Alternatives { get; }
    [Description("Expected consequences (up to 20).")] public IReadOnlyList<string> Consequences { get; }
    [Description("Evidence sources (up to 20), each with uri and description.")] public IReadOnlyList<DecisionSource> Sources { get; }
    [Description("When the decision starts to apply (ISO 8601).")] public DateTimeOffset? ValidFrom { get; }
    [Description("When the decision stops applying (ISO 8601).")] public DateTimeOffset? ValidUntil { get; }

    private static IReadOnlyList<string> CopyItems(IReadOnlyList<string>? values, string parameter)
    {
        var copy = values?.ToArray() ?? [];
        Guard.HasSizeLessThanOrEqualTo(copy, 20, parameter);
        foreach (var item in copy)
        {
            DecisionText.Required(item, 2000, parameter);
        }

        return Array.AsReadOnly(copy);
    }
}
