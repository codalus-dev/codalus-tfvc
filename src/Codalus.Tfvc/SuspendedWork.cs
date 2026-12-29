using System.Globalization;
using System.Text.Json;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// My Work's suspended work: the user's shelvesets whose name starts with <see cref="Prefix"/>, so that every computer (and
/// the classic IDE's Find Shelvesets) tells them from others. tf lists a comment cut to a line, so the whole one is also
/// kept here, in the plugin's data folder.
/// </summary>
internal static class SuspendedWork
{
    public const string Prefix = "Suspended - ";

    /// <summary>TFVC's limit for a shelveset's name.</summary>
    public const int MaxName = 64;

    // What a shelveset's name can't have.
    private static readonly char[] s_invalid = ['"', '/', ':', '<', '>', '\\', '|', '*', '?', ';'];

    public static bool Is(TfShelveset shelveset) => shelveset.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>What the user called it.</summary>
    public static string Description(TfShelveset shelveset) => Is(shelveset) ? shelveset.Name[Prefix.Length..] : shelveset.Name;

    /// <summary>What suspended work is called when the user doesn't say: the comment's first line, or how many changes it has.</summary>
    public static string Suggest(string comment, int changes) =>
        comment.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } line ? Clean(line, MaxName - Prefix.Length)
        : changes == 1 ? "1 change" : $"{changes.ToString(CultureInfo.InvariantCulture)} changes";

    /// <summary>The shelveset's name for a description: without the characters it can't have, and not one of <paramref name="taken"/>.</summary>
    public static string Name(string description, IEnumerable<string> taken)
    {
        var names = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; ; i++)
        {
            var suffix = i == 1 ? string.Empty : $" ({i.ToString(CultureInfo.InvariantCulture)})";
            var name = Prefix + Clean(description, MaxName - Prefix.Length - suffix.Length) + suffix;
            if (!names.Contains(name))
            {
                return name;
            }
        }
    }

    /// <summary>Keeps the comment of work suspended as <paramref name="name"/>.</summary>
    public static void KeepComment(string dataFolder, string? collection, string name, string comment)
    {
        var file = FileOf(dataFolder, collection);
        var comments = Read(file);
        if (comment.Length == 0 ? !comments.Remove(name) : comments.TryGetValue(name, out var before) && before == comment)
        {
            return;
        }

        if (comment.Length > 0)
        {
            comments[name] = comment;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(comments));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The shelveset has the comment too: resuming takes it from there.
        }
    }

    /// <summary>The comment to go on with: the one kept here, else the shelveset's.</summary>
    public static string CommentOf(string dataFolder, string? collection, TfShelveset shelveset) =>
        Read(FileOf(dataFolder, collection)).GetValueOrDefault(shelveset.Name) ?? shelveset.Comment ?? string.Empty;

    private static string Clean(string text, int length)
    {
        var clean = string.Join(' ', string.Concat(text.Select(c => s_invalid.Contains(c) || char.IsControl(c) ? ' ' : c)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length > length)
        {
            // Not between the halves of a character outside the BMP.
            clean = clean[..(char.IsHighSurrogate(clean[length - 1]) ? length - 1 : length)].TrimEnd();
        }

        return clean.Length > 0 ? clean : "Work";
    }

    private static string FileOf(string dataFolder, string? collection) =>
        Path.Combine(dataFolder, "suspended", string.Concat((collection ?? "default").Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_')) + ".json");

    private static Dictionary<string, string> Read(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
