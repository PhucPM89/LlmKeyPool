namespace LlmKeyPool;

/// <summary>
/// Splits the delimited key strings that configuration and environment variables deliver.
/// </summary>
public static class ApiKeyParser
{
    private static readonly char[] Delimiters = ['\n', '\r', ',', ';'];

    /// <summary>
    /// Parses <paramref name="delimitedValues"/> into distinct, trimmed key strings.
    /// Accepts newlines, commas and semicolons in any combination.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? delimitedValues)
    {
        if (string.IsNullOrWhiteSpace(delimitedValues))
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        foreach (var token in delimitedValues.Split(Delimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = token.Trim().Trim('"', '\'');
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }
}
