using System.Runtime.CompilerServices;

namespace Hydra.Shared;

public sealed class AsyncEnumerableStream : Stream
{
    private readonly IAsyncEnumerable<byte[]> _source;
    private readonly CancellationToken _ct;
    private IAsyncEnumerator<byte[]>? _enumerator;
    private byte[]? _current;
    private int _position;
    private int _disposed;

    public AsyncEnumerableStream(IAsyncEnumerable<byte[]> source, CancellationToken ct)
    {
        _source = source;
        _ct = ct;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Use ReadAsync");
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var linkedCts = cancellationToken.CanBeCanceled && cancellationToken != _ct
            ? CancellationTokenSource.CreateLinkedTokenSource(_ct, cancellationToken)
            : null;
        var effectiveCt = linkedCts?.Token ?? _ct;
        effectiveCt.ThrowIfCancellationRequested();

        if (count == 0)
            return 0;

        _enumerator ??= _source.GetAsyncEnumerator(_ct);

        while (_current is null || _position >= _current.Length)
        {
            var moveNext = _enumerator.MoveNextAsync();
            bool hasNext;
            if (moveNext.IsCompleted)
            {
                hasNext = moveNext.GetAwaiter().GetResult();
            }
            else if (cancellationToken.CanBeCanceled && cancellationToken != _ct)
            {
                hasNext = await moveNext.AsTask().WaitAsync(effectiveCt);
            }
            else
            {
                hasNext = await moveNext;
            }

            if (!hasNext)
                break;

            _current = _enumerator.Current;
            _position = 0;
        }

        if (_current is null || _position >= _current.Length)
            return 0;

        var toCopy = Math.Min(count, _current.Length - _position);
        Array.Copy(_current, _position, buffer, offset, toCopy);
        _position += toCopy;
        return toCopy;
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            var enumerator = Interlocked.Exchange(ref _enumerator, null);
            if (enumerator is not null)
                enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            var enumerator = Interlocked.Exchange(ref _enumerator, null);
            if (enumerator is not null)
                await enumerator.DisposeAsync().ConfigureAwait(false);
        }
        base.Dispose(disposing: false);
        GC.SuppressFinalize(this);
    }
}
