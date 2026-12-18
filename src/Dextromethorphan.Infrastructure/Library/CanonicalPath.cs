using System.Text;

namespace Dextromethorphan.Infrastructure.Library;

internal static class CanonicalPath
{
    // Windows preserves the Unicode code units of a filename. Canonically equivalent
    // spellings can be two different files. Do not fold paths stored or passed to IO.
    public static string Physical(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var root = Path.GetPathRoot(fullPath);
        if (root is not null
            && fullPath.Length > root.Length)
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar);
        return fullPath;
    }

    // Keep the legacy, loose NFC spelling for read-only aliases such as imported playlists.
    public static string Normalize(string path) => Physical(path).Normalize(NormalizationForm.FormC);

    public static string? MissingPathAlias(string physical)
    {
        if (physical.IsNormalized(NormalizationForm.FormC) || File.Exists(physical) || Directory.Exists(physical))
            return null;
        return physical.Normalize(NormalizationForm.FormC);
    }

    public static bool Equals(string left, string right) =>
        Normalize(left).Equals(
            Normalize(right),
            StringComparison.OrdinalIgnoreCase);
}
