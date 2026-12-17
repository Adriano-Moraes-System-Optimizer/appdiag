using System.Management;
using BenchDiag.Core.Interfaces;
using BenchDiag.Core.Models;

namespace BenchDiag.Windows.Probes;

public sealed class WindowsMemoryProbe : IMemoryProbe
{
    public Task<MemoryReport> GetMemoryReportAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CollectMemoryReport(cancellationToken), cancellationToken);
    }

    private static MemoryReport CollectMemoryReport(CancellationToken cancellationToken)
    {
        var slots = new List<MemorySlotInfo>();
        int? totalArraySlots = null;
        var notes = new List<string>();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var arraySearcher = new ManagementObjectSearcher(
                       @"root\cimv2",
                       "SELECT MemoryDevices FROM Win32_PhysicalMemoryArray"))
            {
                int sumDevices = 0;
                bool foundArray = false;

                foreach (ManagementObject obj in arraySearcher.Get())
                {
                    foundArray = true;
                    if (obj["MemoryDevices"] != null &&
                        int.TryParse(obj["MemoryDevices"].ToString(), out int devices) &&
                        devices > 0)
                    {
                        sumDevices += devices;
                    }
                }

                if (foundArray && sumDevices > 0)
                    totalArraySlots = sumDevices;
            }

            cancellationToken.ThrowIfCancellationRequested();

            using (var memSearcher = new ManagementObjectSearcher(
                       @"root\cimv2",
                       "SELECT BankLabel, DeviceLocator, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, MemoryType, Manufacturer FROM Win32_PhysicalMemory"))
            {
                int index = 1;
                foreach (ManagementObject obj in memSearcher.Get())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    long capacityBytes = obj["Capacity"] != null &&
                                         long.TryParse(obj["Capacity"].ToString(), out long cap)
                        ? cap
                        : 0L;

                    int? speedMhz = ParseSpeedMhz(obj["ConfiguredClockSpeed"]) ?? ParseSpeedMhz(obj["Speed"]);

                    string deviceLocator = obj["DeviceLocator"]?.ToString()?.Trim() ?? string.Empty;
                    string bankLabel = obj["BankLabel"]?.ToString()?.Trim() ?? string.Empty;
                    string manufacturer = obj["Manufacturer"]?.ToString()?.Trim() ?? "Desconhecido";

                    string slotLabel = !string.IsNullOrWhiteSpace(deviceLocator)
                        ? deviceLocator
                        : (!string.IsNullOrWhiteSpace(bankLabel) ? bankLabel : $"Slot {index}");

                    bool isOnBoard = slotLabel.Contains("onboard", StringComparison.OrdinalIgnoreCase) ||
                                     slotLabel.Contains("on-board", StringComparison.OrdinalIgnoreCase) ||
                                     slotLabel.Contains("system board", StringComparison.OrdinalIgnoreCase);

                    string memoryType = MapMemoryType(
                        obj["SMBIOSMemoryType"],
                        obj["MemoryType"],
                        isOnBoard);

                    slots.Add(new MemorySlotInfo(
                        SlotLabel: slotLabel,
                        IsPopulated: capacityBytes > 0,
                        IsOnBoard: isOnBoard,
                        CapacityBytes: capacityBytes > 0 ? capacityBytes : null,
                        SpeedMhz: speedMhz,
                        MemoryType: memoryType,
                        Manufacturer: manufacturer
                    ));

                    index++;
                }
            }
        }
        catch (Exception ex)
        {
            return new MemoryReport(
                TotalInstalledBytes: 0,
                TotalSlotsReported: 0,
                FreeSlotsCount: 0,
                EffectiveSpeedMhz: null,
                Slots: [],
                Status: DiagnosticStatus.Unknown,
                Notes: $"Falha ao consultar memória via WMI: {ex.Message}"
            );
        }

        long totalBytes = slots
            .Where(s => s.IsPopulated && s.CapacityBytes.HasValue)
            .Sum(s => s.CapacityBytes!.Value);

        int populatedCount = slots.Count(s => s.IsPopulated);
        int reportedSlots = Math.Max(totalArraySlots ?? slots.Count, populatedCount);
        int freeSlots = Math.Max(0, reportedSlots - populatedCount);

        int? effectiveSpeed = slots
            .Where(s => s.IsPopulated && s.SpeedMhz.HasValue && s.SpeedMhz.Value > 0)
            .Select(s => s.SpeedMhz!.Value)
            .DefaultIfEmpty(0)
            .Min();

        if (effectiveSpeed == 0)
            effectiveSpeed = null;

        if (totalArraySlots is null)
            notes.Add("Quantidade total de slots da placa-mãe não informada pelo SMBIOS/WMI; exibindo pentes detectados.");

        if (slots.Any(s => s.IsOnBoard))
            notes.Add("Detectado indicativo de memória soldada/on-board em pelo menos um registro.");

        var status = totalBytes > 0
            ? DiagnosticStatus.Passed
            : DiagnosticStatus.Warning;

        return new MemoryReport(
            TotalInstalledBytes: totalBytes,
            TotalSlotsReported: reportedSlots,
            FreeSlotsCount: freeSlots,
            EffectiveSpeedMhz: effectiveSpeed,
            Slots: slots,
            Status: status,
            Notes: notes.Count > 0 ? string.Join(" ", notes) : "Leitura de memória concluída."
        );
    }

    private static int? ParseSpeedMhz(object? raw)
    {
        if (raw == null) return null;
        return int.TryParse(raw.ToString(), out int mhz) && mhz > 0 ? mhz : null;
    }

    private static string MapMemoryType(object? smbiosTypeObj, object? legacyTypeObj, bool isOnBoard)
    {
        string baseType = "RAM";

        if (smbiosTypeObj != null && int.TryParse(smbiosTypeObj.ToString(), out int smbiosType))
        {
            baseType = smbiosType switch
            {
                20 => "DDR",
                21 => "DDR2",
                22 => "DDR2 FB-DIMM",
                24 => "DDR3",
                25 => "FBDIMM",
                26 => "DDR4",
                27 => "LPDDR",
                28 => "LPDDR2",
                29 => "LPDDR3",
                30 => "LPDDR4",
                34 => "DDR5",
                35 => "LPDDR5",
                _ => "RAM"
            };
        }
        else if (legacyTypeObj != null && int.TryParse(legacyTypeObj.ToString(), out int legacyType))
        {
            baseType = legacyType switch
            {
                20 => "DDR",
                21 => "DDR2",
                24 => "DDR3",
                26 => "DDR4",
                _ => "RAM"
            };
        }

        return isOnBoard ? $"{baseType} (On-Board)" : baseType;
    }
}