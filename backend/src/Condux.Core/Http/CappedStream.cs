// A read-only stream that stops a reader past a byte cap, for reading what a decompressor expands an upload
// into without trusting the sender's claim of how far it expands.

namespace Condux.Core.Http;

/// <summary>Reads <paramref name="inner"/> and throws <see cref="InvalidDataException"/> once more than
/// <paramref name="maxBytes"/> have been read, so a small compressed body cannot expand without limit.</summary>
public sealed class CappedStream(Stream inner, long maxBytes) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

    private int Count(int read)
    {
        _read += read;
        if (_read > maxBytes)
        {
            throw new InvalidDataException($"the content expands past {maxBytes} bytes");
        }
        return read;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
