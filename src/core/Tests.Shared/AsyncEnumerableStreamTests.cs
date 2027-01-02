using System.Runtime.CompilerServices;
using Hydra.Shared;

namespace Tests.Shared;

public sealed class AsyncEnumerableStreamTests
{
    private sealed class TrackingAsyncEnumerable : IAsyncEnumerable<byte[]>
    {
        public int DisposeCount;
        private readonly Func<CancellationToken, Task<bool>> _moveNext;

        public TrackingAsyncEnumerable(Func<CancellationToken, Task<bool>> moveNext)
        {
            _moveNext = moveNext;
        }

        public IAsyncEnumerator<byte[]> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new Enumerator(this, cancellationToken);

        private sealed class Enumerator : IAsyncEnumerator<byte[]>
        {
            private readonly TrackingAsyncEnumerable _parent;
            private readonly CancellationToken _ct;

            public Enumerator(TrackingAsyncEnumerable parent, CancellationToken ct)
            {
                _parent = parent;
                _ct = ct;
            }

            public byte[] Current => [1, 2, 3];

            public ValueTask<bool> MoveNextAsync() => new(_parent._moveNext(_ct));

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _parent.DisposeCount);
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task ReadAsync_RespectsPerReadCancellationToken_EvenWhenConstructorCtIsNone()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TrackingAsyncEnumerable(_ => tcs.Task);

        await using var stream = new AsyncEnumerableStream(source, CancellationToken.None);
        using var readCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var buf = new byte[16];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stream.ReadAsync(buf, 0, buf.Length, readCts.Token));
    }

    [Fact]
    public async Task Dispose_And_DisposeAsync_AreIdempotent()
    {
        var source = new TrackingAsyncEnumerable(_ => Task.FromResult(true));
        var stream = new AsyncEnumerableStream(source, CancellationToken.None);

        // Trigger enumerator creation
        var buf = new byte[3];
        var read = await stream.ReadAsync(buf, 0, buf.Length, CancellationToken.None);
        Assert.Equal(3, read);

        // Call Dispose() and DisposeAsync() multiple times
        stream.Dispose();
        stream.Dispose();
        await stream.DisposeAsync();
        await stream.DisposeAsync();

        Assert.Equal(1, Volatile.Read(ref source.DisposeCount));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            stream.ReadAsync(buf, 0, buf.Length, CancellationToken.None));
    }
}
