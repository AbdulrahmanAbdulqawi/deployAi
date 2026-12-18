using System.Text;
using System.Text.RegularExpressions;

namespace DeployAI.Infrastructure.Uploads;

/// <summary>
/// The project's own <c>.gitignore</c> files, applied to an upload. A folder on someone's computer holds
/// what git would have left out (build output, local secrets); the same project cloned from GitHub never
/// did, so without this an upload and a repository of one project would deploy differently.
/// </summary>
public sealed class GitIgnoreRules
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private readonly List<Rule> _rules = [];

    /// <summary>Adds one file's rules. Add a parent folder's before its children's: the last match wins.</summary>
    public void Add(string directory, string text)
    {
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ', '\t');
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var negated = line[0] == '!';
            if (negated)
            {
                line = line[1..];
            }

            var directoryOnly = line.EndsWith('/');
            line = line.TrimEnd('/');
            if (line.Length == 0)
            {
                continue;
            }

            // A slash anywhere but the end anchors the pattern to the .gitignore's own folder.
            var anchored = line.Contains('/');
            var prefix = directory.Length == 0 ? string.Empty : Regex.Escape(directory) + "/";
            var pattern = $"^{prefix}{(anchored ? string.Empty : "(?:.*/)?")}{Translate(line.TrimStart('/'))}$";
            try
            {
                _rules.Add(new Rule(new Regex(pattern, RegexOptions.CultureInvariant, MatchTimeout), negated, directoryOnly));
            }
            catch (ArgumentException)
            {
                // A pattern git would not understand either excludes nothing.
            }
        }
    }

    public bool IsIgnored(string path)
    {
        if (_rules.Count == 0)
        {
            return false;
        }

        // Git never looks inside an ignored folder, so a "!" rule cannot bring back a file under one.
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            if (Matches(path[..slash], isDirectory: true))
            {
                return true;
            }
        }

        return Matches(path, isDirectory: false);
    }

    private bool Matches(string path, bool isDirectory)
    {
        for (var i = _rules.Count - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (rule.DirectoryOnly && !isDirectory)
            {
                continue;
            }

            try
            {
                if (rule.Pattern.IsMatch(path))
                {
                    return !rule.Negated;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A pattern built to hang excludes nothing.
            }
        }

        return false;
    }

    private static string Translate(string glob)
    {
        var regex = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                while (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                }

                if (i + 1 < glob.Length && glob[i + 1] == '/')
                {
                    i++;
                    regex.Append("(?:.*/)?");
                }
                else
                {
                    regex.Append(".*");
                }
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else if (c == '[' && glob.IndexOf(']', i + 1) is var end and > 0)
            {
                // "[Bb]in" is in every Visual Studio .gitignore.
                var set = glob[(i + 1)..end].Replace("\\", "\\\\").Replace("[", "\\[");
                regex.Append('[').Append(set.StartsWith('!') ? "^" + set[1..] : set).Append(']');
                i = end;
            }
            else
            {
                if (c == '\\' && i + 1 < glob.Length)
                {
                    c = glob[++i];
                }

                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        return regex.ToString();
    }

    private sealed record Rule(Regex Pattern, bool Negated, bool DirectoryOnly);
}
