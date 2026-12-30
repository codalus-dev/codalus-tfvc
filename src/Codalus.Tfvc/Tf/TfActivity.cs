namespace Codalus.Tfvc.Tf;

/// <summary>
/// What tf is doing now, for the windows' busy bars: each running tf command, named for the user ("Reading the pending
/// changes", "Checking in"). Several can run at once (server-only reads don't wait for the workspace's queue).
/// <see cref="Changed"/> comes when one starts or ends, on any thread.
/// </summary>
internal sealed class TfActivity
{
    private readonly Lock _lock = new();
    private readonly List<(int Id, string Text)> _running = [];
    private int _next;

    /// <summary>One started or ended.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether anything is running.</summary>
    public bool IsBusy
    {
        get
        {
            lock (_lock)
            {
                return _running.Count > 0;
            }
        }
    }

    /// <summary>What's running, the newest first; null when nothing is.</summary>
    public string? Text
    {
        get
        {
            lock (_lock)
            {
                return _running.Count switch
                {
                    0 => null,
                    1 => _running[0].Text + "…",
                    _ => $"{_running[^1].Text}… (and {_running.Count - 1} more)",
                };
            }
        }
    }

    /// <summary>Marks <paramref name="text"/> as running until the result is disposed.</summary>
    public IDisposable Start(string text)
    {
        int id;
        lock (_lock)
        {
            id = ++_next;
            _running.Add((id, text));
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return new Running(this, id);
    }

    /// <summary>What a tf command line does, in the user's words.</summary>
    public static string Describe(IReadOnlyList<string> args)
    {
        var item = args.Skip(1).FirstOrDefault(a => a.StartsWith("$/", StringComparison.Ordinal));
        return args.Count == 0 ? "Running tf" : args[0] switch
        {
            "status" when args.Any(a => a.StartsWith("-shelveset:", StringComparison.Ordinal)) => "Reading the shelveset",
            "status" when args.Contains("-user:*") => item is null ? "Reading pending changes" : $"Reading pending changes in {item}",
            "status" => "Reading the pending changes",
            "checkin" => "Checking in",
            "get" => "Getting files",
            "resolve" when args.Contains("-preview") => "Looking for conflicts",
            "resolve" => "Resolving conflicts",
            "checkout" => "Checking out",
            "undo" => "Undoing changes",
            "add" => "Adding",
            "delete" => "Deleting",
            "rename" => "Renaming",
            "shelve" when args.Contains("-delete") => "Deleting the shelveset",
            "shelve" => "Shelving",
            "unshelve" => "Unshelving",
            "branch" => "Branching",
            "branches" => "Reading the branches",
            "merge" when args.Contains("-candidate") => "Looking for changesets to merge",
            "merge" => "Merging",
            "shelvesets" => "Finding shelvesets",
            "dir" when args.Contains("-version:W") => "Looking for new files",
            "dir" => item is null ? "Reading folders" : $"Reading {item}",
            "properties" => item is null ? "Reading properties" : $"Reading {Folder(item)}",
            "history" => "Reading history",
            "changeset" => "Reading a changeset",
            "print" or "view" => "Reading a file",
            "workspaces" => "Reading workspaces",
            "workspace" => "Changing the workspace",
            "workfold" when args.Contains("-map") => "Mapping a folder",
            "workfold" when args.Contains("-cloak") || args.Contains("-decloak") => "Changing a working folder",
            "workfold" => "Reading the workspace",
            _ => "Running tf " + args[0],
        };

        static string Folder(string item) => item.EndsWith("/*", StringComparison.Ordinal) ? item[..^2] : item;
    }

    private void End(int id)
    {
        lock (_lock)
        {
            _running.RemoveAll(r => r.Id == id);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Running(TfActivity activity, int id) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                activity.End(id);
            }
        }
    }
}
