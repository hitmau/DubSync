using System.Globalization;
using System.Text.Json.Nodes;

namespace DubSync.Desktop.Services;

public static class FontSizeProfile
{
    private static readonly IReadOnlyDictionary<string, double> Defaults = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["title"] = 31,
        ["panel_title"] = 15,
        ["subtitle"] = 13,
        ["body"] = 12,
        ["field"] = 11,
        ["button"] = 11,
        ["description"] = 10,
        ["data"] = 11,
        ["metadata"] = 10,
        ["monospace"] = 10,
        ["icon"] = 16,
    };

    public static Dictionary<string, double> CreateDefault() => new(Defaults, StringComparer.Ordinal);

    public static bool IsRole(string? role) => role is not null && Defaults.ContainsKey(role);

    public static Dictionary<string, double> Normalize(IReadOnlyDictionary<string, double>? values)
    {
        var result = CreateDefault();
        if (values is null) return result;
        foreach (var role in Defaults.Keys)
            if (values.TryGetValue(role, out var value) && double.IsFinite(value))
                result[role] = Math.Clamp(value, 7, 48);
        return result;
    }

    public static Dictionary<string, double> FromJson(JsonObject? values)
    {
        var parsed = new Dictionary<string, double>(StringComparer.Ordinal);
        if (values is not null)
        {
            foreach (var role in Defaults.Keys)
                if (double.TryParse(values[role]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    parsed[role] = value;
        }
        return Normalize(parsed);
    }
}
