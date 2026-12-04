using System.Collections.Concurrent;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>The recorded tf output in Recorded/.</summary>
internal static class Recorded
{
    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Recorded", name));
}

/// <summary>A stand-in for tf: answers each command line with output the test gives, and records what ran.</summary>
internal sealed class FakeTf : IProcessRunner
{
    private readonly ConcurrentQueue<ProcessRequest> _requests = new();

    /// <summary>The answer to a command line (arguments joined with spaces); exit code 0 and no output by default.</summary>
    public Func<ProcessRequest, ProcessResult> Answer { get; set; } = _ => new ProcessResult(0, string.Empty, string.Empty);

    public IReadOnlyList<ProcessRequest> Requests => [.. _requests];

    /// <summary>The tf commands that ran (their first argument), in order.</summary>
    public IReadOnlyList<string> Commands => [.. _requests.Select(r => r.Arguments[0])];

    public ProcessRequest Last(string command) => _requests.Last(r => r.Arguments[0] == command);

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return Task.FromResult(Answer(request));
    }

    public static ProcessResult Ok(string output = "") => new(0, output, string.Empty);

    public static ProcessResult Failed(int exitCode, string error) => new(exitCode, string.Empty, error);
}

/// <summary>An open solution and its events.</summary>
internal sealed class FakeWorkspace : IWorkspace
{
    public WorkspaceSolution? Solution { get; set; }

    public event EventHandler? SolutionChanged;

    public event EventHandler<DocumentsChangedEventArgs>? DocumentsChanged;

    public void Open(string? folder)
    {
        Solution = folder is null ? null : new WorkspaceSolution(Path.Combine(folder, "App.slnx"), true, "Debug", "Any CPU", null, []);
        SolutionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Edit(params string[] paths) =>
        DocumentsChanged?.Invoke(this, new DocumentsChangedEventArgs([.. paths.Select(p => new Uri(p).AbsoluteUri)]));

    public Task<WorkspaceSolution?> GetSolutionAsync(CancellationToken cancellationToken) => Task.FromResult(Solution);

    public Task<ProjectOutput> GetProjectOutputAsync(string projectPath, string? targetFramework, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<DocumentTestCandidates>> FindTestCandidatesAsync(IReadOnlyList<string> documentUris, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<TypeOutline?> GetTypeOutlineAsync(string documentUri, int line, int character, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<WorkspacePackage>> GetPackagesAsync(string projectPath, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyDictionary<string, string>> GetProjectPropertiesAsync(string projectPath, IReadOnlyList<string> names, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Terminals that record what they ran and exit with the code the test gives.</summary>
internal sealed class FakeTerminals : ITerminals
{
    public List<TerminalOptions> Opened { get; } = [];

    public int? ExitCode { get; set; } = 0;

    /// <summary>Runs when a terminal opens (the user signing in).</summary>
    public Action? OnOpen { get; set; }

    public Task<ITerminal> CreateAsync(TerminalOptions options, CancellationToken cancellationToken)
    {
        Opened.Add(options);
        OnOpen?.Invoke();
        return Task.FromResult<ITerminal>(new Terminal(ExitCode));
    }

    private sealed class Terminal(int? exitCode) : ITerminal
    {
        public string Id => "t1";

        public int ProcessId => 1;

        public Task<int?> Exited => Task.FromResult(exitCode);

#pragma warning disable CS0067 // never raised: the tests read no output
        public event EventHandler<TerminalOutputEventArgs>? Output;
#pragma warning restore CS0067

        public Task SendTextAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task KillAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
