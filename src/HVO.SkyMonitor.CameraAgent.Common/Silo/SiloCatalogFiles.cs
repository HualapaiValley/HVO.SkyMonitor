using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>
/// A rebuild seals <c>.building</c> before publishing it as <c>.replacement</c> (#1965 4.6).
/// Retirement moves the main first, so an interruption can leave committed pages under the live name.
/// Before moving or deleting anything, <see cref="RecoverAsync"/> checks the entire set, including a
/// retired copy left after installation. A valid replacement cannot authorize removal of a foreign table.
/// Ownership includes the complete schema, even names such as <c>sqliteXforeign</c>, and the binding.
/// Refusal preserves the durable files and recovery names. A live SQLite reader can update WAL read marks.
/// </summary>
internal static class SiloCatalogFiles
{
    public const string BuildingSuffix = ".building";
    public const string ReplacementSuffix = ".replacement";
    public const string RetiredSuffix = ".retired";
    public const string InspectionInfix = ".inspect-";

    private static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    public static string Building(string target) => target + BuildingSuffix;

    public static string Replacement(string target) => target + ReplacementSuffix;

    public static string Retired(string target) => target + RetiredSuffix;

    internal static SiloFiles Capture(string target, bool includeBuilder = true)
    {
        var sources = CatalogSources(target);
        return SiloFiles.Capture((includeBuilder ? sources.Append(Building(target)) : sources).SelectMany(DatabaseFiles));
    }

    private static IEnumerable<string> DatabaseFiles(string path) =>
        Sidecars.Select(suffix => path + suffix).Prepend(path);

    private static bool HasRecoveryFiles(string target) =>
        new[] { Replacement(target), Retired(target), Building(target) }.SelectMany(DatabaseFiles)
            .Any(path => SiloFiles.Identity(path) is not null);

