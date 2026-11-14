namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyDictionary<string, string>> GetControllerPreferencesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var profile = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Key,Value,0 FROM Preferences WHERE Key LIKE 'controller.%'
            UNION ALL
            SELECT Key,Value,1 FROM ProfilePreferences WHERE ProfileId=$profile AND Key LIKE 'controller.%';
            """;
        command.Parameters.AddWithValue("$profile", profile);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetString(0);
            if (ProfilePreferencePolicy.IsProfilePreference(key) == (reader.GetInt32(2) == 1))
                values[key] = reader.GetString(1);
        }
        return values;
    }
}
