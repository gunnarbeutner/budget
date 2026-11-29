using OpenBudget.Auth;
using OpenBudget.Assist;

namespace OpenBudget.Connectors.Receipts;

public static class ReceiptsRegistration
{
    /// <summary>
    /// Receipts: the store (with the optional AI for item categories), the mailbox reader as a background service and
    /// the owner's receipt service, reading mail over JMAP (<see cref="JmapOptions"/>). Needs the Assist client (<c>AddAssist</c>).
    /// </summary>
    public static IServiceCollection AddReceipts(this IServiceCollection services)
    {
        services.AddSingleton<IReceiptItemClassifier, ReceiptItemAiClassifier>();
        services.AddSingleton(sp => new ReceiptStore(sp.GetRequiredService<IReceiptItemClassifier>()));
        services.AddSingleton(sp => new MailReceiptOptions
        {
            UnreadableDirectory = Path.Combine(OpenBudgetPaths.DataDir(sp.GetRequiredService<IHostEnvironment>().ContentRootPath), "receipts-unreadable"),
        });
        // No automatic redirects: the session is followed by hand, only on the configured host (credentials go nowhere else).
        services.AddHttpClient(JmapOptions.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton(sp => JmapOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IMailbox, JmapMailbox>();
        services.AddSingleton<MailReceiptSync>();
        services.AddHostedService(sp => sp.GetRequiredService<MailReceiptSync>());
        services.AddScoped<ReceiptService>();
        return services;
    }
}
