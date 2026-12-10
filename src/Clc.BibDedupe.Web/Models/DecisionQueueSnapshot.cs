using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Clc.BibDedupe.Web.Models;

public static class DecisionQueueSnapshot
{
    public static string Entry(int leftBibId, int rightBibId, byte[] version) =>
        FormattableString.Invariant($"{leftBibId}:{rightBibId}:{Convert.ToBase64String(version)}");

    public static bool TryParse(string? value, [NotNullWhen(true)] out IReadOnlySet<string>? snapshot)
    {
        snapshot = null;
        if (value is null)
        {
            return false;
        }

        string[]? entries;
        try
        {
            entries = JsonSerializer.Deserialize<string[]>(value);
        }
        catch (JsonException)
        {
            return false;
        }

        if (entries is null)
        {
            return false;
        }

        var pairs = new HashSet<(int, int)>();
        var parsed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var fields = entry?.Split(':', 3);
            if (fields is not { Length: 3 } ||
                !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var left) ||
                !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var right) ||
                !TryParseVersion(fields[2], out var version) || !pairs.Add((left, right)))
            {
                return false;
            }

            parsed.Add(Entry(left, right, version));
        }

        snapshot = parsed;
        return true;
    }

    public static bool TryParseVersion(string? value, [NotNullWhen(true)] out byte[]? version)
    {
        Span<byte> bytes = stackalloc byte[16];
        version = value is not null && Convert.TryFromBase64String(value, bytes, out var length) && length is 8 or 16
            ? bytes[..length].ToArray()
            : null;
        return version is not null;
    }
}
