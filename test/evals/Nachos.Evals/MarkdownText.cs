using System.Globalization;
using System.Text;

namespace Nachos.Evals;

/// <summary>Encodes report text for literal rendering in Markdown.</summary>
internal static class MarkdownText
{
    // Character references keep delimiters, bare autolinks, and line breaks
    // out of the Markdown syntax while leaving ordinary prose readable.
    public static string Literal(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            var followsDigit = i > 0 && char.IsAsciiDigit(text[i - 1]);
            if (c is '\\' or '&' or '<' or '>' or '[' or ']' or '*' or '_' or '~' or '`' or '|' or '#' or '+' or '$'
                || c == ':' && next == '/'
                || c == '.' && (followsDigit || next != '\0' && !char.IsWhiteSpace(next))
                || c == ')' && followsDigit
                || i == 0 && c is ' ' or '-' or '='
                || i == text.Length - 1 && c == ' '
                || char.IsControl(c)
                || c is '\u2028' or '\u2029')
            {
                result.Append(CultureInfo.InvariantCulture, $"&#{(int)c};");
            }
            else
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }
}
