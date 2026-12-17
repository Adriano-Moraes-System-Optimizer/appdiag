using BenchDiag.Core.Models;

namespace BenchDiag.Core.Interfaces;

public interface IThermalProbe
{
    public static readonly TimeSpan DefaultQuickStressDuration = TimeSpan.FromSeconds(30);

    Task<ThermalReport> SampleThermalAsync(CancellationToken cancellationToken = default);

    Task<ThermalReport> RunQuickStressAsync(
        TimeSpan? duration = null,
        IProgress<ThermalReport>? progress = null,
        CancellationToken cancellationToken = default);
}