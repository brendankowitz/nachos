using System.Buffers;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

namespace Nachos.Core.Upload;

/// <summary>Turns an uploaded file into the message texts it is stored as.</summary>
internal static class UploadText
{
    public const int MaxCharacters = 5_000_000;

    public const int MaxParts = 500;

    private const int MaxPartCharacters = 25_000;

    private const int MaxJsonDepth = 64;

    private const int MaxNameLength = 255;

    // The longest a type and subtype may be (RFC 6838, 4.2).
    private const int MaxTypeLength = 255;

    // The breaks a part prefers to end after, best first.
    private static readonly string[][] Breaks = [["\n\n"], ["\n"], [". ", "! ", "? "], [" ", "\t"]];

    /// <summary>
    /// The file's text, by its declared type and charset: UTF-8 or UTF-16 by a byte order mark, else the charset named,
    /// else UTF-8, else Latin-1.
    /// </summary>
    /// <exception cref="NachosValidationException">The type is not accepted, or the file is not that text.</exception>
    public static string Decode(ReadOnlySpan<byte> file, string contentType)
    {
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var type) || type.MediaType is not { } media)
        {
            throw Refused("The file needs a content type: text/* or application/json.");
        }

        if (media.Length > MaxTypeLength)
        {
            throw Refused("The content type is too long.");
        }

        var json = media.Equals(MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase);
        if (media.Equals(MediaTypeNames.Application.Pdf, StringComparison.OrdinalIgnoreCase))
        {
            throw Refused("PDF files are not supported yet.");
        }

        if (!json && !media.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            throw Refused("Only text/* and application/json files can be uploaded.");
        }

        var text = Read(file, type.CharSet?.Trim('"'));
        if (text.Length == 0)
        {
            throw Refused("The file holds no text.");
        }

        // Latin-1 reads any bytes, so this is what keeps a binary file out.
        if (text.Contains('\0', StringComparison.Ordinal))
        {
            throw Refused("The file holds a NUL character, so it is not a text file.");
        }

        if (json)
        {
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            }
            catch (JsonException)
            {
                throw Refused($"The file is not JSON with at most {MaxJsonDepth} levels.");
            }
        }

        return text;
    }

    /// <summary>The media type to record for an accepted file: lower case and without parameters.</summary>
    public static string StoredType(string contentType) =>
        System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType).MediaType!.ToLowerInvariant();

    /// <summary>
    /// The file name to record: the last path segment without control characters, at most 255 characters, and
    /// <c>file</c> when nothing is left.
    /// </summary>
    public static string StoredName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var segment = fileName[(fileName.AsSpan().LastIndexOfAny('/', '\\') + 1)..];
        var name = new StringBuilder();
        // Runes, so a cut never halves a character; a lone surrogate reads as the replacement character.
        foreach (var rune in segment.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
            {
                continue;
            }

            if (name.Length + rune.Utf16SequenceLength > MaxNameLength)
            {
                break;
            }

            name.Append(rune.ToString());
        }

        return name.ToString() is { Length: > 0 } kept && kept is not ("." or "..") ? kept : "file";
    }

    /// <summary>
    /// The text in parts of at most 25,000 Unicode characters that join back to it. A part ends after a blank line, a
    /// line, a sentence or a word when one ends in its second half, and never inside a character.
    /// </summary>
    /// <exception cref="NachosValidationException">The text is too long, or needs more than <see cref="MaxParts"/> parts.</exception>
    public static IReadOnlyList<string> Split(string text)
    {
        var characters = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            characters++;
        }

        if (characters > MaxCharacters)
        {
            throw Refused($"The file holds more than {MaxCharacters:N0} characters.");
        }

        var parts = new List<string>();
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            var length = Length(rest);
            parts.Add(rest[..length].ToString());
            rest = rest[length..];
            if (parts.Count > MaxParts)
            {
                throw Refused($"The file needs more than {MaxParts} messages.");
            }
        }

        return parts;
    }

    private static int Length(ReadOnlySpan<char> rest)
    {
        var window = 0;
        for (var runes = 0; window < rest.Length && runes < MaxPartCharacters; runes++)
        {
            window += Rune.DecodeFromUtf16(rest[window..], out _, out var used) == OperationStatus.Done ? used : 1;
        }

        if (window == rest.Length)
        {
            return window;
        }

        var part = rest[..window];
        foreach (var level in Breaks)
        {
            var end = 0;
            foreach (var mark in level)
            {
                var at = part.LastIndexOf(mark, StringComparison.Ordinal);
                end = Math.Max(end, at < 0 ? 0 : at + mark.Length);
            }

            if (end > window / 2)
            {
                return end;
            }
        }

        return window;
    }

    private static string Read(ReadOnlySpan<byte> file, string? charset)
    {
        Encoding? marked = null;
        if (file.StartsWith(Encoding.UTF8.Preamble))
        {
            marked = Strict(Encoding.UTF8);
            file = file[3..];
        }
        else if (file.StartsWith(Encoding.Unicode.Preamble))
        {
            marked = Strict(Encoding.Unicode);
            file = file[2..];
        }
        else if (file.StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            marked = Strict(Encoding.BigEndianUnicode);
            file = file[2..];
        }

        var named = marked ?? charset?.ToUpperInvariant() switch
        {
            null or "" => null,
            "UTF-8" or "US-ASCII" => Strict(Encoding.UTF8),
            "UTF-16" or "UTF-16LE" => Strict(Encoding.Unicode),
            "UTF-16BE" => Strict(Encoding.BigEndianUnicode),
            "ISO-8859-1" or "LATIN1" => Encoding.Latin1,
            _ => throw Refused("The charset must be UTF-8, UTF-16 or ISO-8859-1."),
        };
        try
        {
            return (named ?? Strict(Encoding.UTF8)).GetString(file);
        }
        catch (DecoderFallbackException) when (named is null)
        {
            return Encoding.Latin1.GetString(file);
        }
        catch (DecoderFallbackException)
        {
            throw Refused("The file is not text in its declared encoding.");
        }
    }

    private static Encoding Strict(Encoding encoding)
    {
        var strict = (Encoding)encoding.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        return strict;
    }

    private static RequestValidationException Refused(string message) =>
        new([new ValidationError(["body", "file"], message, "value_error")]);
}
