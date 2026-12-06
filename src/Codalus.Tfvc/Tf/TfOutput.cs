using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Codalus.Tfvc.Tf;

/// <summary>A working folder: a server path mapped to a local folder.</summary>
internal sealed record TfMapping(string ServerPath, string LocalPath);

/// <summary>The workspace a folder belongs to, from <c>tf workfold</c>.</summary>
/// <param name="Name">The workspace's name.</param>
/// <param name="Collection">The collection's (server's) URL, when tf says.</param>
/// <param name="Mappings">Its working folders, cloaked ones left out.</param>
internal sealed record TfWorkspaceInfo(string Name, string? Collection, IReadOnlyList<TfMapping> Mappings);

/// <summary>A workspace in <c>tf workspaces -format:brief</c>'s table.</summary>
internal sealed record TfWorkspaceRow(string Name, string Owner, string Computer, string Comment);

/// <summary>A working folder of a workspace: a server folder mapped to a local one, or cloaked (left out).</summary>
internal sealed record TfWorkingFolder(string ServerPath, string LocalPath, bool Cloaked);

/// <summary>A pending (or detected) change of a file.</summary>
/// <param name="LocalPath">The file.</param>
/// <param name="ServerPath">Its server path, without a version.</param>
/// <param name="ChangeTypes">tf's change types, lower case: <c>edit</c>, <c>add</c>, <c>delete</c>, <c>rename</c>…</param>
/// <param name="SourceServerPath">A renamed file's old server path.</param>
/// <param name="Version">The changeset the change is based on (none for a new file): a shelved file's compare reads it.</param>
internal sealed record TfChange(string LocalPath, string? ServerPath, IReadOnlyList<string> ChangeTypes, string? SourceServerPath = null, int? Version = null)
{
    /// <summary>Whether the repository has no version of it yet (an add, a branch, an undelete).</summary>
    public bool IsNew => ChangeTypes.Any(t => t is "add" or "branch" or "undelete");

    /// <summary>The letter the Source Control Providers window shows.</summary>
    public string Letter =>
        ChangeTypes.Contains("delete") ? "D"
        : IsNew ? "A"
        : ChangeTypes.Contains("rename") ? "R"
        : ChangeTypes.Any(t => t is "edit" or "merge" or "rollback" or "encoding" or "property") ? "M"
        : ChangeTypes.Contains("lock") ? "L"
        : "M";

    /// <summary>The hover text: the change types, and where a renamed file came from.</summary>
    public string Tooltip =>
        string.Join(", ", ChangeTypes) + (SourceServerPath is null ? string.Empty : $" (from {SourceServerPath})");
}

/// <summary>A shelveset: its name and owner (<c>name;owner</c> names it to tf) and its comment.</summary>
internal sealed record TfShelveset(string Name, string Owner, string? Comment)
{
    /// <summary>How tf names it: <c>name;owner</c>.</summary>
    public string Spec => $"{Name};{Owner}";
}

/// <summary>A workspace's changes under a folder, from <c>tf status</c>.</summary>
/// <param name="Pending">The pending changes.</param>
/// <param name="Detected">Changes a local workspace saw on disk that aren't pending yet (new and deleted files).</param>
internal sealed record TfStatus(IReadOnlyList<TfChange> Pending, IReadOnlyList<TfChange> Detected)
{
    public static TfStatus Empty { get; } = new([], []);
}

/// <summary>Reads tf's output. tf runs with English text (<c>VSLANG=1033</c>), so the detailed format's labels are known.</summary>
internal static partial class TfOutput
{
    /// <summary>
    /// <c>tf workfold &lt;folder&gt;</c>: a <c>Workspace</c> line (tf.exe adds the owner in parentheses), a
    /// <c>Collection</c> (tf.exe) or <c>Server</c> (Team Explorer Everywhere) line, then <c> $/server: local</c> per working
    /// folder, <c>(cloaked)</c> first for cloaked ones. Null when there's no workspace.
    /// </summary>
    public static TfWorkspaceInfo? ParseWorkfold(string text)
    {
        string? name = null;
        string? collection = null;
        var mappings = new List<TfMapping>();
        foreach (var line in Lines(text))
        {
            if (WorkspaceLine().Match(line) is { Success: true } workspace)
            {
                name = workspace.Groups["name"].Value.Trim();
            }
            else if (CollectionLine().Match(line) is { Success: true } server)
            {
                collection = server.Groups["url"].Value;
            }
            else if (MappingLine().Match(line) is { Success: true } mapping && !mapping.Groups["cloaked"].Success && mapping.Groups["local"].Value.Trim() is { Length: > 0 } local)
            {
                mappings.Add(new TfMapping(mapping.Groups["server"].Value.TrimEnd(), local));
            }
        }

        return name is null || mappings.Count == 0 ? null : new TfWorkspaceInfo(name, collection, mappings);
    }

