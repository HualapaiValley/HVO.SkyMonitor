using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>
/// A POSIX record lock belongs to the process. Closing even a failed OFD probe, a header
/// reader or an inspection copy's source can unlock another connection on the same inode.
/// Keep SQLite clients together, and keep non-SQLite descriptors out for their entire lifetime.
/// </summary>
internal sealed class SiloFileLease : IDisposable
{
    private enum Use { SQLite, Inspection, Replacement }

    private static readonly Lock Gate = new();
    private static readonly HashSet<SiloFileLease> Active = [];

    private FileKey _file;
    private readonly Use _use;
    private TaskCompletionSource? _finished;
    private SafeFileHandle? _exclusive;

    private SiloFileLease(FileKey file, Use use)
    {
        _file = file;
        _use = use;
    }

    private readonly record struct FileKey(string FullPath, (ulong Device, ulong Inode)? Identity)
    {
        internal static FileKey Read(string path) => new(Path.GetFullPath(path), SiloFiles.Identity(path));

        // Call only under Gate. Paths cover creation and replacement, identities cover aliases and renames.
        internal bool Matches(SiloFileLease other)
        {
            var active = other._file;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(FullPath, active.FullPath, comparison))
                return OperatingSystem.IsLinux() && Identity.HasValue && Identity == active.Identity;
            if (Identity.HasValue && active.Identity.HasValue && Identity != active.Identity)
                throw new IOException("A Silo database changed during use. Preserve the complete file set.");
            return true;
        }
    }

    // Only short raw reads can delay ordinary opens. Never wait for an open client to close.
    internal static async ValueTask<SiloFileLease> ConnectAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = TryConnect(path, out var pending);
            if (lease is not null) return lease;
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static SiloFileLease? TryConnect(string path, out Task pending)
    {
        var file = FileKey.Read(path);
        lock (Gate)
        {
            var conflict = Active.FirstOrDefault(other => file.Matches(other) && other._use != Use.SQLite);
            if (conflict is null)
            {
                var lease = new SiloFileLease(file, Use.SQLite);
                Active.Add(lease);
                pending = Task.CompletedTask;
                return lease;
            }
            if (conflict._use == Use.Replacement) throw Busy();
            pending = (conflict._finished ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            return null;
        }
    }

    // Fill in the identity for a database created by sqlite3_open before running any PRAGMA.
    internal void VerifyOpen()
    {
        var current = SiloFiles.Identity(_file.FullPath);
        lock (Gate)
        {
            if (current is null || _file.Identity.HasValue && _file.Identity != current)
                throw new IOException("The Silo database changed while opening it.");
            _file = _file with { Identity = current };
        }
    }

    // An immutable open requires raw access. An ordinary inspection can instead join the
    // SQLite clients. Reserve that choice even if the last client closes before our open.
    internal static SiloFileLease? TryInspect(string path) => ReserveInspection(path, allowSqlite: false);

    internal bool UsesSqlite => _use == Use.SQLite;

    // A last close may remove WAL and SHM. Never take stamps under one mode and use them under the other.
    internal static SiloFileLease BeginInspection(string path, string wal, string journal, out SiloFiles files)
    {
        var lease = ReserveInspection(path, allowSqlite: true)!;
        try
        {
            files = SiloFiles.Capture(path, wal, journal, path + "-shm");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static SiloFileLease? ReserveInspection(string path, bool allowSqlite)
    {
        var file = FileKey.Read(path);
        lock (Gate)
        {
            var use = Use.Inspection;
            foreach (var other in Active)
            {
                if (!file.Matches(other)) continue;
                if (other._use == Use.Replacement) throw Busy();
                if (other._use != Use.SQLite) continue;
                if (!allowSqlite) return null;
                use = Use.SQLite;
                break;
            }
            var lease = new SiloFileLease(file, use);
            Active.Add(lease);
            return lease;
        }
    }

    internal static SiloFileLease Replace(string path)
    {
        var file = FileKey.Read(path);
        SiloFileLease lease;
        lock (Gate)
        {
            if (Active.Any(file.Matches)) throw Busy();
            lease = new SiloFileLease(file, Use.Replacement);
            Active.Add(lease);
        }
        try
        {
            // No local SQLite client can race the open, failed probe or close. OFD exclusion
            // independently rejects SQLite clients in other processes, including WAL readers.
            lease._exclusive = SiloFiles.LockForReplacement(path);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void RequireIdle(string path)
    {
        // Probe both local and external clients before inspection. Replacement acquires its
        // own reservation afterwards and rechecks the inspected file identities under it.
        using var probe = Replace(path);
    }

    internal static IOException Busy(Exception? cause = null) =>
        new("Silo database files are busy. Stop all database clients and preserve the complete file set.", cause);

    public void Dispose()
    {
        _exclusive?.Dispose();
        lock (Gate)
        {
            if (Active.Remove(this)) _finished?.TrySetResult();
        }
    }
}
