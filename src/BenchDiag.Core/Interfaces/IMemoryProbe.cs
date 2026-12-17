using BenchDiag.Core.Models;

namespace BenchDiag.Core.Interfaces;

public interface IMemoryProbe
{
    Task<MemoryReport> GetMemoryReportAsync(CancellationToken cancellationToken = default);
}

public interface IStorageProbe
{
    Task<IReadOnlyList<StorageDriveReport>> GetDrivesReportAsync(CancellationToken cancellationToken = default);
}

public interface IBatteryProbe
{
    Task<BatteryReport> GetBatteryReportAsync(CancellationToken cancellationToken = default);
}

public interface IThermalProbe
{
    Task<ThermalReport> SampleThermalAsync(CancellationToken cancellationToken = default);

    Task<ThermalReport> RunQuickStressAsync(
        TimeSpan duration,
        IProgress<ThermalReport>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IMediaDeviceProbe
{
    Task<IReadOnlyList<MediaDeviceInfo>> GetCamerasAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default);
}

public interface IReportExporter
{
    string BuildServiceOrderSummary(
        string machineName,
        string osDescription,
        MemoryReport? memory,
        IReadOnlyList<StorageDriveReport>? drives,
        BatteryReport? battery,
        ThermalReport? thermal,
        IDictionary<string, DiagnosticStatus>? peripheralStatuses);
}