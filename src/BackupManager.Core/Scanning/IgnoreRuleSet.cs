using System.Text;
using System.Text.RegularExpressions;
namespace BackupManager.Core.Scanning;
/// <summary>
/// Rules parsed from one ignore file (gitignore syntax). Paths passed to <see cref="Evaluate"/> are relative to the
/// directory that holds the file and use forward slashes.
/// </summary>
public sealed class IgnoreRuleSet
{
    private sealed record Rule(Regex Pattern, bool Negated, bool DirectoryOnly, bool Anchored);
    private readonly List<Rule> _rules;
    private IgnoreRuleSet(List<Rule> rules) => _rules = rules;
    public static IgnoreRuleSet Empty { get; } = new([]);
    public bool IsEmpty => _rules.Count == 0;
    public static IgnoreRuleSet Parse(string text, bool ignoreCase)
    {
        var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : 0);
        var rules = new List<Rule>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r', ' ', '\t');
            if (line.Length == 0 || line[0] == '#') continue;
            var negated = false;
            if (line[0] == '!')
            {
                negated = true;
                line = line[1..];
            }
            else if (line.Length > 1 && line[0] == '\\' && (line[1] == '#' || line[1] == '!'))
                line = line[1..];
            var directoryOnly = false;
            if (line.EndsWith('/'))
            {
                directoryOnly = true;
                line = line.TrimEnd('/');
            }
            if (line.Length == 0) continue;
            var anchored = line.Contains('/');
            line = line.TrimStart('/');
            if (line.Length == 0) continue;
            try
            {
                rules.Add(new Rule(new Regex("^" + ToRegex(line) + "$", options), negated, directoryOnly, anchored));
            }
            catch (ArgumentException)
            {
                // Pattern could not be translated; skip the line.
            }
        }
        return new IgnoreRuleSet(rules);
    }
    /// <summary>Null when no rule matches. True = ignored, false = re-included by a '!' rule. The last matching rule wins.</summary>
    public bool? Evaluate(string relativePath, bool isDirectory)
    {
        if (_rules.Count == 0 || relativePath.Length == 0) return null;
        var path = relativePath.Trim('/');
        if (path.Length == 0) return null;
        var name = path[(path.LastIndexOf('/') + 1)..];
        for (var i = _rules.Count - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (rule.DirectoryOnly && !isDirectory) continue;
            if (rule.Pattern.IsMatch(rule.Anchored ? path : name)) return !rule.Negated;
        }
        return null;
    }
    private static string ToRegex(string glob)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else if (c == '\\' && i + 1 < glob.Length) sb.Append(Regex.Escape(glob[++i].ToString()));
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }
}
