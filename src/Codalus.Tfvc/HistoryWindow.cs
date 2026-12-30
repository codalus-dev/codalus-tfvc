using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// View History, as the classic IDE's History window: a document tab per file or folder (plugin API 1.7.0) with its
/// changesets, newest first, and what to do with them: view a version, compare it with the one before (or two selected
/// ones with each other, or one with the local file), get it, and see everything a changeset changed. The table's row menu
/// (<c>view/row</c>, <c>viewTable</c> <see cref="ChangesetsTable"/>) has the toolbar's commands, <c>tfvc.changeset.*</c>.
/// </summary>
internal sealed class HistoryWindow(IPluginContext context, ITfvcHost host, Func<Func<CancellationToken, Task>, CancellationToken, Task> guard)
{
    /// <summary>What the documents' view ids start with; the item's path follows.</summary>
    public const string ViewIdPrefix = "tfvc.history:";

    public const string ChangesetsTable = "tfvcChangesets";
    public const string FilesTable = "tfvcChangesetFiles";

    /// <summary>The actions of the toolbar and the row menu: <c>tfvc.changeset.&lt;action&gt;</c>.</summary>
    internal static readonly string[] Actions = ["view", "compare", "compareLocal", "details", "get"];

    /// <summary>How many changesets are read at first, and more each time <c>Show More</c> is clicked.</summary>
    internal const int Page = 100;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Document> _documents = new(StringComparer.Ordinal);

