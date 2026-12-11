using Amazon.S3.Model;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

/// <summary>Owns one GET response for the duration of streaming. The per-read deadline also covers a stalled body.</summary>
internal sealed class SiloS3ResponseStream(GetObjectResponse response, SiloStoreDescriptor store, TimeSpan timeout) : Stream
{
    private CancellationTokenSource? _deadline;
    private int _reading;

    private Stream Source => response.ResponseStream;

    public override bool CanRead => Source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("An S3 response body supports one read at a time.");

        var deadline = _deadline ??= new CancellationTokenSource();
        try
        {
            using var registration = cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), deadline);
            deadline.CancelAfter(timeout);
            deadline.Token.ThrowIfCancellationRequested();
            return await Source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (store.StoreClass == SiloStoreClass.Archive && SiloS3ObjectStore.IsTlsFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw SiloArchiveStore.TlsFailure();
        }
        catch (Exception exception) when (SiloS3ObjectStore.IsRequestFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw SiloS3ObjectStore.RequestUnavailable(store, "read exact version body", writeMayHaveLanded: false, exception);
        }
        finally
        {
            // The caller registration is detached before resetting. TryReset also disarms the
            // timer and refuses reuse if its callback was already queued or cancellation won.
            if (!deadline.TryReset())
            {
                _deadline = null;
                deadline.Dispose();
            }
            Volatile.Write(ref _reading, 0);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _deadline?.Dispose();
            response.Dispose();
        }
        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
