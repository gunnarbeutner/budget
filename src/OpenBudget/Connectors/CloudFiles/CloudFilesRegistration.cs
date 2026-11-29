using OpenBudget.Auth;
namespace OpenBudget.Connectors.CloudFiles;

public static class CloudFilesRegistration
{
    /// <summary>The settings page that hosts the linked-files section.</summary>
    public const string SettingsPath = "/portfolio-performance";

    /// <summary>Registers the Seafile client, the linked-file service and reader, change detection and the PortfolioPerformance consumer.</summary>
    public static IServiceCollection AddCloudFiles(this IServiceCollection services, string contentRoot)
    {
        services.AddHttpClient(SeafileOptions.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(2));
        services.AddSingleton(sp => SeafileOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<ISeafileApi, SeafileApi>();
        services.AddSingleton<CloudFileService>();
        services.AddSingleton<ICloudFileReader>(sp => sp.GetRequiredService<CloudFileService>());
        services.AddSingleton(new CloudFileStaging(Path.Combine(OpenBudgetPaths.DataDir(contentRoot), "uploads")));
        services.AddSingleton<ICloudFileConsumer, PortfolioPerformanceCloudFileConsumer>();
        services.AddSingleton<CloudFileSyncCoordinator>();
        return services;
    }
}
