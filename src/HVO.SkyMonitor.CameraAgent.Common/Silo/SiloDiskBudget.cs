using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal enum SiloSpacePurpose { Capture, Restore, Catalog, Cleanup }

/// <summary>Physical block accounting. Available bytes already include versions, staging, and trash on the mount.</summary>
internal readonly record struct SiloPhysicalHeadroom(long TotalBytes, long AvailableBytes, long? TrashBytes = null,
    StorageCapacity? StateCapacity = null, SiloReclaimRoot? ReclaimRoot = null);

internal readonly record struct SiloReclaimRoot(uint DeviceMajor, uint DeviceMinor, ulong Inode, bool TracksTrash);

internal sealed record SiloPhysicalAllocation(string Id, long Bytes);

internal interface ISiloDiskBudget
{
    Task? AdmissionRelease { get; }

    bool IsReclamationPressureActive();

    long ReclaimCaptureHourBytes { get; }

    SiloPhysicalHeadroom? Observe();

    SiloPhysicalHeadroom? ObserveReclamation() => Observe();

    IDisposable? TryReserve(SiloSpacePurpose purpose, long bytes);

    /// <summary>Returns an allocation only when the observer can bind measured blocks to this exact version.</summary>
    long? ReadExactAllocationBytes(SiloExactLocator locator);
}

