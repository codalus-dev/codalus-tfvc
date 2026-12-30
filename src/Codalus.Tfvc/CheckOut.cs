using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// Read-only files of a server workspace (plugin API 1.6.0): the IDE asks before the user edits one, and before it saves
/// one. The classic IDE's options decide: <c>tfvc.editing</c> (prompt for check out, check out automatically, or do
/// nothing), <c>tfvc.saving</c> (prompt, check out automatically, or save as) and <c>tfvc.allowEditingCheckedIn</c>. The
/// Check Out dialog lists the files with check boxes and the lock to take.
/// </summary>
internal sealed class CheckOut(IPluginContext context, Action<TfException> report)
{
    public const string EditingSetting = "tfvc.editing";
    public const string SavingSetting = "tfvc.saving";
    public const string AllowEditingSetting = "tfvc.allowEditingCheckedIn";
    public const string DialogId = "tfvc.checkOut";
    public const string CheckOutButton = "checkOut";

    /// <summary>The lock types, as the classic IDE's Check Out dialog lists them, and tf's <c>-lock</c> for each.</summary>
    internal static readonly IReadOnlyList<(string Label, string? Lock)> LockTypes =
    [
        ("Unchanged - Keep any existing lock", null),
        ("None - Allow shared checkout", "none"),
        ("Check In - Allow other users to check out but prevent them from checking in", "checkin"),
        ("Check Out - Prevent other users from checking out and checking in", "checkout"),
    ];

    /// <summary>The user started editing read-only files of <paramref name="workspace"/>.</summary>
    public async Task<ReadOnlyEditAnswer> PrepareEditAsync(TfvcWorkspace workspace, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var files = paths.Where(workspace.Contains).ToList();
        if (files.Count == 0)
        {
            return ReadOnlyEditAnswer.Default;
        }

        if (workspace.Tf.IsRewritingFiles)
        {
            // The IDE (up to 1.7) takes an open file that tf has just written for an edit, when it reads it again: an
            // undone or suspended file was checked out again. Should it be a real edit, saving it checks it out.
            return ReadOnlyEditAnswer.InMemory;
        }

        var keep = context.Settings.GetValue(AllowEditingSetting, true) ? ReadOnlyEditAnswer.InMemory : ReadOnlyEditAnswer.Refused;
        var chosen = context.Settings.GetValue(EditingSetting, "checkOut") switch
        {
            "nothing" => null,
            "prompt" => await AskAsync(workspace, files, cancellationToken).ConfigureAwait(false),
            _ => (files, (string?)null),
        };
        if (chosen is not { } choice)
        {
            return keep;
        }

        return await CheckOutAsync(workspace, choice.Files, choice.Lock, cancellationToken).ConfigureAwait(false) && choice.Files.Count == files.Count
            ? ReadOnlyEditAnswer.Writable
            : keep;
    }

    /// <summary>Read-only files of <paramref name="workspace"/> are being saved.</summary>
    public async Task<ReadOnlySaveAnswer> PrepareSaveAsync(TfvcWorkspace workspace, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var files = paths.Where(workspace.Contains).ToList();
        if (files.Count == 0)
        {
            return ReadOnlySaveAnswer.Default;
        }

        var saving = context.Settings.GetValue(SavingSetting, "checkOut");
        if (saving == "saveAs")
        {
            return ReadOnlySaveAnswer.SaveAs;
        }

        (List<string> Files, string? Lock)? chosen = saving == "prompt" ? await AskAsync(workspace, files, cancellationToken).ConfigureAwait(false) : (files, null);
        if (chosen is not { } choice)
        {
            return ReadOnlySaveAnswer.Cancel;
        }

        // A file the user left unchecked, or one tf couldn't check out, is the IDE's to ask about (overwrite, save as).
        return await CheckOutAsync(workspace, choice.Files, choice.Lock, cancellationToken).ConfigureAwait(false) && choice.Files.Count == files.Count
            ? ReadOnlySaveAnswer.Writable
            : ReadOnlySaveAnswer.Default;
    }

    /// <summary>The Check Out dialog: the files to check out (all checked) and the lock; null when cancelled.</summary>
    internal async Task<(List<string> Files, string? Lock)?> AskAsync(TfvcWorkspace workspace, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        ViewNode Content(string? error) => ViewNode.Stack(
        [
            ViewNode.Label("Items:"),
            ViewNode.Tree("files", [.. files.Select(f => ViewNode.TreeItem(f, Path.GetFileName(f)) with
            {
                Checked = true,
                Description = Path.GetRelativePath(workspace.Root, Path.GetDirectoryName(f) ?? workspace.Root) is var folder && folder != "." ? folder : null,
                Icon = "file:" + Path.GetFileName(f),
            })]),
            ViewNode.Label("Lock type:"),
            ViewNode.Dropdown("lock", [.. LockTypes.Select(l => l.Label)], LockTypes[0].Label),
            .. error is null ? Array.Empty<ViewNode>() : [ViewNode.Label(error, "error")],
        ]);
        var result = await context.Window.ShowDialogAsync(new DialogOptions(DialogId, "Check Out", Content(null))
        {
            Buttons = [new DialogButton(CheckOutButton, "Check Out") { IsDefault = true }, DialogButton.Cancel],
            OnButton = (r, _) =>
            {
                if (files.Any(r.IsChecked))
                {
                    return Task.FromResult(true);
                }

                context.Window.SetView(DialogId, Content("Check at least one item."));
                return Task.FromResult(false);
            },
        }, cancellationToken).ConfigureAwait(false);
        if (result.Button != CheckOutButton)
        {
            return null;
        }

        var lockType = LockTypes.FirstOrDefault(l => l.Label == result.Value("lock")).Lock;
        return ([.. files.Where(result.IsChecked)], lockType);
    }

    private async Task<bool> CheckOutAsync(TfvcWorkspace workspace, List<string> files, string? lockType, CancellationToken cancellationToken)
    {
        try
        {
            await workspace.Tf.CheckOutAsync(files, cancellationToken, lockType).ConfigureAwait(false);
        }
        catch (TfException ex)
        {
            report(ex);
            return false;
        }

        await workspace.RefreshQuietlyAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
