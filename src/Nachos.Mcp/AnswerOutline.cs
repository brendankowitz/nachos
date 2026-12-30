namespace Nachos.Mcp;

/// <summary>
/// Passes a JSON answer on without the text and data that a caller sent or stored, as it is being written: the value of each
/// member in <see cref="LeftOut"/> becomes an empty one of its kind. What is left are ids, times and counts. Nothing is held back,
/// so a value may have any length. It takes the answer of an API route, which is well-formed JSON; anything else comes out as
/// ill-formed as it went in, for the reader to refuse. A host reads the answers to tools that change something through it: the
/// change is made by the time the answer is written, so that answer must not be refused for its size.
/// </summary>
internal sealed class AnswerOutline(Stream kept) : Stream
{
    private static readonly (byte[] Name, byte[] Empty)[] LeftOut =
    [
        ("content"u8.ToArray(), "\"\""u8.ToArray()),
        ("metadata"u8.ToArray(), "{}"u8.ToArray()),
        ("configuration"u8.ToArray(), "{}"u8.ToArray()),
        ("peer_card"u8.ToArray(), "[]"u8.ToArray()),
    ];

    /// <summary>The start of the last string outside a value that is left out; a member's name once its colon follows.</summary>
    private readonly byte[] _name = new byte[LeftOut.Max(member => member.Name.Length) + 1];
    private int _nameLength;
    private bool _inString;
    private bool _escaped;

    /// <summary>Whether the bytes belong to a value that is left out, and how many objects and arrays of it are open.</summary>
    private bool _skipping;
    private int _open;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var start = 0;
        for (var i = 0; i < buffer.Length; i++)
        {
            var next = buffer[i];
            if (_skipping)
            {
                if (!EndsBefore(next))
                {
                    start = i + 1;
                    continue;
                }

                _skipping = false;
            }

            if (Name(next) is { } empty)
            {
                kept.Write(buffer[start..(i + 1)]);
                kept.Write(empty);
                start = i + 1;
                (_skipping, _open) = (true, 0);
            }
        }

        // A skipped value moves the start along, so this is empty inside one.
        kept.Write(buffer[start..]);
    }

    /// <summary>Follows a value that is left out; true at the comma or bracket after it, which belongs to its owner.</summary>
    private bool EndsBefore(byte next)
    {
        if (InString(next))
        {
            return false;
        }

        switch (next)
        {
            case (byte)'"':
                _inString = true;
                return false;
            case (byte)'{' or (byte)'[':
                _open++;
                return false;
            case (byte)'}' or (byte)']' when _open > 0:
                _open--;
                return false;
            default:
                return _open == 0 && next is (byte)',' or (byte)'}' or (byte)']';
        }
    }

    /// <summary>Follows the rest; at the colon after a name in <see cref="LeftOut"/>, what to write for its value.</summary>
    private byte[]? Name(byte next)
    {
        if (InString(next))
        {
            if (_inString && _nameLength < _name.Length)
            {
                _name[_nameLength++] = next;
            }
        }
        else if (next == (byte)'"')
        {
            (_inString, _nameLength) = (true, 0);
        }
        else if (next == (byte)':')
        {
            foreach (var (name, empty) in LeftOut)
            {
                if (_name.AsSpan(0, _nameLength).SequenceEqual(name))
                {
                    return empty;
                }
            }
        }

        return null;
    }

    /// <summary>Whether the byte is part of a string that began before it, its closing quote included.</summary>
    private bool InString(byte next)
    {
        if (!_inString)
        {
            return false;
        }

        if (_escaped)
        {
            _escaped = false;
        }
        else if (next == (byte)'\\')
        {
            _escaped = true;
        }
        else if (next == (byte)'"')
        {
            _inString = false;
        }

        return true;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // What is kept goes to memory, so there is nothing to wait for.
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