internal sealed class SiloDiskBudget(
    Func<SiloPhysicalHeadroom> measure,
    long captureReserve,
    long catalogReserve,
    long cleanupReserve,
    long recoveryMargin,
    Func<SiloExactLocator, long?>? measureAllocation = null, long? reclaimCaptureHourBytes = null, Func<long?>? measureTrash = null,
    Func<SiloReclaimRoot?>? measureReclaimRoot = null) : ISiloDiskBudget
{
    internal const long GiB = 1024L * 1024 * 1024;
    internal const int RetentionSweepSeconds = 15;
    private const int PhysicalReclaimBudgetSeconds = 600;

    // Both spools can write while capture continues. Budget their full burst plus the
    // configured physical capture writes over one sweep and the stock trash-drain window.
    private readonly decimal _pressureHeadroom = recoveryMargin + 2m * captureReserve +
        Math.Ceiling((decimal)(reclaimCaptureHourBytes ?? 0) * (RetentionSweepSeconds + PhysicalReclaimBudgetSeconds) / 3600);
    private readonly object _gate = new();
    private long _reserved;
    private long _nextCapture;
    private TaskCompletionSource? _release;

    internal static long InstallerReserve(long total) => SiloCapacityReserve.InstallerBytes(total);

    public Task? AdmissionRelease
    {
        get
        {
            lock (_gate) return _release?.Task;
        }
    }

    public bool IsReclamationPressureActive()
    {
        lock (_gate)
            return ObserveLocked() is { } sample && IsReclamationPressureActiveLocked(sample);
    }

    private bool IsReclamationPressureActiveLocked(SiloPhysicalHeadroom sample) =>
        _release is not null || sample.AvailableBytes <= AdmissionFloor(sample.TotalBytes) + _pressureHeadroom;

    private decimal AdmissionFloor(long totalBytes) =>
        InstallerReserve(totalBytes) + (decimal)catalogReserve + cleanupReserve + _reserved + _nextCapture;

    internal (CameraAgentSiloCapacity? Capacity, StorageCapacity? StatePressureCapacity, bool AdmissionHeld) ReadCapacity()
    {
        lock (_gate)
        {
            if (ObserveLocked(out var siloMargin, out var stateMargin) is not { } sample) return (null, null, true);
            var floor = AdmissionFloor(sample.TotalBytes);
            var capacity = new CameraAgentSiloCapacity(sample.TotalBytes, sample.AvailableBytes, InstallerReserve(sample.TotalBytes),
                sample.StateCapacity?.AvailableBytes, sample.StateCapacity is { } state ? InstallerReserve(state.TotalBytes) : null,
                captureReserve, catalogReserve, cleanupReserve, recoveryMargin, _reserved, _nextCapture,
                Math.Min(sample.TotalBytes / 20, ReclaimCaptureHourBytes))
            {
                AdmissionHoldFloorBytes = floor,
                AdmissionReleaseFloorBytes = floor + recoveryMargin,
                StateAdmissionHoldFloorBytes = sample.StateCapacity is { } separate ? AdmissionFloor(separate.TotalBytes) : null,
                PressureReclamationThresholdBytes = floor + _pressureHeadroom,
                PressureReclamationActive = IsReclamationPressureActiveLocked(sample)
            };
            var admissionHeld = _release is not null;
            // If Silo has recovered and admission is still held, State is blocking it.
            var stateHoldsAdmission = admissionHeld && siloMargin > 0 &&
                (stateMargin <= 0 || siloMargin >= recoveryMargin);
            // When both mounts hold admission, report critical State pressure ahead of a Silo warning.
            var stateHasMoreSeverePressure = siloMargin <= 0 && stateMargin <= 0 &&
                sample.StateCapacity is { IsCriticallyLow: true } &&
                !new StorageCapacity(sample.TotalBytes, sample.AvailableBytes).IsCriticallyLow;
            return (capacity, stateHoldsAdmission || stateHasMoreSeverePressure ? sample.StateCapacity : null, admissionHeld);
        }
    }

    public SiloPhysicalHeadroom? Observe()
    {
        lock (_gate) return ObserveLocked();
    }

    public SiloPhysicalHeadroom? ObserveReclamation()
    {
        var root = measureReclaimRoot?.Invoke();
        var trash = measureTrash?.Invoke();
        SiloPhysicalHeadroom? sample;
        lock (_gate)
            sample = ObserveLocked();
        // A remount between the directory walk and capacity measurement would mix two filesystems.
        if (measureReclaimRoot is not null && (root is null || root != measureReclaimRoot())) return null;
        return sample is { } observed
            ? observed with { TrashBytes = measureTrash is null ? observed.TrashBytes : trash, ReclaimRoot = root ?? observed.ReclaimRoot }
            : null;
    }

    private SiloPhysicalHeadroom? ObserveLocked() => ObserveLocked(out _, out _);

    private SiloPhysicalHeadroom? ObserveLocked(out decimal siloMargin, out decimal stateMargin)
    {
        siloMargin = stateMargin = 0;
        SiloPhysicalHeadroom sample;
        try
        {
            sample = measure();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Hold();
            return null;
        }
        if (sample.TotalBytes <= 0 || sample.AvailableBytes < 0 || sample.AvailableBytes > sample.TotalBytes ||
            sample.TrashBytes < 0)
        {
            Hold();
            return null;
        }

        siloMargin = sample.AvailableBytes - AdmissionFloor(sample.TotalBytes);
        stateMargin = sample.StateCapacity is { } state
            ? state.AvailableBytes - AdmissionFloor(state.TotalBytes)
            : decimal.MaxValue;
        if (siloMargin <= 0 || stateMargin <= 0)
            Hold();
        else if (_release is { } release && siloMargin >= recoveryMargin && stateMargin >= recoveryMargin)
        {
            _release = null;
            _nextCapture = 0;
            release.TrySetResult();
        }
        return sample;
    }

    public IDisposable? TryReserve(SiloSpacePurpose purpose, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            var sample = ObserveLocked();
            if (sample is null) return null;
            var floor = purpose switch
            {
                SiloSpacePurpose.Cleanup => 0m,
                SiloSpacePurpose.Catalog => cleanupReserve,
                SiloSpacePurpose.Capture => (decimal)InstallerReserve(sample.Value.TotalBytes) + catalogReserve + cleanupReserve,
                SiloSpacePurpose.Restore => (decimal)InstallerReserve(sample.Value.TotalBytes) + catalogReserve + cleanupReserve + captureReserve,
                _ => throw new ArgumentOutOfRangeException(nameof(purpose))
            };
            var stateTooFull = sample.Value.StateCapacity is { } state &&
                (decimal)state.AvailableBytes - _reserved - bytes < (purpose is SiloSpacePurpose.Capture or SiloSpacePurpose.Restore
                    ? floor - InstallerReserve(sample.Value.TotalBytes) + InstallerReserve(state.TotalBytes) : floor);
            if ((decimal)sample.Value.AvailableBytes - _reserved - bytes < floor || stateTooFull ||
                (purpose is SiloSpacePurpose.Capture or SiloSpacePurpose.Restore && _release is not null))
            {
                if (purpose == SiloSpacePurpose.Capture)
                {
                    _nextCapture = Math.Max(bytes, _nextCapture);
                    Hold();
                }
                return null;
            }
            _reserved += bytes;
            return new Reservation(this, bytes);
        }
    }

    public long? ReadExactAllocationBytes(SiloExactLocator locator) => measureAllocation?.Invoke(locator) is > 0 and var bytes ? bytes : null;

    public long ReclaimCaptureHourBytes => reclaimCaptureHourBytes ?? long.MaxValue;

    private void Hold() => _release ??= new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Reservation(SiloDiskBudget owner, long bytes) : IDisposable
    {
        private SiloDiskBudget? _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } budget) return;
            lock (budget._gate) budget._reserved -= bytes;
        }
    }
}
