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
internal sealed record TfWorkspaceInfo(string Name, string? Collection, IReadOnlyList<TfMapping> Mappings)
{
    /// <summary>The server folders the workspace cloaks (leaves out).</summary>
    public IReadOnlyList<string> Cloaked { get; init; } = [];
}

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
/// <param name="Owner">Whose change it is, when tf says (<c>tf status -user:*</c>): the Source Control Explorer's User.</param>
/// <param name="Workspace">The workspace it's in, when tf says.</param>
internal sealed record TfChange(string LocalPath, string? ServerPath, IReadOnlyList<string> ChangeTypes, string? SourceServerPath = null, int? Version = null, string? Owner = null, string? Workspace = null)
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

/// <summary>An item of a server folder, from <c>tf dir</c>: a file, or a folder.</summary>
internal sealed record TfItem(string ServerPath, bool IsFolder)
{
    public string Name => ServerPath.TrimEnd('/') is var path && path.LastIndexOf('/') is >= 0 and var slash ? path[(slash + 1)..] : ServerPath;
}

/// <summary>
/// An item's properties, from <c>tf properties</c>: what the workspace has (its local path and the changeset it got) and
/// what the server has (the latest changeset, when it was checked in, its lock).
/// </summary>
internal sealed record TfProperties(string ServerPath, bool IsFolder)
{
    /// <summary>Where the workspace has it; null when it isn't mapped.</summary>
    public string? LocalPath { get; init; }

    /// <summary>The changeset the workspace has (0 or null: not downloaded).</summary>
    public int? LocalChangeset { get; init; }

    /// <summary>The latest changeset on the server.</summary>
    public int? ServerChangeset { get; init; }

    /// <summary>The workspace's pending change on it, as tf names it (<c>none</c> for none).</summary>
    public string? Change { get; init; }

    /// <summary>When its latest version was checked in, as tf wrote it.</summary>
    public string? LastModified { get; init; }

    public string? Lock { get; init; }

    public string? LockOwner { get; init; }

    public long? Size { get; init; }

    /// <summary>A file's encoding (<c>utf-8</c>, <c>binary</c>…).</summary>
    public string? FileType { get; init; }

    /// <summary>The classic IDE's Latest column: whether the workspace has the latest version.</summary>
    public string Latest =>
        LocalChangeset is null or 0 ? "Not downloaded"
        : ServerChangeset is not { } server || LocalChangeset >= server ? "Yes"
        : "No";
}

/// <summary>A shelveset: its name and owner (<c>name;owner</c> names it to tf) and its comment.</summary>
internal sealed record TfShelveset(string Name, string Owner, string? Comment)
{
    /// <summary>How tf names it: <c>name;owner</c>.</summary>
    public string Spec => $"{Name};{Owner}";
}

/// <summary>A branch in <c>tf branches</c>' tree.</summary>
/// <param name="ServerPath">Its server path.</param>
/// <param name="Depth">How far it is from the root (0), by tf's indentation.</param>
/// <param name="FromVersion">The changeset it was branched from, when tf says.</param>
/// <param name="IsCurrent">Whether it's the item asked about (tf marks it <c>&gt;&gt; … &lt;&lt;</c>).</param>
internal sealed record TfBranch(string ServerPath, int Depth, int? FromVersion, bool IsCurrent);

/// <summary>A changeset that can be merged, from <c>tf merge -candidate</c>.</summary>
/// <param name="Changeset">Its number.</param>
/// <param name="Partial">Some of its changes are merged already (tf's asterisk).</param>
/// <param name="Author">Who checked it in.</param>
/// <param name="Date">When, as tf wrote it.</param>
internal sealed record TfCandidate(int Changeset, bool Partial, string Author, string Date)
{
    public string Comment { get; init; } = string.Empty;
}

/// <summary>A changeset of the history, from <c>tf history -format:detailed</c> or <c>tf changeset</c>.</summary>
/// <param name="Number">Its number.</param>
/// <param name="User">Who checked it in.</param>
/// <param name="Date">When, as tf wrote it (<see cref="TfDates"/>).</param>
/// <param name="Comment">Its comment, all of its lines.</param>
/// <param name="Changes">What it changed: in the history, only of the item asked about.</param>
internal sealed record TfChangeset(int Number, string User, string Date, string Comment, IReadOnlyList<TfChangesetItem> Changes);

