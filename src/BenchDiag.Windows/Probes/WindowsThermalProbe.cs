using System.Diagnostics;
using System.Management;
using BenchDiag.Core.Interfaces;
using BenchDiag.Core.Models;

namespace BenchDiag.Windows.Probes;

public sealed class WindowsThermalProbe : IThermalProbe
{
    public Task<ThermalReport> SampleThermalAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CollectThermalSample(durationSeconds: 0, cancellationToken), cancellationToken);
    }

    public async Task<ThermalReport> RunQuickStressAsync(
        TimeSpan? duration = null,
        IProgress<ThermalReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan effectiveDuration = duration ?? IThermalProbe.DefaultQuickStressDuration;
        if (effectiveDuration <= TimeSpan.Zero)
            effectiveDuration = IThermalProbe.DefaultQuickStressDuration;

        int workerCount = Math.Max(1, Environment.ProcessorCount);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var workers = new List<Task>(workerCount);
        for (int i = 0; i < workerCount; i++)
        {
            workers.Add(Task.Run(() =>
            {
                double acc = 1.0001;
                while (!cts.Token.IsCancellationRequested)
                {
                    for (int k = 0; k < 250_000; k++)
                    {
                        acc = Math.Sqrt(acc * 1.0000001 + 0.000001);
                        if (acc > 1_000_000) acc = 1.0001;
                    }
                }
                GC.KeepAlive(acc);
            }, cts.Token));
        }

        ThermalReport? peakOrLast = null;
        double? peakTemp = null;
        double? maxObservedClock = null;
        double? minStressClock = null;
        bool throttlingDetected = false;

        var stopwatch = Stopwatch.StartNew();
        var sampleInterval = TimeSpan.FromSeconds(2);

        try
        {
            while (stopwatch.Elapsed < effectiveDuration)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int elapsedSec = (int)Math.Floor(stopwatch.Elapsed.TotalSeconds);
                var sample = await Task.Run(
                    () => CollectThermalSample(elapsedSec, cancellationToken),
                    cancellationToken);

                if (sample.CpuTemperatureCelsius.HasValue)
                {
                    peakTemp = peakTemp.HasValue
                        ? Math.Max(peakTemp.Value, sample.CpuTemperatureCelsius.Value)
                        : sample.CpuTemperatureCelsius.Value;
                }

                if (sample.CurrentClockMhz.HasValue)
                {
                    maxObservedClock = maxObservedClock.HasValue
                        ? Math.Max(maxObservedClock.Value, sample.CurrentClockMhz.Value)
                        : sample.CurrentClockMhz.Value;

                    // Ignora a primeira leitura imediata antes do clock estabilizar
                    if (elapsedSec >= 2)
                    {
                        minStressClock = minStressClock.HasValue
                            ? Math.Min(minStressClock.Value, sample.CurrentClockMhz.Value)
                            : sample.CurrentClockMhz.Value;
                    }
                }

                // Critério prático de throttling:
                // 1) Queda >= 20% em relação ao pico observado sob carga, ou
                // 2) Temperatura >= 92 °C com clock abaixo de 85% do máximo observado
                if (maxObservedClock.HasValue && sample.CurrentClockMhz.HasValue && maxObservedClock.Value > 0)
                {
                    double ratio = sample.CurrentClockMhz.Value / maxObservedClock.Value;
                    if (elapsedSec >= 4 && ratio < 0.80)
                        throttlingDetected = true;

                    if (sample.CpuTemperatureCelsius is >= 92.0 && ratio < 0.85)
                        throttlingDetected = true;
                }

                if (sample.CpuTemperatureCelsius is >= 95.0)
                    throttlingDetected = true;

                peakOrLast = sample;
                progress?.Report(sample);

                var remaining = effectiveDuration - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    break;

                var delay = remaining < sampleInterval ? remaining : sampleInterval;
                await Task.Delay(delay, cancellationToken);
            }
        }
        finally
        {
            cts.Cancel();
            try
            {
                await Task.WhenAll(workers);
            }
            catch (OperationCanceledException)
            {
                // Ignora cancelamento esperado das threads de carga
            }
        }

        int totalSeconds = (int)Math.Round(stopwatch.Elapsed.TotalSeconds);
        double? finalTemp = peakTemp ?? peakOrLast?.CpuTemperatureCelsius;
        double? finalClock = peakOrLast?.CurrentClockMhz;
        double? baseOrMaxClock = peakOrLast?.BaseOrMaxClockMhz;

        var notes = new List<string>();
        if (peakTemp.HasValue)
            notes.Add($"Pico de temperatura: {peakTemp.Value:0.#}°C.");
        else
            notes.Add("Temperatura via ACPI não exposta pela placa-mãe/BIOS.");

        if (maxObservedClock.HasValue && minStressClock.HasValue)
            notes.Add($"Clock sob carga: {minStressClock.Value:0}–{maxObservedClock.Value:0} MHz.");

        if (throttlingDetected)
            notes.Add("Possível thermal throttling detectado durante o estresse (queda de clock/alta temperatura).");

        DiagnosticStatus status = EvaluateThermalStatus(finalTemp, throttlingDetected);

        return new ThermalReport(
            CpuTemperatureCelsius: finalTemp,
            CurrentClockMhz: finalClock,
            BaseOrMaxClockMhz: baseOrMaxClock,
            IsThermalThrottling: throttlingDetected,
            DurationSeconds: totalSeconds,
            Status: status,
            Notes: string.Join(" ", notes)
        );
    }

    private static ThermalReport CollectThermalSample(int durationSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        double? currentClock = null;
        double? maxClock = null;
        double? temperatureC = null;
        var notes = new List<string>();

        // 1. Clocks da CPU via Win32_Processor
        try
        {
            using var cpuSearcher = new ManagementObjectSearcher(
                @"root\cimv2",
                "SELECT CurrentClockSpeed, MaxClockSpeed FROM Win32_Processor");

            foreach (ManagementObject rawObj in cpuSearcher.Get())
            {
                using var obj = rawObj;

                if (obj["CurrentClockSpeed"] != null &&
                    double.TryParse(obj["CurrentClockSpeed"].ToString(), out double cur) &&
                    cur > 0)
                {
                    currentClock = cur;
                }

                if (obj["MaxClockSpeed"] != null &&
                    double.TryParse(obj["MaxClockSpeed"].ToString(), out double max) &&
                    max > 0)
                {
                    maxClock = max;
                }

                break; // CPU principal
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Falha ao ler clock da CPU: {ex.Message}");
        }

        // 2. Temperatura via MSAcpi_ThermalZoneTemperature (root\wmi)
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var tempSearcher = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");

            double? highestZoneC = null;
            foreach (ManagementObject rawObj in tempSearcher.Get())
            {
                using var obj = rawObj;

                if (obj["CurrentTemperature"] != null &&
                    double.TryParse(obj["CurrentTemperature"].ToString(), out double tenthsKelvin) &&
                    tenthsKelvin > 0)
                {
                    // Valor vem em décimos de Kelvin (K * 10)
                    double celsius = Math.Round((tenthsKelvin / 10.0) - 273.15, 1);
                    if (celsius is > 0 and < 130)
                    {
                        highestZoneC = highestZoneC.HasValue
                            ? Math.Max(highestZoneC.Value, celsius)
                            : celsius;
                    }
                }
            }

            temperatureC = highestZoneC;
        }
        catch
        {
            // Em muitos notebooks o MSAcpi_ThermalZoneTemperature não é exposto ou exige privilégios/EC
        }

        if (!temperatureC.HasValue && notes.Count == 0)
            notes.Add("Sensor térmico ACPI indisponível neste equipamento; monitorando frequência da CPU.");

        bool throttling = temperatureC is >= 95.0;
        DiagnosticStatus status = EvaluateThermalStatus(temperatureC, throttling);

        return new ThermalReport(
            CpuTemperatureCelsius: temperatureC,
            CurrentClockMhz: currentClock,
            BaseOrMaxClockMhz: maxClock,
            IsThermalThrottling: throttling,
            DurationSeconds: durationSeconds,
            Status: status,
            Notes: notes.Count > 0 ? string.Join(" ", notes) : "Amostra térmica coletada."
        );
    }

    private static DiagnosticStatus EvaluateThermalStatus(double? tempC, bool throttling)
    {
        if (throttling || tempC is >= 95.0)
            return DiagnosticStatus.Failed;

        if (tempC is >= 85.0)
            return DiagnosticStatus.Warning;

        if (!tempC.HasValue)
            return DiagnosticStatus.Unknown;

        return DiagnosticStatus.Passed;
    }
}