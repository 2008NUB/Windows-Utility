using System.IO.Enumeration;
using System.Text.RegularExpressions;
using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Settings;

namespace CloudFileRefresher.Core.Scanning;

public enum FilterDecision
{
    Include,
    WrongType,
    NameNotMatched,
    RevitBackup,
    ExcludedName,
}

/// <summary>Decides which files and folders are searched, from the user's search terms and exclusions.</summary>
public sealed partial class FileFilter
{
    private static readonly char[] TypeSeparators = [';', ',', ' ', '\t', '\r', '\n'];
    private static readonly char[] TermSeparators = [';', '\r', '\n'];

    public FileFilter(string? fileTypes, string? nameFilter, string? excludeNames, string? excludeFolders,
        bool excludeRevitBackups, IEnumerable<CloudState>? cloudStates = null)
    {
        CloudStates = new HashSet<CloudState>(cloudStates ?? Core.CloudFiles.CloudStates.All);
        Extensions = ParseExtensions(fileTypes);
        NameTerms = SplitTerms(nameFilter, TermSeparators);
        ExcludedNameTerms = SplitTerms(excludeNames, TermSeparators);
        ExcludedFolderTerms = SplitTerms(excludeFolders, TermSeparators);
        ExcludeRevitBackups = excludeRevitBackups;
    }

    public static FileFilter FromSettings(AppSettings s) =>
        new(s.FileTypes, s.NameFilter, s.ExcludeNames, s.ExcludeFolders, s.ExcludeRevitBackups, s.IncludedCloudStates());

    /// <summary>Cloud states to keep in the list. All four means no filtering.</summary>
    public IReadOnlySet<CloudState> CloudStates { get; }

    public bool FiltersCloudState => CloudStates.Count < Core.CloudFiles.CloudStates.All.Count;

    /// <summary>Normalized extensions such as ".rvt". Empty means any type.</summary>
    public IReadOnlyList<string> Extensions { get; }
    public IReadOnlyList<string> NameTerms { get; }
    public IReadOnlyList<string> ExcludedNameTerms { get; }
    public IReadOnlyList<string> ExcludedFolderTerms { get; }
    public bool ExcludeRevitBackups { get; }

    public FilterDecision Evaluate(ReadOnlySpan<char> fileName)
    {
        if (Extensions.Count > 0)
        {
            var extension = Path.GetExtension(fileName);
            bool typeOk = false;
            foreach (string wanted in Extensions)
            {
                if (extension.Equals(wanted, StringComparison.OrdinalIgnoreCase)) { typeOk = true; break; }
            }
            if (!typeOk) return FilterDecision.WrongType;
        }

        if (ExcludeRevitBackups && IsRevitBackup(fileName)) return FilterDecision.RevitBackup;

        foreach (string term in ExcludedNameTerms)
        {
            if (NameTermMatches(term, fileName)) return FilterDecision.ExcludedName;
        }

        if (NameTerms.Count > 0)
        {
            bool any = false;
            foreach (string term in NameTerms)
            {
                if (NameTermMatches(term, fileName)) { any = true; break; }
            }
            if (!any) return FilterDecision.NameNotMatched;
        }

        return FilterDecision.Include;
    }

    public bool IsMatch(string fileName) => Evaluate(fileName) == FilterDecision.Include;

    /// <summary>False for folders the user excluded (exact name, or wildcard pattern).</summary>
    public bool ShouldSearchFolder(ReadOnlySpan<char> folderName)
    {
        foreach (string term in ExcludedFolderTerms)
        {
            bool hit = HasWildcards(term)
                ? FileSystemName.MatchesSimpleExpression(term, folderName, ignoreCase: true)
                : folderName.Equals(term, StringComparison.OrdinalIgnoreCase);
            if (hit) return false;
        }
        return true;
    }

    /// <summary>Revit's numbered backups: Name.0001.rvt / .rfa / .rte / .rft.</summary>
    public static bool IsRevitBackup(ReadOnlySpan<char> fileName) => RevitBackupRegex().IsMatch(fileName);

    [GeneratedRegex(@"\.\d{4}\.(rvt|rfa|rte|rft)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RevitBackupRegex();

    /// <summary>
    /// Plain text matches anywhere in the name. Wildcards (* ?) must match the whole name; a pattern
    /// without a dot is matched against the name without its extension, so "*Tower" matches "North Tower.rvt".
    /// </summary>
    internal static bool NameTermMatches(string term, ReadOnlySpan<char> fileName)
    {
        if (!HasWildcards(term)) return fileName.Contains(term, StringComparison.OrdinalIgnoreCase);
        if (FileSystemName.MatchesSimpleExpression(term, fileName, ignoreCase: true)) return true;
        return !term.Contains('.') &&
               FileSystemName.MatchesSimpleExpression(term, Path.GetFileNameWithoutExtension(fileName), ignoreCase: true);
    }

    private static bool HasWildcards(string term) => term.AsSpan().IndexOfAny('*', '?') >= 0;

    internal static IReadOnlyList<string> ParseExtensions(string? text)
    {
        var result = new List<string>();
        foreach (string raw in SplitTerms(text, TypeSeparators))
        {
            string t = raw.TrimStart('*').Trim();
            if (t is "" or "." or ".*") return []; // "*" or "*.*" = any type
            if (!t.StartsWith('.')) t = "." + t;
            t = t.ToLowerInvariant();
            if (!result.Contains(t)) result.Add(t);
        }
        return result;
    }

    internal static IReadOnlyList<string> SplitTerms(string? text, char[] separators)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var result = new List<string>();
        foreach (string part in text.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string term = part.Trim('"');
            if (term.Length > 0 && !result.Contains(term, StringComparer.OrdinalIgnoreCase)) result.Add(term);
        }
        return result;
    }
}
