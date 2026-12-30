using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Codalus.Tfvc;

/// <summary>
/// The files TFVC leaves alone when it looks for new ones: build output, per-user files and the like, as a server excludes
/// them by default, and what the <c>.tfignore</c> files say. A <c>.tfignore</c> applies to its folder and the ones below:
/// a pattern a line (<c>*</c>, <c>?</c>, a path), <c>\</c> first for its own folder only, <c>!</c> first to take an
/// exclusion back, <c>#</c> for a comment. The last line that matches wins, a deeper file's over the ones above.
/// </summary>
internal sealed class IgnoreRules
{
    public const string FileName = ".tfignore";

    /// <summary>A pattern a line, as a <c>.tfignore</c>'s.</summary>
    private const string Defaults = """
        bin
        obj
        packages
        node_modules
        TestResults
        $tf
        .tf
        .vs
        .git
        .idea
        .codalus
        .sonarqube
        _ReSharper*
        *.suo
        *.user
        *.userprefs
        *.vsp
        *.vspx
        *.psess
        *.ncb
        *.sdf
        *.opensdf
        *.ipch
        *.aps
        *.cachefile
        *.lastcodeanalysissucceeded
        *.dbmdl
        *.jfm
        *.bak
        *.binlog
        *.log
        *.tmp
        ~$*
        *~
        .DS_Store
        Thumbs.db
        """;

    private readonly ConcurrentDictionary<string, List<Rule>> _files = new(ExcludedChanges.PathComparer);
    private readonly string _root;
    private readonly List<Rule> _defaults;

    /// <param name="root">The working folder: the <c>.tfignore</c> files in it and below count.</param>
    public IgnoreRules(string root)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _defaults = Read(_root, Defaults);
    }

    /// <summary>Whether a file or folder is left out, by itself or because a folder it's in is.</summary>
    public bool Matches(string path)
    {
        for (var current = Path.GetFullPath(path); current.Length > _root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (MatchesItself(current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a file or folder is left out by its own name or path, its folders not asked: for a walk that asked them.</summary>
    public bool MatchesItself(string path)
    {
        // The deepest folder's rules first, and in a file the last line first: the first that matches decides.
        for (var folder = Path.GetDirectoryName(path); folder is not null && folder.Length >= _root.Length; folder = Path.GetDirectoryName(folder))
        {
            if (Decide(_files.GetOrAdd(folder, ReadFile), path) is { } decided)
            {
                return decided;
            }
        }

        return Decide(_defaults, path) ?? false;
    }

    private static bool? Decide(List<Rule> rules, string path)
    {
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            if (rules[i].Matches(path))
            {
                return rules[i].Ignore;
            }
        }

        return null;
    }

    private static List<Rule> ReadFile(string folder)
    {
        try
        {
            var file = Path.Combine(folder, FileName);
            return File.Exists(file) ? Read(folder, File.ReadAllText(file)) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<Rule> Read(string folder, string text)
    {
        List<Rule> rules = [];
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Replace('/', '\\');
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var ignore = line[0] != '!';
            line = ignore ? line : line[1..].TrimStart();
            var here = line.StartsWith('\\');
            line = line.Trim('\\');
            if (line.Length > 0)
            {
                rules.Add(new Rule(ignore, Pattern(folder, line, here)));
            }
        }

        return rules;
    }

    private static Regex Pattern(string folder, string pattern, bool here)
    {
        var separator = Regex.Escape(Path.DirectorySeparatorChar.ToString());
        var text = new StringBuilder("^").Append(Regex.Escape(folder)).Append(separator);
        if (!here)
        {
            text.Append("(.*").Append(separator).Append(")?");
        }

        foreach (var c in pattern)
        {
            text.Append(c switch
            {
                '*' => $"[^{separator}]*",
                '?' => $"[^{separator}]",
                '\\' => separator,
                _ => Regex.Escape(c.ToString()),
            });
        }

        // No matter the letters' case: TFVC's own rule, whatever the file system's.
        return new Regex(text.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    private sealed record Rule(bool Ignore, Regex Regex)
    {
        public bool Matches(string path) => Regex.IsMatch(path);
    }
}
