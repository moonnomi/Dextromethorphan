using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Core.Library;

public sealed record LibrarySearchQuery(
    IReadOnlyList<string> FreeTerms,
    IReadOnlyList<SearchClause> Clauses)
{
    public bool IsStructured => Clauses.Count > 0;
    public string RepositoryText => string.Join(' ', FreeTerms);

    // Prepare free terms once for callers that scan a result set. Keep the original
    // spelling for the repository's full-text query.
    public Func<Track, bool> CreateMatcher()
    {
        if (FreeTerms.Count == 0) return Matches;
        var terms = FreeTerms.Select(Normalize).ToArray();
        return track => Matches(track, terms);
    }

    public bool Matches(Track track) => Matches(track, null);

    private bool Matches(Track track, string[]? terms)
    {
        for (var i = 0; i < FreeTerms.Count; i++)
            if (!ContainsAny(track, terms is null ? Normalize(FreeTerms[i]) : terms[i])) return false;
        for (var i = 0; i < Clauses.Count; i++)
        {
            var clause = Clauses[i];
            if (clause.Field != "playlist" && !clause.Matches(track)) return false;
        }
        return true;
    }

    public static LibrarySearchQuery Parse(string? input)
    {
        var free = new List<string>(); var clauses = new List<SearchClause>();
        foreach (var token in Tokenize(input ?? string.Empty))
        {
            var excluded = token.StartsWith('-') && token.Length > 1;
            var normalized = excluded ? token[1..] : token;
            var separator = normalized.IndexOf(':');
            if (separator > 0 && SearchClause.TryParse(normalized[..separator], normalized[(separator + 1)..], excluded, out var clause)) clauses.Add(clause);
            else if (!excluded) free.Add(Unquote(normalized));
            else clauses.Add(new SearchClause("text", Unquote(normalized), IsNegative: true, Number: null, TextFallback: true));
        }
        return new LibrarySearchQuery(free.Where(value => value.Length > 0).ToArray(), clauses);
    }

    internal static bool ContainsAny(Track track, string normalized) =>
        Contains(track.Title, normalized) || Contains(track.Artist, normalized)
        || Contains(track.AlbumArtist, normalized) || Contains(track.Album, normalized)
        || Contains(track.Genre, normalized) || Contains(track.Comment, normalized)
        || Contains(track.Path, normalized) || Contains(track.Codec, normalized);

    internal static bool Contains(string? value, string normalized) =>
        value is not null && Ascii.IsValid(value) && Ascii.IsValid(normalized)
            ? value.Contains(normalized, StringComparison.OrdinalIgnoreCase)
            : Normalize(value).Contains(normalized, StringComparison.Ordinal);

    internal static string Normalize(string? value) => string.Concat((value ?? string.Empty).Normalize(NormalizationForm.FormD).Where(character => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)).Normalize(NormalizationForm.FormC).ToUpperInvariant();

    private static string Unquote(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private static IEnumerable<string> Tokenize(string input)
    {
        var current = new StringBuilder(); var quoted = false;
        foreach (var character in input)
        {
            if (character == '"') { quoted = !quoted; current.Append(character); continue; }
            if (!quoted && char.IsWhiteSpace(character)) { if (current.Length > 0) { yield return current.ToString(); current.Clear(); } continue; }
            current.Append(character);
        }
        if (current.Length > 0) yield return current.ToString();
    }
}

public sealed record SearchClause(string Field, string Value, bool IsNegative, int? Number, bool TextFallback)
{
    private readonly string _normalizedValue = LibrarySearchQuery.Normalize(Value);
    public string Value
    {
        get;
        init
        {
            field = value;
            _normalizedValue = LibrarySearchQuery.Normalize(value);
        }
    } = Value;

    private static readonly Regex NumberPattern = new("^(?<op>>=|<=|=|>|<)?(?<value>\\d+)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Field-specific searches can be evaluated before the rest of a track is read.
    // Keep the same Unicode folding and negation for database and in-memory matches.
    public bool MatchesTextField(string value, string? albumArtist = null)
    {
        var matches = Field switch
        {
            "artist" => Contains(value) || Contains(albumArtist),
            "filename" => Contains(Path.GetFileName(value)),
            "source" => value.StartsWith(Value, StringComparison.OrdinalIgnoreCase),
            "codec" => value.Equals(Value, StringComparison.OrdinalIgnoreCase),
            _ => Contains(value)
        };
        return matches != IsNegative;
    }

    public bool Matches(Track track)
    {
        switch (Field)
        {
            case "title": return MatchesTextField(track.Title);
            case "artist": return MatchesTextField(track.Artist, track.AlbumArtist);
            case "album": return MatchesTextField(track.Album);
            case "genre": return MatchesTextField(track.Genre);
            case "comment": return MatchesTextField(track.Comment);
            case "source" or "filename": return MatchesTextField(track.Path);
            case "codec": return MatchesTextField(track.Codec);
        }
        var result = Field switch
        {
            "text" => LibrarySearchQuery.ContainsAny(track, _normalizedValue),
            "year" => Compare(track.Year), "rating" => Compare(track.Rating), "loved" => track.IsLoved == (Value is "true" or "1" or "yes"),
            // Keep legacy compilation-only behavior unless the value explicitly requests its complement.
            "compilation" => (track.IsCompilation || track.AlbumArtist.Equals("Various Artists", StringComparison.OrdinalIgnoreCase))
                != (Value is "false" or "0" or "no"),
            _ => true
        };
        return IsNegative ? !result : result;
    }

    public static bool TryParse(string field, string value, bool negative, out SearchClause clause)
    {
        field = field.Trim().ToLowerInvariant(); value = Unquote(value.Trim());
        var allowed = new[] { "title", "artist", "album", "genre", "filename", "comment", "playlist", "source", "codec", "year", "rating", "loved", "compilation" };
        if (!allowed.Contains(field, StringComparer.OrdinalIgnoreCase) || value.Length == 0) { clause = default!; return false; }
        int? number = null; var textFallback = false;
        if (field is "year" or "rating")
        {
            var match = NumberPattern.Match(value);
            if (!match.Success || !int.TryParse(match.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) { clause = default!; return false; }
            number = parsed;
        }
        else if (field is "loved" or "compilation") value = value.ToLowerInvariant();
        clause = new SearchClause(field, value, negative, number, textFallback); return true;
    }

    private bool Contains(string? value) => LibrarySearchQuery.Contains(value, _normalizedValue);
    private bool Compare(int value)
    {
        var match = NumberPattern.Match(Value); if (!match.Success || Number is null) return false;
        return match.Groups["op"].Value switch { ">" => value > Number, ">=" => value >= Number, "<" => value < Number, "<=" => value <= Number, _ => value == Number };
    }
    private static string Unquote(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
}