    /// <summary>Opens the history of a local path or a server one, or brings it to the front, and reads it.</summary>
    public async Task ShowAsync(string item, bool isFolder, CancellationToken cancellationToken)
    {
        var viewId = ViewIdPrefix + item;
        Document document;
        lock (_lock)
        {
            if (!_documents.TryGetValue(viewId, out document!))
            {
                document = new Document(viewId, item, isFolder);
                document.Events = context.Window.OnViewEvent(viewId, (e, ct) => guard(ct => OnEventAsync(document, e, ct), ct));
                _documents[viewId] = document;
            }
        }

        Render(document);
        await context.Window.ShowViewDocumentAsync(new ViewDocumentOptions(viewId, "History - " + NameOf(item)) { Icon = "history", Tooltip = item }, cancellationToken).ConfigureAwait(false);
        await ReadAsync(document, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs an action on the changesets (or, for <c>compare</c>, the changed files) a row menu names.</summary>
    public async Task ActAsync(string action, string? viewId, string? table, IReadOnlyList<string> rows, CancellationToken cancellationToken)
    {
        Document? document;
        lock (_lock)
        {
            document = viewId is null ? null : _documents.GetValueOrDefault(viewId);
        }

        if (document is null || rows.Count == 0)
        {
            throw new TfvcMessage("Select a changeset first.");
        }

        var workspace = host.Workspace ?? throw new TfvcMessage(host.Problem ?? "The open solution isn't in a TFVC workspace.");
        if (table == FilesTable)
        {
            if (document.Details is { } shown && shown.Changes.FirstOrDefault(c => c.ServerPath == rows[0]) is { } file)
            {
                await CompareWithPreviousAsync(workspace, shown.Number, file, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var changesets = document.Changesets ?? [];
        var chosen = rows.Select(r => changesets.FirstOrDefault(c => Id(c) == r)).OfType<TfChangeset>().ToList();
        if (chosen.Count == 0)
        {
            throw new TfvcMessage("Select a changeset first.");
        }

        switch (action)
        {
            case "details":
                await ShowDetailsAsync(document, workspace, chosen[0], cancellationToken).ConfigureAwait(false);
                break;
            case "get":
                await GetAsync(document, workspace, chosen[0], cancellationToken).ConfigureAwait(false);
                break;
            case "view" or "compare" or "compareLocal" when document.IsFolder:
                throw new TfvcMessage("A folder's versions aren't compared: open Changeset Details and pick a file.");
            case "view":
                await ViewAsync(workspace, chosen[0], cancellationToken).ConfigureAwait(false);
                break;
            case "compareLocal":
                await CompareWithLocalAsync(document, workspace, chosen[0], cancellationToken).ConfigureAwait(false);
                break;
            case "compare" when chosen.Count > 1:
                var (newer, older) = (chosen.MaxBy(c => c.Number)!, chosen.MinBy(c => c.Number)!);
                await DiffAsync(FileOf(newer).ServerPath, Title(older), await TextAsync(workspace, older, cancellationToken).ConfigureAwait(false), Title(newer), await TextAsync(workspace, newer, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                break;
            case "compare":
                var before = changesets.SkipWhile(c => c.Number >= chosen[0].Number).FirstOrDefault();
                await CompareWithPreviousAsync(workspace, chosen[0].Number, FileOf(chosen[0]), before, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private static string Id(TfChangeset changeset) => changeset.Number.ToString(CultureInfo.InvariantCulture);

    private static string NameOf(string item) => item.StartsWith('$') ? SourceControlExplorer.NameOf(item) : Path.GetFileName(item);

    /// <summary>What a changeset did to the file whose history this is, and the path it had then.</summary>
    private static TfChangesetItem FileOf(TfChangeset changeset) =>
        changeset.Changes is [var file, ..] ? file : throw new TfvcMessage($"tf doesn't say what changeset {Id(changeset)} changed in the file.");

    private static string Title(TfChangeset changeset) => $"{SourceControlExplorer.NameOf(FileOf(changeset).ServerPath)};C{Id(changeset)}";

    private static bool Is(TfChangesetItem item, string change) => item.Change.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Contains(change, StringComparer.OrdinalIgnoreCase);

    private async Task OnEventAsync(Document document, ViewEvent e, CancellationToken cancellationToken)
    {
        switch (e.ElementId, e.Kind)
        {
            case (var id, "close") when id == document.ViewId:
                lock (_lock)
                {
                    _documents.Remove(document.ViewId);
                }

                document.Reading?.Cancel();
                document.Events?.Dispose();
                break;
            case ("refresh", "click"):
                await ReadAsync(document, cancellationToken).ConfigureAwait(false);
                break;
            case ("more", "click"):
                document.Count += Page;
                await ReadAsync(document, cancellationToken).ConfigureAwait(false);
                break;
            case ("location", "change") when e.Value?.Trim() is { Length: > 0 } location && location != document.Item:
                // The other item gets a tab of its own; this one's box goes back to its own item (a value that doesn't
                // change leaves what was typed).
                document.Typed = location;
                Render(document);
                document.Typed = null;
                Render(document);
                await ShowLocationAsync(location, cancellationToken).ConfigureAwait(false);
                break;
            case ("closeDetails", "click"):
                document.Details = null;
                Render(document);
                break;
            case (ChangesetsTable, "select"):
                document.Selected = e.Value is { Length: > 0 } value
                    ? [.. value.Split(',').Select(i => int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).Where(n => n >= 0)]
                    : e.Row is { } row ? [row] : [];
                if (document.Details is not null && host.Workspace is { } workspace && SelectedRows(document) is [var only] && only != Id(document.Details))
                {
                    await ShowDetailsAsync(document, workspace, document.Changesets!.First(c => Id(c) == only), cancellationToken).ConfigureAwait(false);
                }

                break;
            case (ChangesetsTable, "activate") when e.Row is { } opened && opened < (document.Changesets?.Count ?? 0):
                await RunAsync("details", document, ChangesetsTable, [Id(document.Changesets![opened])], cancellationToken).ConfigureAwait(false);
                break;
            case (FilesTable, "activate") when e.Row is { } changed && changed < (document.Details?.Changes.Count ?? 0):
                await RunAsync("compare", document, FilesTable, [document.Details!.Changes[changed].ServerPath], cancellationToken).ConfigureAwait(false);
                break;
            case (var action, "click") when Actions.Contains(action):
                await RunAsync(action, document, ChangesetsTable, SelectedRows(document), cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Runs an action through its command, as the row menu does.</summary>
    private async Task RunAsync(string action, Document document, string table, IReadOnlyList<string> rows, CancellationToken cancellationToken) =>
        await context.Commands.ExecuteAsync("tfvc.changeset." + action, cancellationToken, document.ViewId, table, rows.ToArray()).ConfigureAwait(false);

    private static List<string> SelectedRows(Document document) =>
        document.Changesets is { } changesets ? [.. document.Selected.Where(i => i < changesets.Count).Select(i => Id(changesets[i]))] : [];

    /// <summary>Another item's history, by the path the user typed.</summary>
    private Task ShowLocationAsync(string location, CancellationToken cancellationToken)
    {
        if (location.StartsWith('$'))
        {
            var server = SourceControlExplorer.Normalize(location);
            var local = host.Workspace?.LocalPathOf(server);
            return ShowAsync(server, local is not null ? Directory.Exists(local) : !Path.HasExtension(server), cancellationToken);
        }

        if (!Path.IsPathFullyQualified(location) || host.Workspace?.Contains(location) != true)
        {
            throw new TfvcMessage($"{location} isn't a server path ($/…) or a file in the workspace's folders.");
        }

        return ShowAsync(Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)), Directory.Exists(location), cancellationToken);
    }

    private async Task ReadAsync(Document document, CancellationToken cancellationToken)
    {
        if (host.Workspace is not { } workspace)
        {
            document.Error = host.Problem ?? "The open solution isn't in a TFVC workspace.";
            Render(document);
            return;
        }

        var reading = new CancellationTokenSource();
        Interlocked.Exchange(ref document.Reading, reading)?.Cancel();
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, reading.Token);
        var selected = SelectedRows(document);
        document.IsReading = true;
        document.Error = null;
        Render(document);
        try
        {
            var read = await workspace.Tf.GetHistoryAsync(workspace.Info.Collection, document.Item, document.IsFolder, document.Count, workspace.Root, both.Token).ConfigureAwait(false);
            document.Changesets = read;
            document.Selected = [.. selected.Select(id => read.ToList().FindIndex(c => Id(c) == id)).Where(i => i >= 0)];
        }
        catch (TfException ex)
        {
            document.Error = ex.Message;
            throw;
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
            return; // read again, or closed
        }
        finally
        {
            if (ReferenceEquals(document.Reading, reading))
            {
                document.IsReading = false;
                Render(document);
            }
        }
    }

    private async Task ShowDetailsAsync(Document document, TfvcWorkspace workspace, TfChangeset changeset, CancellationToken cancellationToken)
    {
        document.Details = changeset with { Changes = [] };
        document.IsReadingDetails = true;
        Render(document);
        try
        {
            var read = await workspace.Tf.GetChangesetAsync(workspace.Info.Collection, changeset.Number, workspace.Root, cancellationToken).ConfigureAwait(false);
            if (document.Details?.Number == changeset.Number)
            {
                document.Details = read ?? changeset;
            }
        }
        catch (TfException)
        {
            if (document.Details?.Number == changeset.Number)
            {
                document.Details = changeset; // what the history knows of it
            }

            throw;
        }
        finally
        {
            if (document.Details is null || document.Details.Number == changeset.Number)
            {
                document.IsReadingDetails = false;
            }

            Render(document);
        }
    }

    /// <summary>A version of the file in the editor: a read-only temporary file.</summary>
    private async Task ViewAsync(TfvcWorkspace workspace, TfChangeset changeset, CancellationToken cancellationToken)
    {
        var name = SourceControlExplorer.NameOf(FileOf(changeset).ServerPath);
        var text = await TextAsync(workspace, changeset, cancellationToken).ConfigureAwait(false);
        var folder = Path.Combine(Path.GetTempPath(), "codalus-tfvc", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)};C{Id(changeset)}{Path.GetExtension(name)}");
        await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        await context.Commands.ExecuteAsync("workbench.openFile", cancellationToken, path).ConfigureAwait(false);
    }

    private async Task CompareWithLocalAsync(Document document, TfvcWorkspace workspace, TfChangeset changeset, CancellationToken cancellationToken)
    {
        var local = document.Item.StartsWith('$') ? workspace.LocalPathOf(document.Item) : document.Item;
        if (local is null || !File.Exists(local))
        {
            throw new TfvcMessage($"{NameOf(document.Item)} isn't in your workspace: get it first.");
        }

        var mine = FileText.Decode(await File.ReadAllBytesAsync(local, cancellationToken).ConfigureAwait(false)).Text;
        await DiffAsync(local, Title(changeset), await TextAsync(workspace, changeset, cancellationToken).ConfigureAwait(false), $"{NameOf(document.Item)} (local)", Checked(mine, NameOf(document.Item)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What a changeset changed in a file. The version before is <paramref name="before"/>'s when the history shows it (the
    /// file may have had another name then), else the one just before the changeset.
    /// </summary>
    private async Task CompareWithPreviousAsync(TfvcWorkspace workspace, int number, TfChangesetItem file, TfChangeset? before, CancellationToken cancellationToken)
    {
        var name = SourceControlExplorer.NameOf(file.ServerPath);
        var isNew = before is null && (Is(file, "add") || Is(file, "branch") || Is(file, "undelete"));
        string old, oldTitle;
        if (isNew)
        {
            (old, oldTitle) = (string.Empty, $"{name} (new)");
        }
        else if (before is not null && before.Changes.Count > 0 && !Is(FileOf(before), "delete"))
        {
            (old, oldTitle) = (await TextAsync(workspace, before, cancellationToken).ConfigureAwait(false), Title(before));
        }
        else
        {
            var version = "C" + (number - 1).ToString(CultureInfo.InvariantCulture);
            try
            {
                old = Checked(await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, file.ServerPath, version, workspace.Root, cancellationToken).ConfigureAwait(false), name);
            }
            catch (TfException ex) when (!ex.SignIn && Is(file, "rename"))
            {
                throw new TfvcMessage($"{name} had another name before changeset {number.ToString(CultureInfo.InvariantCulture)}: compare it from its own history, which knows both.");
            }

            oldTitle = $"{name};{version}";
        }

        var gone = Is(file, "delete");
        var text = gone ? string.Empty
            : Checked(await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, file.ServerPath, "C" + number.ToString(CultureInfo.InvariantCulture), workspace.Root, cancellationToken).ConfigureAwait(false), name);
        await DiffAsync(file.ServerPath, oldTitle, old, gone ? $"{name} (deleted)" : $"{name};C{number.ToString(CultureInfo.InvariantCulture)}", text, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> TextAsync(TfvcWorkspace workspace, TfChangeset changeset, CancellationToken cancellationToken)
    {
        var file = FileOf(changeset);
        var name = SourceControlExplorer.NameOf(file.ServerPath);
        return Is(file, "delete")
            ? throw new TfvcMessage($"Changeset {Id(changeset)} deleted {name}: pick an older one.")
            : Checked(await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, file.ServerPath, "C" + Id(changeset), workspace.Root, cancellationToken).ConfigureAwait(false), name);
    }

    private static string Checked(string text, string name) =>
        FileText.IsText(text) ? text : throw new TfvcMessage($"{name} isn't a text file, or its encoding can't be read.");

    private async Task DiffAsync(string path, string oldTitle, string old, string newTitle, string text, CancellationToken cancellationToken) =>
        await context.Commands.ExecuteAsync("workbench.openDiff", cancellationToken, path.StartsWith('$') ? SourceControlExplorer.NameOf(path) : path, oldTitle, old, newTitle, text).ConfigureAwait(false);

    private async Task GetAsync(Document document, TfvcWorkspace workspace, TfChangeset changeset, CancellationToken cancellationToken)
    {
        if (document.Item.StartsWith('$') && workspace.LocalPathOf(document.Item) is null)
        {
            throw new TfvcMessage($"{document.Item} isn't mapped in the workspace {workspace.Info.Name}: map it to a local folder first.");
        }

        await host.Conflicts.GetAsync(
            workspace,
            $"Getting {NameOf(document.Item)} at changeset {Id(changeset)}",
            ct => workspace.Tf.GetAsync([document.Item], "C" + Id(changeset), document.IsFolder, force: false, overwrite: false, workspace.Root, ct, host.Conflicts.AutoMerge),
            cancellationToken,
            $"Got {NameOf(document.Item)} at changeset {Id(changeset)}.").ConfigureAwait(false);
    }

    private void Render(Document document) => context.Window.SetView(document.ViewId, Build(document));

    private static ViewNode Build(Document document)
    {
        var changesets = document.Changesets;
        var any = changesets is { Count: > 0 };
        ViewNode Button(string id, string icon, string text, bool filesOnly = false) =>
            ViewNode.IconButton(id, icon, text) with { Disabled = !any || (filesOnly && document.IsFolder) };

        var toolbar = ViewNode.Toolbar(
            ViewNode.IconButton("refresh", "refresh", "Refresh"),
            ViewNode.Separator(),
            Button("view", "file", "View This Version", filesOnly: true),
            Button("compare", "compare", "Compare with Previous Version (or the two selected)", filesOnly: true),
            Button("compareLocal", "file-code", "Compare with Local Version", filesOnly: true),
            ViewNode.Separator(),
            Button("details", "comment", "Changeset Details"),
            Button("get", "download", "Get This Version"));
        var location = ViewNode.Row(ViewNode.Label("Source location:"), ViewNode.TextBox("location", document.Typed ?? document.Item));
        List<ViewNode> nodes = [toolbar, location];
        if (document.Error is { } error)
        {
            nodes.Add(ViewNode.Label(error, "error"));
        }
        else if (document.IsReading)
        {
            nodes.Add(ViewNode.Progress("Reading the history of " + NameOf(document.Item)));
        }

        if (changesets is null)
        {
            return ViewNode.Stack([.. nodes]);
        }

        if (!any)
        {
            if (!document.IsReading && document.Error is null)
            {
                nodes.Add(ViewNode.Label(document.Item.StartsWith('$') ? "No changesets: nothing was checked in at this path." : "No changesets: it hasn't been checked in yet.", "muted"));
            }

            return ViewNode.Stack([.. nodes]);
        }

        if (changesets.Count >= document.Count)
        {
            nodes.Add(ViewNode.Row(
                ViewNode.Label($"The {changesets.Count.ToString(CultureInfo.InvariantCulture)} newest changesets.", "muted"),
                ViewNode.Link("more", "Show More")));
        }

        var table = Changesets(document, changesets);
        nodes.Add(document.Details is { } details ? ViewNode.Split("historyPanes", table, Details(details, document.IsReadingDetails), 720) : table);
        return ViewNode.Stack([.. nodes]);
    }

    /// <summary>The classic IDE's columns: a file's with what changed in it and the path it had, a folder's without.</summary>
    private static ViewNode Changesets(Document document, IReadOnlyList<TfChangeset> changesets)
    {
        var dates = TfDates.Current;
        List<IReadOnlyList<string>> rows =
        [
            .. changesets.Select(c =>
            {
                var comment = c.Comment.ReplaceLineEndings(" ").Trim();
                var date = dates.Short(c.Date);
                IReadOnlyList<string> cells = document.IsFolder ? [Id(c), c.User, date, comment]
                    : [Id(c), c.Changes.Count > 0 ? c.Changes[0].Change : string.Empty, c.User, date, c.Changes.Count > 0 ? c.Changes[0].ServerPath : string.Empty, comment];
                return cells;
            }),
        ];
        return ViewNode.Table(ChangesetsTable, document.IsFolder ? ["Changeset", "User", "Date", "Comment"] : ["Changeset", "Change", "User", "Date", "Path", "Comment"], rows) with
        {
            RowIds = [.. changesets.Select(Id)],
            RowContexts = [.. changesets.Select(_ => document.IsFolder ? "folder" : "file")],
            ColumnWidths = document.IsFolder ? [90, 160, 170, 0] : [90, 90, 160, 170, 220, 0],
            MultiSelect = !document.IsFolder,
            Fill = true,
            Value = string.Join(',', document.Selected.Select(i => i.ToString(CultureInfo.InvariantCulture))),
        };
    }

    private static ViewNode Details(TfChangeset changeset, bool reading)
    {
        List<ViewNode> nodes =
        [
            ViewNode.Row(ViewNode.Heading($"Changeset {Id(changeset)}"), ViewNode.Link("closeDetails", "Close")),
            ViewNode.Label($"{changeset.User}, {TfDates.Current.Short(changeset.Date)}", "muted"),
            changeset.Comment.Length > 0 ? ViewNode.Label(changeset.Comment) : ViewNode.Label("No comment.", "muted"),
        ];
        if (reading)
        {
            nodes.Add(ViewNode.Progress("Reading its files"));
            return ViewNode.Stack([.. nodes]);
        }

        nodes.Add(ViewNode.Label($"Files ({changeset.Changes.Count.ToString(CultureInfo.InvariantCulture)}): double-click one to see what changed.", "muted"));
        nodes.Add(ViewNode.Table(FilesTable, ["Name", "Change", "Folder"], [.. changeset.Changes.Select(c => (IReadOnlyList<string>)[SourceControlExplorer.NameOf(c.ServerPath), c.Change, SourceControlExplorer.Parent(c.ServerPath) ?? string.Empty])]) with
        {
            RowIds = [.. changeset.Changes.Select(c => c.ServerPath)],
            RowIcons = [.. changeset.Changes.Select(c => "file:" + SourceControlExplorer.NameOf(c.ServerPath))],
            ColumnWidths = [160, 80, 0],
            Fill = true,
        });
        return ViewNode.Stack([.. nodes]) with { Fill = true };
    }

    private sealed class Document(string viewId, string item, bool isFolder)
    {
        public CancellationTokenSource? Reading;

        public string ViewId { get; } = viewId;

        public string Item { get; } = item;

        public bool IsFolder { get; } = isFolder;

        public IDisposable? Events { get; set; }

        public int Count { get; set; } = Page;

        public IReadOnlyList<TfChangeset>? Changesets { get; set; }

        public IReadOnlyList<int> Selected { get; set; } = [];

        public TfChangeset? Details { get; set; }

        public bool IsReading { get; set; }

        public bool IsReadingDetails { get; set; }

        public string? Error { get; set; }

        /// <summary>What was typed in the location box, while it's put back to <see cref="Item"/>.</summary>
        public string? Typed { get; set; }
    }
}