/// <summary>An item a changeset changed: how (<c>edit</c>, <c>merge, edit</c>) and its server path then.</summary>
internal sealed record TfChangesetItem(string Change, string ServerPath);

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
    /// <c>tf resolve -preview</c>: a line per conflict, its path (local, server, or a name under a folder's line) and what
    /// conflicts, <c>path: The item content has changed</c>. Lines that name no item are left out.
    /// </summary>
    public static IReadOnlyList<TfConflictLine> ParseConflicts(string text)
    {
        var conflicts = new List<TfConflictLine>();
        string? folder = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0)
            {
                folder = line.EndsWith(':') && IsRooted(line) ? line[..^1] : line.Length == 0 ? null : folder;
                continue;
            }

            var (path, description) = (line[..colon].Trim(), line[(colon + 2)..].Trim());
            if (!IsRooted(path))
            {
                if (path.StartsWith("TF", StringComparison.Ordinal) && path.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0)
                {
                    continue; // an error: "TF10141: …"
                }

                path = folder is null ? path : folder + (folder.Contains('\\') ? '\\' : '/') + path;
            }

            if (!conflicts.Any(c => c.Path == path))
            {
                conflicts.Add(new TfConflictLine(path, description));
            }
        }

        return conflicts;
    }

    /// <summary>Whether tf wrote a whole path: a server's (<c>$/…</c>), a Unix or a Windows one.</summary>
    internal static bool IsRooted(string path) =>
        path.StartsWith("$/", StringComparison.Ordinal) || path.StartsWith('/') || path.StartsWith(@"\\", StringComparison.Ordinal)
        || (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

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
        var cloaked = new List<string>();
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
            else if (MappingLine().Match(line) is { Success: true } cloak && cloak.Groups["cloaked"].Success)
            {
                cloaked.Add(cloak.Groups["server"].Value.TrimEnd());
            }
        }

        return name is null || mappings.Count == 0 ? null : new TfWorkspaceInfo(name, collection, mappings) { Cloaked = cloaked };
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
                    target.Add(new TfChange(path, server, ChangeTypes(fields.GetValueOrDefault("Change")), fields.GetValueOrDefault("Source item"), version, Text(fields, "User"), Text(fields, "Workspace")));
                }
            }
            else if (fields is not null && server is not null)
            {
                // A shelveset's change has no local item: its server path says where it goes.
                target.Add(new TfChange(string.Empty, server, ChangeTypes(fields.GetValueOrDefault("Change")), fields.GetValueOrDefault("Source item"), version, Text(fields, "User"), Text(fields, "Workspace")));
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
                    int.TryParse((string?)c.Attribute("version"), System.Globalization.CultureInfo.InvariantCulture, out var version) && version > 0 ? version : null,
                    (string?)c.Attribute("owner") is { Length: > 0 } owner ? owner : null,
                    (string?)c.Attribute("workspace") is { Length: > 0 } workspace ? workspace : null)),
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

    /// <summary>
    /// <c>tf dir $/path</c>: a <c>$/path:</c> line, then <c>$name</c> per folder and <c>name</c> per file, then
    /// <c>N item(s)</c>. With several paths, each has its <c>$/path:</c> line.
    /// </summary>
    public static IReadOnlyList<TfItem> ParseDirItems(string text)
    {
        var items = new List<TfItem>();
        string? folder = null;
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || ItemCount().IsMatch(line))
            {
                continue;
            }

            if (line.StartsWith("$/", StringComparison.Ordinal) && line.EndsWith(':'))
            {
                folder = line[..^1].TrimEnd('/');
            }
            else if (folder is not null)
            {
                var isFolder = line.StartsWith('$');
                var name = isFolder ? line[1..] : line;
                items.Add(new TfItem(folder + "/" + name, isFolder));
            }
        }

        return items;
    }

    /// <summary>
    /// <c>tf properties</c>: per item, a <c>Local information:</c> block (its local path, the changeset the workspace has,
    /// its pending change) and a <c>Server information:</c> block (the latest changeset, the lock, when it was last checked
    /// in, its type and size), each line <c>  Label: value</c>. An item the workspace doesn't have has no local block, or
    /// one without a local path.
    /// </summary>
    public static IReadOnlyList<TfProperties> ParseProperties(string text)
    {
        var items = new List<TfProperties>();
        Dictionary<string, string>? local = null;
        Dictionary<string, string>? server = null;
        Dictionary<string, string>? current = null;

        void Flush()
        {
            if ((server ?? local) is { } fields && Text(fields, "Server path") is { } path)
            {
                var type = Text(server ?? local!, "Type") ?? Text(local ?? server!, "Type");
                items.Add(new TfProperties(path.TrimEnd(), string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase))
                {
                    LocalPath = local is null ? null : Text(local, "Local path"),
                    LocalChangeset = local is null ? null : Number(Text(local, "Changeset")),
                    Change = local is null ? null : Text(local, "Change"),
                    ServerChangeset = server is null ? null : Number(Text(server, "Changeset")),
                    LastModified = server is null ? null : Text(server, "Last modified"),
                    Lock = server is null ? null : Text(server, "Lock"),
                    LockOwner = server is null ? null : Text(server, "Lock owner"),
                    Size = server is not null && long.TryParse(Text(server, "Size"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : null,
                    FileType = server is null ? null : Text(server, "File type"),
                });
            }

            local = server = current = null;
        }

        foreach (var line in Lines(text))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Local information", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                current = local = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            else if (trimmed.StartsWith("Server information", StringComparison.OrdinalIgnoreCase))
            {
                if (server is not null)
                {
                    Flush(); // an item with no local block follows one that had both
                }

                current = server = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            else if (current is not null && Field().Match(line) is { Success: true } field)
            {
                current[field.Groups["label"].Value.Trim()] = field.Groups["value"].Value.Trim();
            }
        }

        Flush();
        return items;
    }

    private static string? Text(Dictionary<string, string> fields, string label) =>
        fields.TryGetValue(label, out var value) && value.Length > 0 ? value : null;

    private static int? Number(string? text) =>
        int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>
    /// <c>tf branches</c>: a line per branch, indented under the one it was branched from, with
    /// <c>Branched from version N</c> after it; the item asked about stands between <c>&gt;&gt;</c> and <c>&lt;&lt;</c>.
    /// </summary>
    public static IReadOnlyList<TfBranch> ParseBranches(string text)
    {
        var branches = new List<TfBranch>();
        var indents = new Stack<int>();
        foreach (var line in Lines(text))
        {
            if (BranchLine().Match(line) is not { Success: true } match)
            {
                continue;
            }

            var indent = 0;
            foreach (var c in match.Groups["indent"].Value)
            {
                indent = c == '\t' ? (indent / 8 * 8) + 8 : indent + 1;
            }

            while (indents.Count > 0 && indents.Peek() >= indent)
            {
                indents.Pop();
            }

            branches.Add(new TfBranch(match.Groups["path"].Value, indents.Count, Number(match.Groups["version"].Value), match.Groups["indent"].Value.Contains(">>", StringComparison.Ordinal)));
            indents.Push(indent);
        }

        return branches;
    }

    /// <summary>
    /// The branches that <paramref name="branches"/>' current one merges with by itself, as the classic IDE's Target branch
    /// lists them: the one it was branched from, then the ones branched from it.
    /// </summary>
    public static IReadOnlyList<string> RelatedBranches(IReadOnlyList<TfBranch> branches)
    {
        var current = branches.ToList().FindIndex(b => b.IsCurrent);
        if (current < 0)
        {
            return [];
        }

        var depth = branches[current].Depth;
        return
        [
            .. branches.Take(current).Reverse().Where(b => b.Depth == depth - 1).Take(1).Select(b => b.ServerPath),
            .. branches.Skip(current + 1).TakeWhile(b => b.Depth > depth).Where(b => b.Depth == depth + 1).Select(b => b.ServerPath),
        ];
    }

    /// <summary><c>tf merge -candidate</c>: a table of changeset, author and date, an asterisk marking a partly merged one; the oldest first.</summary>
    public static IReadOnlyList<TfCandidate> ParseCandidates(string text) =>
    [
        .. ParseTable(text)
            .Where(r => r.Length >= 3)
            .Select(r => (Row: r, Number: Number(r[0].Trim('*', ' '))))
            .Where(r => r.Number is not null)
            .Select(r => new TfCandidate(r.Number!.Value, r.Row[0].Contains('*'), r.Row[1], r.Row[2]))
            .OrderBy(c => c.Changeset),
    ];

    /// <summary>The comments of <c>tf history -format:brief</c>, by changeset: the table's last column.</summary>
    public static Dictionary<int, string> ParseComments(string text)
    {
        var comments = new Dictionary<int, string>();
        foreach (var row in ParseTable(text))
        {
            if (row.Length >= 4 && Number(row[0]) is { } changeset)
            {
                comments[changeset] = row[^1];
            }
        }

        return comments;
    }

    /// <summary>Whether <c>tf workspaces -format:detailed</c> says the workspace is on the server (<c>Location   : Server</c>).</summary>
    public static bool IsServerWorkspace(string text) => Lines(text).Any(l => LocationLine().IsMatch(l));

    /// <summary>
    /// <c>tf history -format:detailed</c> and <c>tf changeset</c>: per changeset (a line of dashes above each in the
    /// history) its <c>Changeset</c>, <c>User</c> and <c>Date</c>, then the parts <c>Comment:</c> and <c>Items:</c>, whose
    /// lines are indented by two spaces, and others (check-in notes, policy warnings).
    /// </summary>
    public static IReadOnlyList<TfChangeset> ParseChangesets(string text)
    {
        var changesets = new List<TfChangeset>();
        int? number = null;
        string user = string.Empty, date = string.Empty, part = string.Empty;
        List<string> comment = [];
        List<TfChangesetItem> items = [];

        void Flush()
        {
            if (number is { } n)
            {
                changesets.Add(new TfChangeset(n, user, date, string.Join('\n', comment).Trim('\n'), items));
            }

            (number, user, date, part, comment, items) = (null, string.Empty, string.Empty, string.Empty, [], []);
        }

        foreach (var line in Lines(text))
        {
            if (line.StartsWith("  ", StringComparison.Ordinal) || line.Length == 0)
            {
                if (part == "Comment")
                {
                    comment.Add(line.Length > 2 ? line[2..].TrimEnd() : string.Empty);
                }
                else if (part == "Items" && line.IndexOf("$/", StringComparison.Ordinal) is > 0 and var path)
                {
                    items.Add(new TfChangesetItem(line[..path].Trim(), VersionSuffix().Replace(line[path..].TrimEnd(), string.Empty)));
                }
            }
            else if (HeaderLine().Match(line) is { Success: true } header)
            {
                var value = header.Groups["value"].Value.Trim();
                part = header.Groups["label"].Value;
                switch (part)
                {
                    case "Changeset":
                        Flush();
                        number = Number(value);
                        break;
                    case "User":
                        user = value;
                        break;
                    case "Date":
                        date = value;
                        break;
                }
            }
        }

        Flush();
        return changesets;
    }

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

    [GeneratedRegex(@"^(?<indent>[\s>]*)(?<path>\$/.*?)(\s+Branched from version (?<version>\d+))?\s*(<<)?\s*$")]
    private static partial Regex BranchLine();

    [GeneratedRegex(@"-+")]
    private static partial Regex DashRun();

    [GeneratedRegex(@";[CX]\d+$")]
    private static partial Regex VersionSuffix();

    [GeneratedRegex(@"^\s*Location\s*:\s*Server\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LocationLine();

    [GeneratedRegex(@"^(?<label>\w[^:]*?)\s*:(?<value>.*)$")]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^\d+ item\(s\)$")]
    private static partial Regex ItemCount();
}

/// <summary>A conflict as <c>tf resolve -preview</c> lists it: the path as tf wrote it, and what conflicts.</summary>
internal sealed record TfConflictLine(string Path, string Description);
