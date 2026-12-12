using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using SchoolHelpdesk.Tests.Infrastructure;

[assembly: AssemblyFixture(typeof(AppFactory))]

namespace SchoolHelpdesk.Tests.Infrastructure;

public partial class AppFactory : WebApplicationFactory<TicketEntity>
{
  private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
  public static readonly DateTimeOffset Now = TicketScenario.Opened.AddHours(1);
  private readonly SessionClock clock = new();
  internal ITestOutputHelper BrowserOutput { get; set; }

  public AppFactory()
  {
    ClientOptions.BaseAddress = new Uri("https://school.example.test");
    ClientOptions.AllowAutoRedirect = false;
  }

  protected override IHost CreateHost(IHostBuilder builder)
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (root is not null && !File.Exists(Path.Combine(root.FullName, "SchoolHelpdesk.slnx")))
      root = root.Parent;
    if (root is null) throw new DirectoryNotFoundException("The HTTP suite requires the SchoolHelpdesk checkout.");
    builder.UseEnvironment("Testing").UseContentRoot(Path.Combine(root.FullName, "tests", "Infrastructure"));
    builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string>
    {
      [WebHostDefaults.WebRootKey] = Path.Combine(root.FullName, "src", "wwwroot")
    }));
    return base.CreateHost(builder);
  }

  protected override void ConfigureWebApplicationBuilder(IHostApplicationBuilder builder)
  {
    builder.Configuration.Sources.Clear();
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
    {
      ["TEST_CONTENTROOT_SCHOOLHELPDESK"] = builder.Environment.ContentRootPath,
      ["DataProtectionBlobUri"] = "https://schooltest.blob.core.windows.net/config/keys.xml?sv=2023-11-03&sr=b&sp=rw&sig=test",
      ["StorageAccountName"] = "schooltest",
      ["MicrosoftClientId"] = "test-client",
      ["MicrosoftClientSecret"] = "test-only",
      ["MicrosoftTenantId"] = "test-tenant",
      ["webOptimizer:enableDiskCache"] = "false"
    });
  }

  protected override void ConfigureWebHost(IWebHostBuilder builder)
  {
    builder.ConfigureTestServices(services =>
    {
      services.AddLogging(logging => TestOutputLoggerProvider.Configure(logging, () => BrowserOutput));
      services.Configure<TestServerOptions>(options => options.PreserveExecutionContext = true);
      foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService) &&
        (d.ImplementationType == typeof(SchoolStartup) || d.ImplementationType == typeof(ReminderService))).ToArray())
      {
        services.Remove(descriptor);
      }

      services.AddSingleton<TimeProvider>(clock);
      services.AddDataProtection().UseEphemeralDataProtectionProvider();
      services.PostConfigure<KeyManagementOptions>(options => options.XmlRepository = new TestKeyRepository());
      services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new OfflineHandler()));
      services.Configure<OpenIdConnectOptions>("Microsoft", o =>
      {
        o.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://identity.example.invalid/authorize" };
        o.BackchannelHttpHandler = new OfflineHandler();
      });
      services.Configure<CookieAuthenticationOptions>(Scheme, o => o.TimeProvider = clock);
    });
  }

  protected static void RegisterStaff(string email, string[] roles)
  {
    var school = School.Instance;
    school.StaffByEmail.TryAdd(email, new Staff { Email = email, Name = "Test Staff" });
    if (roles.Contains(AuthConstants.Administrator)) school.Admins.Add(email);
    if (roles.Contains(AuthConstants.Manager)) school.Managers.Add(email);
    if (roles.Contains(AuthConstants.Dispatcher)) school.Dispatchers.Add(email);
  }

  public HttpClient SignedIn(string email, params string[] roles)
  {
    RegisterStaff(email, roles);
    return WithCookie(email, TimeSpan.Zero, roles);
  }

  public HttpClient WithCookie(string email, TimeSpan? age, string[] roles, string version = AuthConfig.AuthVersion)
  {
    var cookies = new CookieContainer();
    cookies.Add(ClientOptions.BaseAddress, CreateCookie(email, age, roles, version));
    return CreateDefaultClient(ClientOptions.BaseAddress, new CookieContainerHandler(cookies));
  }

  protected Cookie CreateCookie(string email, TimeSpan? age, string[] roles, string version = AuthConfig.AuthVersion)
  {
    var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Scheme);
    var identity = new ClaimsIdentity(Scheme);
    if (email is not null)
    {
      identity.AddClaim(new Claim(ClaimTypes.Name, email));
      if (School.Instance.StaffByEmail.GetValueOrDefault(email)?.Id is { } id)
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id.ToString(CultureInfo.InvariantCulture)));
    }
    if (version is not null) identity.AddClaim(new Claim(ClaimTypes.Version, version));
    identity.AddClaims(roles.Select(role => new Claim(ClaimTypes.Role, role)));
    var issued = clock.GetUtcNow() - age;
    var properties = new AuthenticationProperties { IssuedUtc = issued, ExpiresUtc = issued + options.ExpireTimeSpan };
    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme);
    return new Cookie(options.Cookie.Name, options.TicketDataFormat.Protect(ticket), "/") { Secure = true, HttpOnly = true };
  }

  public static async Task AddAntiforgeryAsync(HttpClient client)
  {
    var page = await client.GetStringAsync("/tickets/", TestContext.Current.CancellationToken);
    var match = AntiforgeryTokenRegex.Match(page);
    Assert.True(match.Success, "The tickets page must issue an antiforgery token.");
    client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", match.Groups[1].Value);
  }

  public async Task<HttpClient> SignedInWithTokenAsync(string email, params string[] roles)
  {
    var client = SignedIn(email, roles);
    try
    {
      await AddAntiforgeryAsync(client);
      return client;
    }
    catch
    {
      client.Dispose();
      throw;
    }
  }

  private sealed class TestKeyRepository : IXmlRepository
  {
    private readonly ConcurrentBag<XElement> keys = [];
    public IReadOnlyCollection<XElement> GetAllElements() => [.. keys];
    public void StoreElement(XElement element, string friendlyName) => keys.Add(element);
  }

  private sealed class SessionClock : TimeProvider
  {
    public override DateTimeOffset GetUtcNow() => Now;
  }

  [GeneratedRegex("""const antiforgeryToken = "([^"]+)";""")]
  private static partial Regex AntiforgeryTokenRegex { get; }
}
