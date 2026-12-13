using System.Globalization;
using System.Text;
using Marb.Contracts;

namespace Marb.Modules.Files;

/// <summary>Portable, already-normalized logical drive paths. Never used as OS paths.</summary>
public static class DrivePath
{
    internal const string Stage = ".marb-staging";
    internal const string Recycle = ".marb-trash";
    internal static bool IsInternal(string name)=>name.Equals(Stage,StringComparison.OrdinalIgnoreCase)||name.Equals(Recycle,StringComparison.OrdinalIgnoreCase);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
        "LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9","COM¹","COM²","COM³","LPT¹","LPT²","LPT³"
    };

    public static string Name(string value)
    {
        if (string.IsNullOrEmpty(value) || value is "." or ".." ||
            !value.IsNormalized(NormalizationForm.FormC) || Encoding.UTF8.GetByteCount(value) > 255 ||
            value.EndsWith('.') || value.EndsWith(' ') ||
            value.Any(c => char.IsControl(c) || c is '/' or '\\' or '%' or ':' or '*' or '?' or '"' or '<' or '>' or '|') ||
            value.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) == UnicodeCategory.Format) ||
            Reserved.Contains(value.Split('.')[0].TrimEnd(' ')) ||
            (IsInternal(value) || value.StartsWith(".marb-sync-", StringComparison.OrdinalIgnoreCase)))
            throw new MarbException(400, "files_invalid_name", "File name is not a supported portable name.");
        return value;
    }

    public static string Validate(string path)
    {
        if (path.Length == 0) return path;
        if (path.Length > 4096 || path.Split('/').Length > 64)
            throw new MarbException(400, "files_invalid_path", "File path exceeds limits.");
        foreach (var part in path.Split('/')) Name(part);
        return path;
    }

    public static string Child(string parent, string name) => Validate(
        Validate(parent).Length == 0 ? Name(name) : parent + "/" + Name(name));

    public static string Parent(string path) =>
        Validate(path).LastIndexOf('/') is var i && i >= 0 ? path[..i] : "";
    public static string Leaf(string path) => Validate(path).Split('/')[^1];
    public static string Encode(string path) => string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
    public static string CollisionKey(string name) => Name(name).ToUpperInvariant().Normalize(NormalizationForm.FormC);
}
