using BenchDiag.Core.Interfaces;
using BenchDiag.Core.Models;

namespace BenchDiag.Core.Services;

public sealed class TriageOrchestrator(
    IMemoryProbe memoryProbe,
    IStorageProbe storageProbe,
    IBatteryProbe batteryProbe,
    IThermalProbe thermalProbe)
{
    public async Task<(
        MemoryReport Memory,
        IReadOnlyList<StorageDriveReport> Drives,
        BatteryReport Battery,
        ThermalReport Thermal
    )> RunInitialScanAsync(CancellationToken cancellationToken = default)
    {
        var memoryTask = memoryProbe.GetMemoryReportAsync(cancellationToken);
        var storageTask = storageProbe.GetDrivesReportAsync(cancellationToken);
        var batteryTask = batteryProbe.GetBatteryReportAsync(cancellationToken);
        var thermalTask = thermalProbe.SampleThermalAsync(cancellationToken);

        await Task.WhenAll(memoryTask, storageTask, batteryTask, thermalTask);

        return (
            await memoryTask,
            await storageTask,
            await batteryTask,
            await thermalTask
        );
    }
}