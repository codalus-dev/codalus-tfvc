using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>What the plugin's windows read from it: the current workspace, what tf is doing, and the workspaces to switch to.</summary>
internal interface ITfvcHost
{
    /// <summary>The current workspace: the open solution's, or the one picked in a Workspace drop-down.</summary>
    TfvcWorkspace? Workspace { get; }

    /// <summary>The plugin's own data folder.</summary>
    string DataFolder { get; }

    /// <summary>Why there's no workspace, when there isn't.</summary>
    string? Problem { get; }

    /// <summary>What tf is doing now.</summary>
    TfActivity Activity { get; }

    /// <summary>The user's workspaces on the current one's collection, on this computer (read in the background).</summary>
    IReadOnlyList<string> Workspaces { get; }

    /// <summary>The solutions in the current workspace's working folders.</summary>
    SolutionScanner Solutions { get; }

    /// <summary>Makes another of the user's workspaces current, for Team Explorer and the Source Control Explorer.</summary>
    Task SwitchWorkspaceAsync(string name, CancellationToken cancellationToken);

    /// <summary>tf's sign-in to the current collection in a terminal, the user having chosen it; true when it finished well.</summary>
    Task<bool> SignInAsync(CancellationToken cancellationToken);

    /// <summary>The conflicts' resolutions, and a get that ends with them.</summary>
    ConflictResolver Conflicts { get; }

    /// <summary>Cancelled when the plugin is deactivated.</summary>
    CancellationToken Lifetime { get; }

    /// <summary>Runs what may wait long for the user (a merge editor) in the background; its failure is shown as a command's.</summary>
    void Run(Func<CancellationToken, Task> work);

    /// <summary>Keeps track of work started in the background, whose failure goes to the log.</summary>
    void Track(Task task);
}
