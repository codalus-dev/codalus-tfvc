using Codalus.Plugins;

namespace Codalus.Tfvc;

/// <summary>What the plugin's windows add to the views they build.</summary>
internal static class ViewNodes
{
    /// <summary>The view with the elements <paramref name="ids"/> disabled: the buttons whose work is still running.</summary>
    public static ViewNode Disable(ViewNode node, IReadOnlySet<string> ids)
    {
        if (ids.Count == 0)
        {
            return node;
        }

        var disabled = node.Id is { } id && ids.Contains(id) ? node with { Disabled = true } : node;
        return disabled.Children is { Count: > 0 } children
            ? disabled with { Children = [.. children.Select(c => Disable(c, ids))] }
            : disabled;
    }

    /// <summary>The view with a busy bar saying what tf is doing, under its first row (the toolbar).</summary>
    public static ViewNode WithBusyBar(ViewNode view, string text)
    {
        var bar = ViewNode.Progress(text);
        return view.Kind == "stack" && view.Orientation != "horizontal" && view.Children is { Count: > 0 } children
            ? view with { Children = [children[0], bar, .. children.Skip(1)] }
            : ViewNode.Stack(bar, view);
    }
}
