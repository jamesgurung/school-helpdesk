using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;

namespace SchoolHelpdesk.Tests.Infrastructure;

public sealed class BrowserFixture : AppFactory
{
  private IPlaywright playwright;
  private IBrowser browser;
  private X509Certificate2 certificate;
  private string unexpectedBrowserRequest;

  internal void VerifyBrowserRequests() => Assert.Null(Interlocked.Exchange(ref unexpectedBrowserRequest, null));

  public BrowserFixture()
  {
    UseKestrel(options =>
    {
      using var key = RSA.Create(2048);
      var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
      var now = DateTimeOffset.UtcNow;
      using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
      certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
      options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate));
    });
  }

  public async Task<IBrowserContext> CreateContextAsync(string email, params string[] roles)
  {
    // Kestrel does not inherit xUnit's execution context. This collection runs one case at a time.
    BrowserOutput = TestContext.Current.TestOutputHelper;
    StartServer();
    var address = ClientOptions.BaseAddress;
    School.Instance.AppWebsite = address.Host;
    playwright ??= await Playwright.CreateAsync();
    // Keep redirects and non-HTTP traffic offline too. Chromium bypasses the dead proxy for loopback.
    browser ??= await playwright.Chromium.LaunchAsync(new() { Proxy = new() { Server = "http://127.0.0.1:1", Bypass = "127.0.0.1" } });
    var context = await browser.NewContextAsync(new()
    {
      BaseURL = address.AbsoluteUri, IgnoreHTTPSErrors = true, ServiceWorkers = ServiceWorkerPolicy.Block,
      TimezoneId = "Europe/London", Locale = "en-GB"
    });
    try
    {
      context.Close += (_, _) => BrowserOutput = null;
      await context.RouteAsync(url => !address.IsBaseOf(new Uri(url)), async route =>
      {
        Interlocked.CompareExchange(ref unexpectedBrowserRequest, route.Request.Url, null);
        await route.AbortAsync();
      });
      var socketBase = new UriBuilder(address) { Scheme = "wss" }.Uri;
      await context.RouteWebSocketAsync(url => !socketBase.IsBaseOf(new Uri(url)), async socket =>
      {
        Interlocked.CompareExchange(ref unexpectedBrowserRequest, socket.Url, null);
        await socket.CloseAsync();
      });
      await context.RouteAsync("https://fonts.googleapis.com/css2?*", route =>
        route.FulfillAsync(new() { ContentType = "text/css", Body = "" }));
      RegisterStaff(email, roles);
      await SetSessionAsync(context, email, TimeSpan.Zero, roles);
      return context;
    }
    catch
    {
      await context.DisposeAsync();
      throw;
    }
  }

  public async Task SetSessionAsync(IBrowserContext context, string email, TimeSpan age, params string[] roles)
  {
    var cookie = CreateCookie(email, age, roles);
    await context.AddCookiesAsync([new Microsoft.Playwright.Cookie
    {
      Name = cookie.Name, Value = cookie.Value, Url = ClientOptions.BaseAddress.AbsoluteUri,
      Secure = cookie.Secure, HttpOnly = cookie.HttpOnly
    }]);
  }

  public override async ValueTask DisposeAsync()
  {
    try
    {
      if (browser is not null) await browser.DisposeAsync();
    }
    finally
    {
      playwright?.Dispose();
      try { await base.DisposeAsync(); }
      finally { certificate?.Dispose(); }
    }
  }
}
