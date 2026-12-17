using System.Diagnostics;
using System.Management;
using System.Text.Json;
using BenchDiag.Core.Interfaces;
using BenchDiag.Core.Models;

namespace BenchDiag.Windows.Probes;

public sealed class WindowsStorageProbe : IStorageProbe
{
    private readonly string _smartctlPath;

    public WindowsStorageProbe(string? smartctlPath = null)
    {
        _smartctlPath = string.IsNullOrWhiteSpace(smartctlPath)
            ? Path.Combine(AppContext.BaseDirectory, "Tools", "smartctl.exe")
            : smartctlPath;
    }

    public Task<IReadOnlyList<StorageDriveReport>> GetDrivesReportAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CollectDrivesReport(cancellationToken), cancellationToken);
    }

    private List<StorageDriveReport> CollectDrivesReport(CancellationToken cancellationToken)
    {
        var results = new List<StorageDriveReport>();

        if (!File.Exists(_smartctlPath))
        {
            results.Add(new StorageDriveReport(
                DeviceId: "smartctl",
                Model: "smartctl.exe não encontrado",
                InterfaceType: "N/A",
                SizeBytes: null,
                TemperatureCelsius: null,
                HealthPercent: null,
                PowerOnHours: null,
                ReallocatedSectors: null,
                SmartAvailable: false,
                Status: DiagnosticStatus.Unknown,
                Notes: $"Coloque o binário smartctl.exe em '{_smartctlPath}' ou informe o caminho no construtor."
            ));
            return results;
        }

        Dictionary<string, long> wmiSizesByIndex = GetPhysicalDiskSizesViaWmi();
        List<ScannedDevice> scannedDevices = ScanDevices(cancellationToken);

        if (scannedDevices.Count == 0)
        {
            results.Add(new StorageDriveReport(
                DeviceId: "scan",
                Model: "Nenhum disco detectado pelo smartctl",
                InterfaceType: "Desconhecido",
                SizeBytes: null,
                TemperatureCelsius: null,
                HealthPercent: null,
                PowerOnHours: null,
                ReallocatedSectors: null,
                SmartAvailable: false,
                Status: DiagnosticStatus.Warning,
                Notes: "Verifique permissões de Administrador (necessárias para acesso direto ao SMART no Windows) ou conexões."
            ));
            return results;
        }

        foreach (var dev in scannedDevices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(QueryDriveSmart(dev, wmiSizesByIndex, cancellationToken));
        }

        return results;
    }

    private List<ScannedDevice> ScanDevices(CancellationToken cancellationToken)
    {
        var list = new List<ScannedDevice>();
        string json = RunSmartctl("--scan --json", cancellationToken);

        if (string.IsNullOrWhiteSpace(json))
            return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var devicesEl) ||
                devicesEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in devicesEl.EnumerateArray())
            {
                string? name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? infoName = item.TryGetProperty("info_name", out var info) ? info.GetString() : null;
                string? protocol = item.TryGetProperty("protocol", out var proto) ? proto.GetString() : null;
                string? devType = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;

                if (!string.IsNullOrWhiteSpace(name))
                {
                    list.Add(new ScannedDevice(
                        Name: name,
                        InfoName: infoName ?? name,
                        Protocol: protocol,
                        DeviceType: devType
                    ));
                }
            }
        }
        catch
        {
            // Se o --scan não retornar JSON válido em algum ambiente específico, retorna lista vazia
        }

        return list;
    }

    private StorageDriveReport QueryDriveSmart(
        ScannedDevice dev,
        Dictionary<string, long> wmiSizesByIndex,
        CancellationToken cancellationToken)
    {
        string args = !string.IsNullOrWhiteSpace(dev.DeviceType)
            ? $"-a -d {QuoteArg(dev.DeviceType)} --json {QuoteArg(dev.Name)}"
            : $"-a --json {QuoteArg(dev.Name)}";

        string rawJson = RunSmartctl(args, cancellationToken);

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new StorageDriveReport(
                DeviceId: dev.InfoName,
                Model: "Falha ao ler saída do smartctl",
                InterfaceType: MapInterfaceType(dev.Protocol, dev.DeviceType, null),
                SizeBytes: TryMatchWmiSize(dev.Name, wmiSizesByIndex),
                TemperatureCelsius: null,
                HealthPercent: null,
                PowerOnHours: null,
                ReallocatedSectors: null,
                SmartAvailable: false,
                Status: DiagnosticStatus.Unknown,
                Notes: "smartctl não retornou dados JSON."
            );
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            string model = "Disco Desconhecido";
            if (root.TryGetProperty("model_name", out var modelNameEl) && !string.IsNullOrWhiteSpace(modelNameEl.GetString()))
                model = modelNameEl.GetString()!.Trim();
            else if (root.TryGetProperty("scsi_model_name", out var scsiModelEl) && !string.IsNullOrWhiteSpace(scsiModelEl.GetString()))
                model = scsiModelEl.GetString()!.Trim();
            else if (root.TryGetProperty("device", out var devEl) && devEl.TryGetProperty("info_name", out var infoEl) && !string.IsNullOrWhiteSpace(infoEl.GetString()))
                model = infoEl.GetString()!.Trim();

            string? transportType = null;
            if (root.TryGetProperty("interface_type", out var ifTypeEl) && ifTypeEl.ValueKind == JsonValueKind.Object)
            {
                if (ifTypeEl.TryGetProperty("name", out var ifNameEl))
                    transportType = ifNameEl.GetString();
            }

            string interfaceType = MapInterfaceType(dev.Protocol, dev.DeviceType, transportType);

            long? sizeBytes = null;
            if (root.TryGetProperty("user_capacity", out var capEl) &&
                capEl.ValueKind == JsonValueKind.Object &&
                capEl.TryGetProperty("bytes", out var bytesEl) &&
                bytesEl.TryGetInt64(out long parsedBytes) &&
                parsedBytes > 0)
            {
                sizeBytes = parsedBytes;
            }
            else
            {
                sizeBytes = TryMatchWmiSize(dev.Name, wmiSizesByIndex);
            }

            int? temperature = null;
            if (root.TryGetProperty("temperature", out var tempEl) &&
                tempEl.ValueKind == JsonValueKind.Object &&
                tempEl.TryGetProperty("current", out var currTempEl) &&
                currTempEl.TryGetInt32(out int tVal))
            {
                temperature = tVal;
            }

            long? powerOnHours = null;
            if (root.TryGetProperty("power_on_time", out var potEl) &&
                potEl.ValueKind == JsonValueKind.Object &&
                potEl.TryGetProperty("hours", out var hoursEl) &&
                hoursEl.TryGetInt64(out long hVal))
            {
                powerOnHours = hVal;
            }

            int? healthPercent = null;
            long? reallocatedSectors = null;
            bool smartPassed = true;
            bool smartAvailable = false;
            var notes = new List<string>();

            // Status geral SMART reportado pelo firmware
            if (root.TryGetProperty("smart_status", out var smartStatusEl) &&
                smartStatusEl.ValueKind == JsonValueKind.Object &&
                smartStatusEl.TryGetProperty("passed", out var passedEl) &&
                (passedEl.ValueKind == JsonValueKind.True || passedEl.ValueKind == JsonValueKind.False))
            {
                smartAvailable = true;
                smartPassed = passedEl.GetBoolean();
                if (!smartPassed)
                    notes.Add("SMART reportou falha (PASSED = false).");
            }

            // NVMe: percentage_used -> saúde estimada = 100 - percentage_used
            if (root.TryGetProperty("nvme_smart_health_information_log", out var nvmeLog) &&
                nvmeLog.ValueKind == JsonValueKind.Object)
            {
                smartAvailable = true;

                if (nvmeLog.TryGetProperty("percentage_used", out var pctUsedEl) &&
                    pctUsedEl.TryGetInt32(out int pctUsed))
                {
                    healthPercent = Math.Clamp(100 - pctUsed, 0, 100);
                }

                if (temperature is null &&
                    nvmeLog.TryGetProperty("temperature", out var nvmeTempEl) &&
                    nvmeTempEl.TryGetInt32(out int nTemp))
                {
                    temperature = nTemp;
                }

                if (powerOnHours is null &&
                    nvmeLog.TryGetProperty("power_on_hours", out var nvmeHoursEl) &&
                    nvmeHoursEl.TryGetInt64(out long nHours))
                {
                    powerOnHours = nHours;
                }

                if (nvmeLog.TryGetProperty("media_errors", out var mediaErrEl) &&
                    mediaErrEl.TryGetInt64(out long mErr) &&
                    mErr > 0)
                {
                    reallocatedSectors = (reallocatedSectors ?? 0) + mErr;
                    notes.Add($"NVMe media_errors: {mErr}.");
                }
            }

            // ATA / SATA: tabela de atributos SMART
            if (root.TryGetProperty("ata_smart_attributes", out var ataAttrEl) &&
                ataAttrEl.ValueKind == JsonValueKind.Object &&
                ataAttrEl.TryGetProperty("table", out var tableEl) &&
                tableEl.ValueKind == JsonValueKind.Array)
            {
                smartAvailable = true;

                foreach (var attr in tableEl.EnumerateArray())
                {
                    int id = attr.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int parsedId) ? parsedId : -1;
                    string attrName = attr.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? string.Empty) : string.Empty;

                    long? rawValue = null;
                    if (attr.TryGetProperty("raw", out var rawObj) &&
                        rawObj.ValueKind == JsonValueKind.Object &&
                        rawObj.TryGetProperty("value", out var rawValEl) &&
                        rawValEl.TryGetInt64(out long rVal))
                    {
                        rawValue = rVal;
                    }

                    int? currentVal = attr.TryGetProperty("value", out var valEl) && valEl.TryGetInt32(out int cVal) ? cVal : null;

                    // ID 5: Reallocated Sector Count
                    if (id == 5 || attrName.Contains("Reallocated_Sector_Ct", StringComparison.OrdinalIgnoreCase))
                    {
                        if (rawValue.HasValue)
                            reallocatedSectors = rawValue.Value;
                    }

                    // ID 9: Power-On Hours (fallback se não veio em power_on_time)
                    if (powerOnHours is null &&
                        (id == 9 || attrName.Contains("Power_On_Hours", StringComparison.OrdinalIgnoreCase)) &&
                        rawValue.HasValue)
                    {
                        powerOnHours = rawValue.Value;
                    }

                    // ID 194 / 190: Temperatura (fallback)
                    if (temperature is null &&
                        (id == 194 || id == 190 || attrName.Contains("Temperature_Celsius", StringComparison.OrdinalIgnoreCase)) &&
                        rawValue.HasValue)
                    {
                        int tCand = (int)(rawValue.Value & 0xFF);
                        if (tCand is > 0 and < 125)
                            temperature = tCand;
                    }

                    // Atributos comuns de desgaste em SSD SATA (ex.: 231 / 232 / 233)
                    if (healthPercent is null &&
                        (id == 231 || id == 232 || id == 233 ||
                         attrName.Contains("Wear_Leveling", StringComparison.OrdinalIgnoreCase) ||
                         attrName.Contains("Remaining_Life", StringComparison.OrdinalIgnoreCase) ||
                         attrName.Contains("Media_Wearout_Indicator", StringComparison.OrdinalIgnoreCase)) &&
                        currentVal.HasValue)
                    {
                        healthPercent = Math.Clamp(currentVal.Value, 0, 100);
                    }
                }
            }

            // Mensagens do smartctl (ex.: quando bloqueado por ponte USB)
            if (root.TryGetProperty("smartctl", out var scRoot) &&
                scRoot.TryGetProperty("messages", out var msgsEl) &&
                msgsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var msg in msgsEl.EnumerateArray())
                {
                    string? txt = msg.TryGetProperty("string", out var sEl) ? sEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(txt) &&
                        (txt.Contains("Unknown USB bridge", StringComparison.OrdinalIgnoreCase) ||
                         txt.Contains("SPECIFY DEVICE", StringComparison.OrdinalIgnoreCase)))
                    {
                        notes.Add("Controlador USB/SATA pode exigir parâmetro -d ou não expõe SMART completo.");
                        break;
                    }
                }
            }

            DiagnosticStatus status = EvaluateStorageStatus(smartAvailable, smartPassed, healthPercent, reallocatedSectors, temperature);

            if (!smartAvailable && notes.Count == 0)
                notes.Add("Atributos SMART não expostos pelo controlador/dispositivo.");

            return new StorageDriveReport(
                DeviceId: dev.InfoName,
                Model: model,
                InterfaceType: interfaceType,
                SizeBytes: sizeBytes,
                TemperatureCelsius: temperature,
                HealthPercent: healthPercent,
                PowerOnHours: powerOnHours,
                ReallocatedSectors: reallocatedSectors,
                SmartAvailable: smartAvailable,
                Status: status,
                Notes: notes.Count > 0 ? string.Join(" ", notes) : "Leitura SMART concluída."
            );
        }
        catch (Exception ex)
        {
            return new StorageDriveReport(
                DeviceId: dev.InfoName,
                Model: "Erro ao interpretar JSON do smartctl",
                InterfaceType: MapInterfaceType(dev.Protocol, dev.DeviceType, null),
                SizeBytes: TryMatchWmiSize(dev.Name, wmiSizesByIndex),
                TemperatureCelsius: null,
                HealthPercent: null,
                PowerOnHours: null,
                ReallocatedSectors: null,
                SmartAvailable: false,
                Status: DiagnosticStatus.Unknown,
                Notes: $"Falha no parse JSON: {ex.Message}"
            );
        }
    }

    private static DiagnosticStatus EvaluateStorageStatus(
        bool smartAvailable,
        bool smartPassed,
        int? healthPercent,
        long? reallocatedSectors,
        int? temperature)
    {
        if (!smartAvailable)
            return DiagnosticStatus.Unknown;

        if (!smartPassed || (reallocatedSectors is > 0 && healthPercent is <= 20))
            return DiagnosticStatus.Failed;

        if ((reallocatedSectors is > 0) ||
            (healthPercent is < 50) ||
            (temperature is >= 70))
        {
            return DiagnosticStatus.Warning;
        }

        return DiagnosticStatus.Passed;
    }

    private static string MapInterfaceType(string? protocol, string? devType, string? transportType)
    {
        string combined = $"{protocol} {devType} {transportType}".ToUpperInvariant();
        if (combined.Contains("NVME")) return "NVMe";
        if (combined.Contains("USB")) return "USB";
        if (combined.Contains("SATA") || combined.Contains("ATA")) return "SATA";
        return string.IsNullOrWhiteSpace(protocol) ? "Desconhecido" : protocol.ToUpperInvariant();
    }

    private static Dictionary<string, long> GetPhysicalDiskSizesViaWmi()
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2",
                "SELECT Index, Size FROM Win32_DiskDrive");

            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["Index"] != null &&
                    obj["Size"] != null &&
                    long.TryParse(obj["Size"].ToString(), out long size) &&
                    size > 0)
                {
                    map[$"pd{obj["Index"]}"] = size;
                    map[$"/dev/pd{obj["Index"]}"] = size;
                }
            }
        }
        catch
        {
            // Ignora se WMI não retornar
        }
        return map;
    }

    private static long? TryMatchWmiSize(string deviceName, Dictionary<string, long> wmiSizesByIndex)
    {
        if (wmiSizesByIndex.TryGetValue(deviceName, out long exact))
            return exact;

        foreach (var kvp in wmiSizesByIndex)
        {
            if (deviceName.EndsWith(kvp.Key, StringComparison.OrdinalIgnoreCase))
                return kvp.Value;
        }

        return null;
    }

    private string RunSmartctl(string arguments, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _smartctlPath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = psi };
        process.Start();

        // smartctl retorna códigos de saída não-zero quando há avisos/falhas SMART ou flags de bitmask;
        // por isso lemos stdout mesmo quando ExitCode != 0.
        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        process.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();

        return stdOutTask.GetAwaiter().GetResult();
    }

    private static string QuoteArg(string arg) =>
        arg.Contains(' ') ? $"\"{arg}\"" : arg;

    private sealed record ScannedDevice(
        string Name,
        string InfoName,
        string? Protocol,
        string? DeviceType
    );
}