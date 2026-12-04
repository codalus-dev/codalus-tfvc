using System.Text.Json;

namespace Codalus.Tfvc;

/// <summary>
/// The pending changes a workspace leaves out of its next check-in (Excluded Changes). tf has no such list, so the plugin
/// keeps it, per workspace, in a file of its own data folder (<c>codalus-tfvc/excluded</c> under the user's local
/// application data), as the classic IDE remembers it across restarts.
/// </summary>
internal sealed class ExcludedChanges
{
    private readonly string _file;
    private readonly HashSet<string> _paths;
    private readonly Lock _lock = new();

    private ExcludedChanges(string file, IEnumerable<string> paths)
    {
        _file = file;
        _paths = new HashSet<string>(paths, PathComparer);
    }

    public static StringComparer PathComparer { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The plugin's own data folder, where the lists are kept (in <c>excluded</c>).</summary>
    public static string DefaultDataFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codalus-tfvc");

    /// <summary>
    /// The list of <paramref name="workspace"/> on <paramref name="collection"/>, kept in <paramref name="dataFolder"/>: empty
    /// when there's none, or it can't be read.
    /// </summary>
    public static ExcludedChanges Load(string dataFolder, string? collection, string workspace)
    {
        var name = string.Concat($"{collection}|{workspace}".Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_'));
        var file = Path.Combine(dataFolder, "excluded", name + ".json");
        try
        {
            return new ExcludedChanges(file, File.Exists(file) ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(file)) ?? [] : []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ExcludedChanges(file, []);
        }
    }

    public bool Contains(string path)
    {
        lock (_lock)
        {
            return _paths.Contains(path);
        }
    }

    public void Exclude(IEnumerable<string> paths) => Change(set => set.UnionWith(paths));

    public void Include(IEnumerable<string> paths) => Change(set => set.ExceptWith(paths));

    /// <summary>Forgets what isn't pending any more (checked in, undone).</summary>
    public void KeepOnly(IEnumerable<string> pending)
    {
        var keep = new HashSet<string>(pending, PathComparer);
        Change(set => set.RemoveWhere(p => !keep.Contains(p)));
    }

    private void Change(Action<HashSet<string>> change)
    {
        string[] snapshot;
        lock (_lock)
        {
            var before = _paths.Count;
            var copy = new HashSet<string>(_paths, PathComparer);
            change(_paths);
            if (copy.SetEquals(_paths) && before == _paths.Count)
            {
                return;
            }

            snapshot = [.. _paths.Order(PathComparer)];
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(snapshot));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept for this session; the next change tries to save again.
        }
    }
}
