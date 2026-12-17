namespace BenchDiag.Core.Models;

public enum DiagnosticStatus
{
    Unknown,
    Passed,
    Warning,
    Failed,
    Unsupported
}

public sealed record MemorySlotInfo(
    string SlotLabel,
    bool IsPopulated,
    bool IsOnBoard,
    long? CapacityBytes,
    int? SpeedMhz,
    string? MemoryType,
    string? Manufacturer
);

public sealed record MemoryReport(
    long TotalInstalledBytes,
    int TotalSlotsReported,
    int FreeSlotsCount,
    int? EffectiveSpeedMhz,
    IReadOnlyList<MemorySlotInfo> Slots,
    DiagnosticStatus Status,
    string Notes
);

public sealed record StorageDriveReport(
    string DeviceId,
    string Model,
    string InterfaceType,      // NVMe, SATA, USB
    long? SizeBytes,
    int? TemperatureCelsius,
    int? HealthPercent,
    long? PowerOnHours,
    long? ReallocatedSectors,
    bool SmartAvailable,
    DiagnosticStatus Status,
    string Notes
);

public sealed record BatteryReport(
    bool HasBattery,
    string? DeviceName,
    int? DesignCapacityMwh,
    int? FullChargeCapacityMwh,
    double? WearPercent,
    int? CycleCount,
    int? ChargePercent,
    string? PowerState,          // Charging, Discharging, Full, AC
    DiagnosticStatus Status,
    string Notes
);

public sealed record ThermalReport(
    double? CpuTemperatureCelsius,
    double? CurrentClockMhz,
    double? BaseOrMaxClockMhz,
    bool IsThermalThrottling,
    int DurationSeconds,
    DiagnosticStatus Status,
    string Notes
);

public sealed record MediaDeviceInfo(
    string Id,
    string Name,
    string Kind                  // Camera, Microphone
);