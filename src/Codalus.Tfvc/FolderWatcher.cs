using Codalus.Plugins;

namespace Codalus.Tfvc;

/// <summary>Watches a server workspace's solution folders for files that appear, go or get another name, past what TFVC ignores.</summary>
internal sealed class FolderWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];

    public FolderWatcher(TfvcWorkspace workspace, IReadOnlyList<string> folders, Action changed, IPluginLog log)
    {
        foreach (var folder in folders.Where(f => !folders.Any(o => o != f && TfvcWorkspace.IsUnder(f, o))))
        {
            var root = workspace.Roots.FirstOrDefault(r => TfvcWorkspace.IsUnder(folder, r)) ?? folder;
            var rules = new IgnoreRules(root);
            void Changed(string path)
            {
                if (!rules.Matches(path))
                {
                    changed();
                }
            }

            try
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    InternalBufferSize = 65536,
                };
                watcher.Created += (_, e) => Changed(e.FullPath);
                watcher.Deleted += (_, e) => Changed(e.FullPath);
                watcher.Renamed += (_, e) =>
                {
                    Changed(e.OldFullPath);
                    Changed(e.FullPath);
                };
                watcher.Error += (_, _) => changed(); // too many at once: what they were is found by looking
                _watchers.Add(watcher);
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log.Info($"{folder} isn't watched for new files, which show after Refresh: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }
    }
}