    // The retired main moves first during retirement and last during restoration. Until the live main
    // exists, either durable companion can still have the other name. Never guess between two copies.
    internal static async ValueTask PreflightAsync(string target, SiloSqliteFormat format,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken, bool requireLive = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(target)!;
        if (requireLive && !HasRecoveryFiles(target))
        {
            // With just the live catalog, its SQLite snapshot can coexist with other local clients.
            if (!await SiloSqlite.InspectAsync(target, format, metadata, directory, cancellationToken).ConfigureAwait(false))
                throw MissingCatalog();
            return;
        }
        var files = Capture(target);
        var retired = Retired(target);
        var replacement = Replacement(target);
        var building = Building(target);
        var split = !File.Exists(target) && File.Exists(retired);
        var hasLive = !split &&
            await SiloSqlite.InspectAsync(target, format, metadata, directory, cancellationToken).ConfigureAwait(false);

        if (File.Exists(retired))
        {
            var wal = Companion("-wal");
            var journal = Companion("-journal");
            var proven = await SiloSqlite.InspectAsync(retired, format, metadata, directory, cancellationToken,
                walPath: wal, journalPath: journal).ConfigureAwait(false);
            if (!proven && !File.Exists(replacement) && split)
                throw new SiloFormatRefusedException(format.Subject + " retired copy", "an empty or unproven catalog", format.Format);
        }
        else if (Sidecars.Any(suffix => File.Exists(retired + suffix)))
            throw Ambiguous();

        // A sealed replacement is a single file. Installing only its main after judging an attached
        // WAL or journal would publish a different database from the one just validated.
        if (Sidecars.Any(suffix => File.Exists(replacement + suffix)))
            throw Ambiguous();
        if (File.Exists(replacement) &&
            !await SiloSqlite.InspectAsync(replacement, format, metadata, directory, cancellationToken).ConfigureAwait(false))
            throw new SiloFormatRefusedException(format.Subject + " replacement", "an empty or unproven catalog", format.Format);

        // An interrupted creation can leave empty files. A nonempty recovery file may contain
        // evidence SQLite would ignore (for example, a truncated WAL or a short SHM).
        var mainLength = Length(building);
        var walLength = Length(building + "-wal");
        var shmLength = Length(building + "-shm");
        var journalLength = Length(building + "-journal");
        var hasBuilderEvidence = walLength > 0 || shmLength > 0 || journalLength > 0;
        if (mainLength is null && (walLength is not null || shmLength is not null || journalLength is not null))
            throw Ambiguous();
        if (mainLength is > 0 and < 100 || walLength is > 0 and < 32 ||
            shmLength is > 0 and < 32 * 1024 || journalLength is > 0 and < 28)
            throw new SiloFormatRefusedException(format.Subject + " builder", "truncated SQLite files", format.Format, sqlite: true);
        if (mainLength == 0 && hasBuilderEvidence)
            throw Ambiguous();
        if (mainLength > 0 &&
            !await SiloSqlite.InspectAsync(building, format, metadata, directory, cancellationToken).ConfigureAwait(false) &&
            hasBuilderEvidence)
            throw Ambiguous();
        files.RequireUnchanged();
        if (requireLive && !hasLive)
            throw MissingCatalog();

        static long? Length(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : null;

        string Companion(string suffix)
        {
            if (!split || !File.Exists(target + suffix)) return retired + suffix;
            if (File.Exists(retired + suffix)) throw Ambiguous();
            return target + suffix;
        }

        SiloFormatRefusedException Ambiguous() =>
            new(format.Subject, "ambiguous catalog recovery files", format.Format, sqlite: true);

        SiloFormatRefusedException MissingCatalog() =>
            new(format.Subject, "a missing or empty database", format.Format, sqlite: true);
    }

    public static ValueTask RecoverAsync(
        string target, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken) =>
        RecoverAsync(target, format, metadata, null, cancellationToken);

    internal static async ValueTask RecoverAsync(
        string target, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata, ISiloFaults? faults,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(format);
        var files = Capture(target);
        var scratch = InspectionScratch([.. CatalogSources(target), Building(target)]);
        var replacement = Replacement(target);
        var retired = Retired(target);
        var building = Building(target);
        if (scratch.Count == 0 && !File.Exists(replacement) && !File.Exists(retired) && !DatabaseFiles(building).Any(File.Exists))
        {
            await PreflightAsync(target, format, metadata, cancellationToken).ConfigureAwait(false);
            files.RequireUnchanged();
            return;
        }
        // Avoid even a temporary SQLite reader on a known busy recovery set. Repeat exclusion
        // under each reservation after validation, then check the validated file identities.
        foreach (var path in CatalogSources(target).Append(building))
            SiloFileLease.RequireIdle(path);
        await PreflightAsync(target, format, metadata, cancellationToken).ConfigureAwait(false);
        using var liveLock = SiloFileLease.Replace(target);
        using var retiredLock = SiloFileLease.Replace(retired);
        using var replacementLock = SiloFileLease.Replace(replacement);
        using var buildingLock = SiloFileLease.Replace(building);
        files.RequireUnchanged();
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var file in scratch)
            DeleteIfPresent(file);
        files.RequireUnchanged();
        Recover(target, faults);
    }

    /// <summary>The files the catalog's recovery inspects: the catalog, its replacement and its retired copy.</summary>
    public static IReadOnlyList<string> CatalogSources(string target) => [target, Replacement(target), Retired(target)];

    /// <summary>
    /// The inspection copies a crash left behind for exactly these inspected source files, and nothing else:
    /// <c>&lt;source&gt;.inspect-&lt;32 hex&gt;</c>, optionally with a SQLite sidecar suffix. Each caller names only the
    /// sources its own inspections can emit, so a name under another source, or one an operator gave under the same
    /// prefix, is never matched.
    /// </summary>
    public static IReadOnlyList<string> InspectionScratch(IReadOnlyList<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var result = new List<string>();
        foreach (var source in sources)
        {
            var directory = Path.GetDirectoryName(source)!;
            if (!Directory.Exists(directory))
            {
                continue;
            }
            var prefix = Path.GetFileName(source) + InspectionInfix;
            foreach (var path in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                if (IsEmittedScratch(Path.GetFileName(path).AsSpan(prefix.Length)))
                {
                    result.Add(path);
                }
            }
        }
        return result;
    }

