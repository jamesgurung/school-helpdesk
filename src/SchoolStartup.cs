namespace SchoolHelpdesk;

public sealed class SchoolStartup(IConfiguration configuration) : IHostedService
{
  public Task StartAsync(CancellationToken cancellationToken) => InitializeAsync(ConfigureServices);

  internal async Task InitializeAsync(Action configureServices)
  {
    var forwardingProvider = configuration["ForwardingProvider"];
    if (!string.Equals(forwardingProvider, "Microsoft", StringComparison.OrdinalIgnoreCase) && !string.Equals(forwardingProvider, "Google", StringComparison.OrdinalIgnoreCase))
    {
      throw new InvalidOperationException("Forwarding provider must be Microsoft or Google.");
    }

    School.Instance = new()
    {
      Admins = configuration["Admins"]?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [],
      AppWebsite = configuration["AppWebsite"],
      DebugEmail = configuration["DebugEmail"],
      Dispatchers = configuration["Dispatchers"]?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [],
      ForwardingProvider = forwardingProvider,
      HelpdeskEmail = configuration["HelpdeskEmail"],
      Managers = configuration["Managers"]?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [],
      NotifyFirstManager = configuration.GetValue<bool>("NotifyFirstManager"),
      SchoolName = configuration["SchoolName"],
      SyncApiKey = configuration["SyncApiKey"]
    };
    configureServices();
    await BlobService.LoadConfigAsync();
    await TableService.HydrateCacheAsync();
  }

  private void ConfigureServices()
  {
    var storageAccountName = configuration["StorageAccountName"];
    var storageAccountKey = configuration["StorageAccountKey"];
    var connectionString = $"DefaultEndpointsProtocol=https;AccountName={storageAccountName};AccountKey={storageAccountKey};EndpointSuffix=core.windows.net";
    BlobService.Configure(connectionString, storageAccountName, storageAccountKey);
    BackupService.Configure(connectionString);
    QueueService.Configure(connectionString);
    TableService.Configure(connectionString);
    EmailService.Configure(configuration["PostmarkServerToken"], configuration["PostmarkInboundAuthKey"], School.Instance.DebugEmail);
    AIService.Configure(configuration["AIFoundryEndpoint"], configuration["AIFoundryDeployment"], configuration["AIFoundryApiKey"]);
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
