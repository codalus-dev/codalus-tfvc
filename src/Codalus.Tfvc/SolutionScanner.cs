namespace Codalus.Tfvc;

/// <summary>
/// The solutions (<c>.sln</c>, <c>.slnx</c>) in a workspace's working folders, for Team Explorer's Home: looked for in the
/// background, four folders deep, past build output, packages and cloaked folders, and kept until Refresh.
/// </summary>
internal sealed class SolutionScanner
{
    /// <summary>How deep under a working folder solutions are looked for.</summary>
    internal const int Depth = 4;

    private static readonly HashSet<string> s_skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "packages", ".git", ".vs", "$tf", ".tf", "TestResults", "artifacts",
    };

    private readonly Lock _lock = new();
    private string? _workspace;
    private Task<IReadOnlyList<string>>? _scan;

    /// <summary>A scan finished: Home shows its solutions.</summary>
    public event EventHandler? Changed;

    /// <summary>The solutions of <paramref name="workspace"/>, or null while they're looked for (it starts looking).</summary>
    public IReadOnlyList<string>? Get(TfvcWorkspace workspace)
    {
        var key = workspace.Info.Collection + "|" + workspace.Info.Name;
        Task<IReadOnlyList<string>> scan;
        lock (_lock)
        {
            if (_scan is null || _workspace != key)
            {
                _workspace = key;
                var roots = workspace.Info.Mappings.Select(m => m.LocalPath).ToList();
                _scan = Task.Run(() => Find(roots, workspace.Cloaked));
                _scan.ContinueWith(_ => Changed?.Invoke(this, EventArgs.Empty), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            scan = _scan;
        }

        return scan.IsCompletedSuccessfully ? scan.Result : scan.IsCompleted ? [] : null;
    }

    /// <summary>Forgets what was found: the next <see cref="Get"/> looks again.</summary>
    public void Forget()
    {
        lock (_lock)
        {
            _scan = null;
        }
    }

    /// <summary>Waits for the scan running now. For tests.</summary>
    internal Task WhenScannedAsync()
    {
        lock (_lock)
        {
            return _scan ?? Task.CompletedTask;
        }
    }

    internal static IReadOnlyList<string> Find(IReadOnlyList<string> roots, IReadOnlyList<string> cloaked)
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
        {
            Walk(root, 0);
        }

        return [.. found];

        void Walk(string folder, int depth)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    if (Path.GetExtension(file) is var extension && (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)))
                    {
                        found.Add(file);
                    }
                }

                if (depth >= Depth)
                {
                    return;
                }

                foreach (var child in Directory.EnumerateDirectories(folder))
                {
                    var name = Path.GetFileName(child);
                    if (!s_skipped.Contains(name) && !name.StartsWith('.') && !cloaked.Any(c => TfvcWorkspace.IsUnder(child, c)))
                    {
                        Walk(child, depth + 1);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that can't be read has no solutions to show.
            }
        }
    }
}
