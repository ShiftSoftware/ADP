using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

public static class HawtaHostServiceCollectionExtensions
{
    /// <summary>
    /// Runs a Hawta loop in this app. It does nothing until <c>Enabled</c> is true in the host's section. An app may add
    /// several hosts, each with its own names.
    /// </summary>
    public static IServiceCollection AddHawtaHost<TEstate>(this IServiceCollection services, HawtaHostOptions options)
        where TEstate : class, IHawtaEstate
    {
        foreach (var other in services.Select(service => service.IsKeyedService ? null : service.ImplementationInstance).OfType<HawtaHostOptions>())
        {
            if (Same(other.Section, options.Section) || Same(other.CleanupSection, options.CleanupSection)
                || Same(other.DefaultSnapshotName, options.DefaultSnapshotName) || Same(other.DefaultWriteDatabaseFile, options.DefaultWriteDatabaseFile))
                throw new InvalidOperationException(
                    $"Two Hawta hosts ('{other.Section}' and '{options.Section}') share a settings section, a cleanup section, a " +
                    "snapshot name or a write database file. Each host needs its own.");
        }

        services.AddSingleton(options);
        services.TryAddSingleton<HawtaPlacesInUse>();
        var status = new HawtaHostStatus(options.Section);
        services.AddSingleton(status);
        // Not AddHostedService: it adds one service type only once, so a second host would be left out without an error.
        services.AddSingleton<IHostedService>(provider => new HawtaHostService(
            provider.GetRequiredService<IConfiguration>(),
            options,
            provider,
            provider.GetRequiredService<IHostApplicationLifetime>(),
            provider.GetRequiredService<HawtaPlacesInUse>(),
            status,
            Logger(provider),
            () => ActivatorUtilities.CreateInstance<TEstate>(provider)));
        return services;

        ILogger Logger(IServiceProvider provider)
        {
            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TEstate).FullName!);
            return options.DescribeException is { } describe ? new DescribingLogger(logger, describe) : logger;
        }

        static bool Same(string one, string other) => one.Equals(other, StringComparison.OrdinalIgnoreCase);
    }
}
