using System.Net;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Routing;

[Trait("Category", "Integration"), Trait("Feature", "Routing")]
[Collection("School state")]
public class RouteTests
{
  private readonly AppFactory factory;

  public RouteTests(AppFactory factory)
  {
    this.factory = factory;
    _ = new TicketScenario();
  }

  [Fact]
  public async Task GetRoot_AlwaysOnProbe_WarmsStorageWithoutRedirectingToLogin()
  {
    using var client = factory.CreateClient();
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AlwaysOn");

    using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task GetLogin_AlternateHost_RedirectsToTheCanonicalHost()
  {
    using var client = factory.CreateClient();
    using var response = await client.GetAsync("https://alternate.example.test/login?path=tickets", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
    Assert.Equal("https://school.example.test/login?path=tickets", response.Headers.Location.AbsoluteUri);
  }

  [Theory]
  [InlineData("/img/favicon-96x96.png")]
  [InlineData("/img/apple-touch-icon.png")]
  public async Task GetLogin_AnonymousVisitor_LinksToAvailablePngIcon(string path)
  {
    using var client = factory.CreateClient();
    var cancellationToken = TestContext.Current.CancellationToken;

    var html = await client.GetStringAsync("/login", cancellationToken);
    Assert.Contains($"href=\"{path}\"", html);
    using var response = await client.GetAsync(path, cancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("image/png", response.Content.Headers.ContentType.MediaType);
  }

  [Theory]
  [InlineData("/", "/tickets/")]
  [InlineData("/tickets/12", "/tickets/#12")]
  public async Task OpenTicketLink_AuthenticatedVisitor_RedirectsToTicketList(string path, string target)
  {
    using var client = factory.SignedIn("staff@example.test");
    var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal(target, response.Headers.Location.OriginalString);
  }

  [Fact]
  public async Task OpenTicketLink_NonIntegerId_ReturnsNotFound()
  {
    using var client = factory.SignedIn("staff@example.test");
    Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/tickets/abc", TestContext.Current.CancellationToken)).StatusCode);
  }

  [Theory]
  [InlineData("/backup")]
  [InlineData("/api/refresh")]
  [InlineData("/api/recalculatestats")]
  [InlineData("/stats")]
  [InlineData("/block/example.test")]
  public async Task GetPrivilegedResource_OrdinaryStaff_ReceivesForbidden(string path)
  {
    using var client = factory.SignedIn("staff@example.test");
    Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, TestContext.Current.CancellationToken)).StatusCode);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("incorrect")]
  public async Task ChangeTitle_InvalidAntiforgeryHeader_RejectsRequest(string token)
  {
    using var client = factory.SignedIn(TicketScenario.Owner, AuthConstants.Manager);
    if (token is not null)
    {
      await AppFactory.AddAntiforgeryAsync(client);
      client.DefaultRequestHeaders.Remove("X-XSRF-TOKEN");
      client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", token);
    }
    var cancellationToken = TestContext.Current.CancellationToken;
    var response = await client.PutAsJsonAsync("/api/tickets/1/title", new ChangeTitlePayload { NewTitle = "Changed" }, cancellationToken);
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Antiforgery token validation failed.", await response.Content.ReadFromJsonAsync<string>(cancellationToken));
  }
}