    /// <summary>Every working folder <c>tf workfold</c> lists, cloaked ones too, in its order.</summary>
    public static IReadOnlyList<TfWorkingFolder> ParseWorkingFolders(string text) =>
    [
        .. Lines(text).Select(l => MappingLine().Match(l)).Where(m => m.Success)
            .Select(m => new TfWorkingFolder(m.Groups["server"].Value.TrimEnd(), m.Groups["local"].Value.Trim(), m.Groups["cloaked"].Success)),
    ];

    /// <summary><c>tf workspaces -format:brief</c>: name, owner, computer and comment per workspace.</summary>
    public static IReadOnlyList<TfWorkspaceRow> ParseWorkspaceRows(string text) =>
        [.. ParseTable(text).Where(r => r.Length >= 3 && r[0].Length > 0).Select(r => new TfWorkspaceRow(r[0], r[1], r[2], r.Length > 3 ? r[3] : string.Empty))];

    /// <summary>
    /// tf.exe's <c>tf status /format:detailed</c>: a block per change, its server path (<c>$/…;C12</c>) then indented
    /// <c>Label : value</c> lines (<c>Change</c>, <c>Local item : [MACHINE] C:\…</c>, <c>Source item</c> for a rename). A
    /// local workspace's detected changes follow a <c>Detected Changes:</c> heading.
    /// </summary>
    public static TfStatus ParseDetailed(string text)
    {
        var pending = new List<TfChange>();
        var detected = new List<TfChange>();
        var target = pending;
        string? server = null;
        int? version = null;
        Dictionary<string, string>? fields = null;

        void Flush()
        {
            if (fields is not null && fields.TryGetValue("Local item", out var local))
            {
                var path = MachinePrefix().Replace(local, string.Empty).Trim();
                if (path.Length > 0 || server is not null)
                {
                    target.Add(new TfChange(path, server, ChangeTypes(fields.GetValueOrDefault("Change")), fields.GetValueOrDefault("Source item"), version));
                }
            }
            else if (fields is not null && server is not null)
            {
                // A shelveset's change has no local item: its server path says where it goes.
                target.Add(new TfChange(string.Empty, server, ChangeTypes(fields.GetValueOrDefault("Change")), fields.GetValueOrDefault("Source item"), version));
            }

            server = null;
            version = null;
            fields = null;
        }

        foreach (var line in Lines(text))
        {
            if (line.Trim().StartsWith("Detected Changes", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                target = detected;
            }
            else if (line.StartsWith("$/", StringComparison.Ordinal))
            {
                Flush();
                version = VersionSuffix().Match(line.Trim()) is { Success: true } suffix && suffix.Value.StartsWith(";C", StringComparison.Ordinal)
                    && int.TryParse(suffix.Value[2..], System.Globalization.CultureInfo.InvariantCulture, out var changeset) ? changeset : null;
                server = VersionSuffix().Replace(line.Trim(), string.Empty);
                fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            else if (fields is not null && Field().Match(line) is { Success: true } field)
            {
                fields[field.Groups["label"].Value.Trim()] = field.Groups["value"].Value.Trim();
            }
        }

        Flush();
        return new TfStatus(pending, detected);
    }

    /// <summary>
    /// Team Explorer Everywhere's <c>tf status -format:xml</c>: <c>&lt;pending-change&gt;</c> elements under
    /// <c>&lt;pending-changes&gt;</c> and <c>&lt;candidate-pending-changes&gt;</c>, with <c>local-item</c>,
    /// <c>server-item</c>, <c>change-type</c> and, for a rename, <c>source-item</c>.
    /// </summary>
    /// <exception cref="FormatException">The output isn't that XML.</exception>
    public static TfStatus ParseXml(string text)
    {
        var start = text.IndexOf("<?xml", StringComparison.Ordinal) is >= 0 and var declaration ? declaration : text.IndexOf("<status", StringComparison.Ordinal);
        if (start < 0)
        {
            return text.Contains("no pending changes", StringComparison.OrdinalIgnoreCase) ? TfStatus.Empty : throw new FormatException("tf status wrote no XML.");
        }

        XDocument document;
        try
        {
            document = XDocument.Parse(text[start..]);
        }
        catch (XmlException ex)
        {
            throw new FormatException("tf status wrote XML that couldn't be read: " + ex.Message, ex);
        }

        static List<TfChange> Changes(XElement? parent) =>
        [
            .. (parent?.Elements("pending-change") ?? [])
                .Where(c => !string.IsNullOrEmpty((string?)c.Attribute("local-item")) || !string.IsNullOrEmpty((string?)c.Attribute("server-item")))
                .Select(c => new TfChange(
                    (string?)c.Attribute("local-item") ?? string.Empty,
                    (string?)c.Attribute("server-item"),
                    ChangeTypes((string?)c.Attribute("change-type")),
                    (string?)c.Attribute("source-item") is { Length: > 0 } source ? source : null,
                    int.TryParse((string?)c.Attribute("version"), System.Globalization.CultureInfo.InvariantCulture, out var version) && version > 0 ? version : null)),
        ];

        var root = document.Root;
        return new TfStatus(Changes(root?.Element("pending-changes")), Changes(root?.Element("candidate-pending-changes")));
    }

    /// <summary>
    /// <c>tf workspaces -format:brief</c>: a table under a line of dashes per column (<c>---- ----- --------</c>); the
    /// first column is the workspace's name. Owners have spaces, so the column is cut at its dashes' width.
    /// </summary>
    public static IReadOnlyList<string> ParseWorkspaces(string text)
    {
        var lines = Lines(text);
        var dashes = Array.FindIndex(lines, l => DashLine().IsMatch(l));
        if (dashes < 0)
        {
            return [];
        }

        var width = lines[dashes].TrimStart().IndexOf(' ', StringComparison.Ordinal) is > 0 and var w ? w : lines[dashes].Trim().Length;
        return
        [
            .. lines.Skip(dashes + 1)
                .TakeWhile(l => l.Trim().Length > 0 && !l.StartsWith("Collection", StringComparison.OrdinalIgnoreCase))
                .Select(l => (l.Length > width ? l[..width] : l).Trim())
                .Where(n => n.Length > 0),
        ];
    }

    /// <summary>
    /// A table tf writes with <c>-format:brief</c>: the line of dashes under the header marks each column's width, as names
    /// and owners have spaces; the last column takes the rest of the line. The rows end at a blank line.
    /// </summary>
    public static IReadOnlyList<string[]> ParseTable(string text)
    {
        var lines = Lines(text);
        var dashes = Array.FindIndex(lines, l => DashLine().IsMatch(l));
        if (dashes < 0)
        {
            return [];
        }

        var columns = DashRun().Matches(lines[dashes]).Select(m => m.Index).ToList();
        return
        [
            .. lines.Skip(dashes + 1)
                .TakeWhile(l => l.Trim().Length > 0)
                .Select(l => columns.Select((start, i) =>
                {
                    var end = i + 1 < columns.Count ? columns[i + 1] : l.Length;
                    return start >= l.Length ? string.Empty : l[start..Math.Min(end, l.Length)].Trim();
                }).ToArray()),
        ];
    }

    /// <summary><c>tf shelvesets -format:brief</c>: name, owner and comment per shelveset.</summary>
    public static IReadOnlyList<TfShelveset> ParseShelvesets(string text) =>
        [.. ParseTable(text).Where(r => r.Length >= 2 && r[0].Length > 0).Select(r => new TfShelveset(r[0], r[1], r.Length > 2 && r[2].Length > 0 ? r[2] : null))];

    /// <summary><c>tf dir $/path -folders</c>: a <c>$/path:</c> line, then <c>$name</c> per folder, then <c>N item(s)</c>.</summary>
    public static IReadOnlyList<string> ParseDir(string text) =>
    [
        .. Lines(text).Select(l => l.Trim())
            .Where(l => l.Length > 1 && l[0] == '$' && l[1] != '/' && !l.EndsWith(':'))
            .Select(l => l[1..]),
    ];

    /// <summary>The first line worth showing of a failed tf's error (or output).</summary>
    public static string FirstLine(string error, string output) =>
        Lines(error).Concat(Lines(output)).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;

    private static List<string> ChangeTypes(string? text) =>
        [.. (text ?? string.Empty).Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(t => t.ToLowerInvariant())];

    private static string[] Lines(string text) => text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');

    [GeneratedRegex(@"^\s*Workspace\s*:\s*(?<name>.+?)(\s+\([^)]*\))?\s*$")]
    private static partial Regex WorkspaceLine();

    [GeneratedRegex(@"^\s*(Collection|Server)\s*:\s*(?<url>\S+)")]
    private static partial Regex CollectionLine();

    [GeneratedRegex(@"^\s*(?<cloaked>\(cloaked\)\s*)?(?<server>\$/[^:]*):(?<local>.*)$")]
    private static partial Regex MappingLine();

    [GeneratedRegex(@"^\s+(?<label>[^:]+?)\s*:(?<value>.*)$")]
    private static partial Regex Field();

    [GeneratedRegex(@"^\[[^\]]*\]\s*")]
    private static partial Regex MachinePrefix();

    [GeneratedRegex(@"^\s*-+(\s+-+)*\s*$")]
    private static partial Regex DashLine();

    [GeneratedRegex(@"-+")]
    private static partial Regex DashRun();

    [GeneratedRegex(@";[CX]\d+$")]
    private static partial Regex VersionSuffix();
}
