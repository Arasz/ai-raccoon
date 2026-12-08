using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Fusion;
using Dapper;
using Microsoft.Data.Sqlite;
using static AiRaccoon.Infrastructure.Sqlite.Sql;

namespace AiRaccoon.Infrastructure.Sqlite.Memory;

public sealed partial class SqliteMemoryStore
{
    /// <summary>
    ///     The store's search-parameter defaults: one batched settings read on the search's
    ///     own connection (docs/work/records/indexed/2026-08-20-search-parameters-plan.md §3.2). A setting
    ///     that is absent or malformed stays null so <see cref="SearchParameters.FromSources" />
    ///     falls back to the canonical constants — a bad setting can never crash a search.
    /// </summary>
    internal async Task<ISearchParametersSource> GetSearchParameterDefaultsAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var rows = (await connection.QueryAsync<SettingRow>(
                Def(MemorySql.SelectSettingsByPrefix, new { prefix = "retrieval." }, cancellationToken)))
            .ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
        var fusionFlag = await connection.ReadSettingAsync(FusionConfigKeys.NoRegressionEnabledGlobal, cancellationToken);
        return new SettingsBackedSearchParameters(rows, fusionFlag);
    }

    /// <summary>A sparse settings snapshot: null per option when the key is absent or malformed.</summary>
    private sealed class SettingsBackedSearchParameters(IReadOnlyDictionary<string, string> retrieval, string? fusionFlag) : ISearchParametersSource
    {
        public int? RrfK => SearchParameterSettingsKeys.ParseNullableInt(Get(SearchParameterSettingsKeys.RrfK), 1);
        public int? FtsWeight => SearchParameterSettingsKeys.ParseNullableInt(Get(SearchParameterSettingsKeys.FtsWeight), 0);
        public int? VectorWeight => SearchParameterSettingsKeys.ParseNullableInt(Get(SearchParameterSettingsKeys.VectorWeight), 0);
        public double? SourceLambda => SearchParameterSettingsKeys.ParseNullableDouble(Get(SearchParameterSettingsKeys.SourceLambda), 0.0, 1.0);
        public double? ConsolidationThreshold =>
            SearchParameterSettingsKeys.ParseNullableDouble(
                Get(SearchParameterSettingsKeys.ConsolidationThreshold), 0.0, double.MaxValue);
        public DocScoreFormula? DocScoreFormula =>
            SearchParameterSettingsKeys.ParseDocScoreFormula(
                Get(SearchParameterSettingsKeys.DocScoreFormula));
        public CandidateWindowMode? CandidateWindow =>
            SearchParameterSettingsKeys.ParseCandidateWindow(
                Get(SearchParameterSettingsKeys.CandidateWindow));
        public double? StructureAlpha => SearchParameterSettingsKeys.ParseNullableDouble(Get(SearchParameterSettingsKeys.StructureAlpha), 0.0, 1.0);
        public bool? FusionNoRegressionEnabled => SearchParameterSettingsKeys.ParseNullableBool(fusionFlag);

        private string? Get(string key) => retrieval.GetValueOrDefault(key);
    }

    private sealed record SettingRow(string Key, string Value);
}