    /// <summary>The emitted tail: a 32-character lowercase hex token, then nothing or one SQLite sidecar suffix.</summary>
    private static bool IsEmittedScratch(ReadOnlySpan<char> tail)
    {
        const int TokenLength = 32;
        if (tail.Length < TokenLength)
        {
            return false;
        }
        foreach (var character in tail[..TokenLength])
        {
            if (!char.IsAsciiDigit(character) && character is not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }
        var suffix = tail[TokenLength..];
        if (suffix.IsEmpty)
        {
            return true;
        }
        foreach (var sidecar in Sidecars)
        {
            if (suffix.SequenceEqual(sidecar))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Remove the inspection scratch of exactly these sources, once the database they belong to is proven this instance's
    /// own.
    /// </summary>
    public static void DeleteInspectionScratch(IReadOnlyList<string> sources)
    {
        foreach (var file in InspectionScratch(sources))
        {
            DeleteIfPresent(file);
        }
    }

    /// <summary>Finish or discard an interrupted replacement; only after <see cref="RecoverAsync"/> has validated it.</summary>
    private static void Recover(string target, ISiloFaults? faults)
    {
        var directory = Path.GetDirectoryName(target)!;
        DeleteWithSidecars(Building(target));
        var replacement = Replacement(target);
        var retired = Retired(target);
        if (File.Exists(replacement))
        {
            var sealedFiles = SiloFiles.Capture(DatabaseFiles(replacement));
            if (File.Exists(target))
            {
                Retire(target);
            }
            else
            {
                // The main file was retired; finish moving its committed WAL beside it.
                MoveIfPresent(target + "-wal", retired + "-wal");
                MoveIfPresent(target + "-journal", retired + "-journal");
                DeleteIfPresent(target + "-shm");
            }
            if (faults is not null)
            {
                var retiredFiles = Capture(target);
                faults.Hit(SiloFaultPoint.AfterTargetRetired);
                retiredFiles.RequireUnchanged();
            }
            sealedFiles.RequireUnchanged();
            File.Move(replacement, target);
            DurableSync.Directory(directory);
        }
        else if (!File.Exists(target) && File.Exists(retired))
        {
            // Retired with no replacement to install: put the previous catalog back, with its WAL.
            MoveIfPresent(retired + "-wal", target + "-wal");
            MoveIfPresent(retired + "-journal", target + "-journal");
            File.Move(retired, target);
            DurableSync.Directory(directory);
        }
        if (File.Exists(target) && (File.Exists(retired) || Sidecars.Any(suffix => File.Exists(retired + suffix))))
        {
            DeleteWithSidecars(retired);
            DurableSync.Directory(directory);
        }
    }

    /// <summary>Move the live catalog aside, main file first, then the WAL and rollback journal that belong to it.</summary>
    private static void Retire(string target)
    {
        var retired = Retired(target);
        DeleteWithSidecars(retired);
        File.Move(target, retired);
        MoveIfPresent(target + "-wal", retired + "-wal");
        MoveIfPresent(target + "-journal", retired + "-journal");
        DeleteIfPresent(target + "-shm");
        DurableSync.Directory(Path.GetDirectoryName(target)!);
    }

    public static void DeleteWithSidecars(string path)
    {
        foreach (var suffix in Sidecars)
        {
            DeleteIfPresent(path + suffix);
        }
        DeleteIfPresent(path);
    }

    private static void MoveIfPresent(string from, string to)
    {
        if (File.Exists(from))
        {
            File.Move(from, to);
        }
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
