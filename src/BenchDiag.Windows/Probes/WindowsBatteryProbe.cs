using System.Management;
using BenchDiag.Core.Interfaces;
using BenchDiag.Core.Models;

namespace BenchDiag.Windows.Probes;

public sealed class WindowsBatteryProbe : IBatteryProbe
{
    public Task<BatteryReport> GetBatteryReportAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CollectBatteryReport(cancellationToken), cancellationToken);
    }

    private static BatteryReport CollectBatteryReport(CancellationToken cancellationToken)
    {
        bool hasBattery = false;
        string? deviceName = null;
        int? chargePercent = null;
        string? powerState = null;

        int? designCapacityMwh = null;
        int? fullChargeCapacityMwh = null;
        int? cycleCount = null;
        var notes = new List<string>();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var batterySearcher = new ManagementObjectSearcher(
                       @"root\cimv2",
                       "SELECT Name, EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery"))
            {
                foreach (ManagementObject obj in batterySearcher.Get())
                {
                    hasBattery = true;
                    deviceName = obj["Name"]?.ToString()?.Trim();

                    if (obj["EstimatedChargeRemaining"] != null &&
                        int.TryParse(obj["EstimatedChargeRemaining"].ToString(), out int pct))
                    {
                        chargePercent = pct;
                    }

                    if (obj["BatteryStatus"] != null &&
                        int.TryParse(obj["BatteryStatus"].ToString(), out int statusCode))
                    {
                        powerState = MapBatteryStatus(statusCode);
                    }

                    break; // Para o MVP, foca na bateria principal
                }
            }

            if (!hasBattery)
            {
                return new BatteryReport(
                    HasBattery: false,
                    DeviceName: null,
                    DesignCapacityMwh: null,
                    FullChargeCapacityMwh: null,
                    WearPercent: null,
                    CycleCount: null,
                    ChargePercent: null,
                    PowerState: "Sem bateria (AC / Desktop)",
                    Status: DiagnosticStatus.Unsupported,
                    Notes: "Nenhuma bateria detectada no sistema."
                );
            }

            // Capacidade de projeto (mWh) via root\wmi -> BatteryStaticData
            cancellationToken.ThrowIfCancellationRequested();
            using (var staticSearcher = new ManagementObjectSearcher(
                       @"root\wmi",
                       "SELECT DesignedCapacity FROM BatteryStaticData"))
            {
                foreach (ManagementObject obj in staticSearcher.Get())
                {
                    if (obj["DesignedCapacity"] != null &&
                        int.TryParse(obj["DesignedCapacity"].ToString(), out int cap) &&
                        cap > 0)
                    {
                        designCapacityMwh = cap;
                        break;
                    }
                }
            }

            // Capacidade máxima atual (mWh) via root\wmi -> BatteryFullChargedCapacity
            cancellationToken.ThrowIfCancellationRequested();
            using (var fullChargeSearcher = new ManagementObjectSearcher(
                       @"root\wmi",
                       "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
            {
                foreach (ManagementObject obj in fullChargeSearcher.Get())
                {
                    if (obj["FullChargedCapacity"] != null &&
                        int.TryParse(obj["FullChargedCapacity"].ToString(), out int cap) &&
                        cap > 0)
                    {
                        fullChargeCapacityMwh = cap;
                        break;
                    }
                }
            }

            // Ciclos via root\wmi -> BatteryCycleCount
            cancellationToken.ThrowIfCancellationRequested();
            using (var cycleSearcher = new ManagementObjectSearcher(
                       @"root\wmi",
                       "SELECT CycleCount FROM BatteryCycleCount"))
            {
                foreach (ManagementObject obj in cycleSearcher.Get())
                {
                    if (obj["CycleCount"] != null &&
                        int.TryParse(obj["CycleCount"].ToString(), out int cycles) &&
                        cycles >= 0)
                    {
                        cycleCount = cycles;
                        break;
                    }
                }
            }
        }
        catch (ManagementException ex)
        {
            notes.Add($"Alguns dados avançados de bateria (root\\wmi) não puderam ser lidos: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new BatteryReport(
                HasBattery: false,
                DeviceName: deviceName,
                DesignCapacityMwh: null,
                FullChargeCapacityMwh: null,
                WearPercent: null,
                CycleCount: null,
                ChargePercent: chargePercent,
                PowerState: powerState,
                Status: DiagnosticStatus.Unknown,
                Notes: $"Erro ao consultar bateria: {ex.Message}"
            );
        }

        double? wearPercent = null;
        if (designCapacityMwh is > 0 && fullChargeCapacityMwh is > 0)
        {
            double rawWear = (1.0 - ((double)fullChargeCapacityMwh.Value / designCapacityMwh.Value)) * 100.0;
            wearPercent = Math.Round(Math.Clamp(rawWear, 0.0, 100.0), 1);
        }
        else
        {
            notes.Add("Capacidade nominal ou carga máxima atual não exposta pelo firmware para cálculo de desgaste.");
        }

        if (cycleCount is null)
            notes.Add("Contagem de ciclos não informada pelo controlador da bateria.");

        DiagnosticStatus status = DiagnosticStatus.Passed;
        if (wearPercent.HasValue)
        {
            if (wearPercent.Value >= 50.0)
                status = DiagnosticStatus.Failed;
            else if (wearPercent.Value >= 20.0)
                status = DiagnosticStatus.Warning;
        }

        return new BatteryReport(
            HasBattery: true,
            DeviceName: string.IsNullOrWhiteSpace(deviceName) ? "Bateria Principal" : deviceName,
            DesignCapacityMwh: designCapacityMwh,
            FullChargeCapacityMwh: fullChargeCapacityMwh,
            WearPercent: wearPercent,
            CycleCount: cycleCount,
            ChargePercent: chargePercent,
            PowerState: powerState ?? "Desconhecido",
            Status: status,
            Notes: notes.Count > 0 ? string.Join(" ", notes) : "Leitura de bateria concluída."
        );
    }

    private static string MapBatteryStatus(int code) => code switch
    {
        1 => "Descarregando",
        2 => "Na tomada (AC)",
        3 => "Totalmente carregada",
        4 => "Baixa",
        5 => "Crítica",
        6 => "Carregando",
        7 => "Carregando e alta",
        8 => "Carregando e baixa",
        9 => "Carregando e crítica",
        10 => "Indefinido",
        11 => "Parcialmente carregada",
        _ => $"Status ({code})"
    };
}