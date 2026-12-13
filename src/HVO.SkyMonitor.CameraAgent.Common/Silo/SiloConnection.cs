using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>
/// Keep the local reservation from before sqlite3_open through the provider's actual close.
/// Unpooled connections may be closed, disposed or opened again by their caller.
/// </summary>
internal sealed class SiloConnection(string path, string connectionString, bool immutable) : SqliteConnection(connectionString)
{
    private readonly string _registeredConnectionString = connectionString;
    private SiloFileLease? _lease;

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_lease is not null) return;
        _lease = immutable
            ? SiloFileLease.TryInspect(path) ?? throw SiloFileLease.Busy()
            : await SiloFileLease.ConnectAsync(path, cancellationToken).ConfigureAwait(false);
        OpenWithLease();
    }

    public override void Open()
    {
        if (_lease is not null) return;
        _lease = immutable
            ? SiloFileLease.TryInspect(path) ?? throw SiloFileLease.Busy()
            : SiloFileLease.TryConnect(path, out _) ?? throw SiloFileLease.Busy();
        OpenWithLease();
    }

    private void OpenWithLease()
    {
        try
        {
            // A closed provider connection can be retargeted. Never open another store under this lease.
            if (!string.Equals(ConnectionString, _registeredConnectionString, StringComparison.Ordinal))
                throw new InvalidOperationException("A Silo connection cannot change its registered database.");
            base.Open();
            _lease!.VerifyOpen();
        }
        catch
        {
            Close();
            throw;
        }
    }

    public override void Close()
    {
        try
        {
            base.Close();
        }
        finally
        {
            if (State == System.Data.ConnectionState.Closed)
                Interlocked.Exchange(ref _lease, null)?.Dispose();
        }
    }
}
