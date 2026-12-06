namespace AiRaccoon.Infrastructure.Observability;

/// <summary>One row of the settings table.</summary>
internal readonly record struct SettingEntry(string Key, string Value);

/// <summary>Removes secret setting values from free text; the log write path and the print path both use it.</summary>
internal static class SecretRedaction
{
    private const string Marker = "[redacted]";

    extension(IEnumerable<SettingEntry> settings)
    {
        /// <summary>The non-blank secret values, longest first so a shorter one cannot cut a longer one in half.</summary>
        internal IReadOnlyList<string> GetSecrets() =>
        [
            .. settings
                .Where(static settingEntry => SecretSettingsKeys.IsSecret(settingEntry.Key) && !string.IsNullOrWhiteSpace(settingEntry.Value))
                .Select(static settingEntry => settingEntry.Value)
                .OrderByDescending(static value => value.Length)
        ];
    }

    extension(string? text)
    {
        internal string? RedactSecrets(IReadOnlyList<string> secrets) => string.IsNullOrEmpty(text) ? text : secrets.Aggregate(text, static (current, secret) => current.Replace(secret,
            Marker, StringComparison.Ordinal));
    }
}
