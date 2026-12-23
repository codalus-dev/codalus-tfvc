using System.Text;

namespace Codalus.Tfvc.Tf;

/// <summary>
/// A file's text and how it's stored, so a merged file keeps its encoding: by its byte order mark, else UTF-8 when its
/// bytes are valid UTF-8, else Latin-1, which gives every byte back as it was.
/// </summary>
internal sealed record FileText(string Text, Encoding Encoding, bool HasBom)
{
    private static readonly UTF8Encoding s_strict = new(false, throwOnInvalidBytes: true);

    /// <summary>Whether it's text: no NUL (a binary file), and nothing a decoder had to replace.</summary>
    public static bool IsText(string text) => !text.Contains('\0') && !text.Contains('\uFFFD');

    public static FileText Decode(byte[] bytes)
    {
        foreach (var encoding in (Encoding[])[new UTF8Encoding(true), new UTF32Encoding(false, true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true)])
        {
            var preamble = encoding.GetPreamble();
            if (bytes.AsSpan().StartsWith(preamble))
            {
                return new FileText(encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length), encoding, true);
            }
        }

        try
        {
            return new FileText(s_strict.GetString(bytes), new UTF8Encoding(false), false);
        }
        catch (DecoderFallbackException)
        {
            return new FileText(Encoding.Latin1.GetString(bytes), Encoding.Latin1, false);
        }
    }

    /// <summary><paramref name="text"/> stored as this file is; UTF-8 when its encoding can't hold it.</summary>
    public byte[] Encode(string text)
    {
        var encoding = Encoding.CodePage == Encoding.Latin1.CodePage && text.Any(c => c > '\u00FF') ? new UTF8Encoding(false) : Encoding;
        return HasBom ? [.. encoding.GetPreamble(), .. encoding.GetBytes(text)] : encoding.GetBytes(text);
    }
}
