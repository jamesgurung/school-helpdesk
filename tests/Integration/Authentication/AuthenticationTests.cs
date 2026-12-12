using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Authentication;

[Trait("Category", "Integration"), Trait("Feature", "Authentication")]
[Collection("School state")]
public class AuthenticationTests(AppFactory factory)
{
  private readonly TestStorage storage = new();

  [Theory]
  [InlineData("MicrosoftTenantId", null)]
  [InlineData("MicrosoftClientId", "")]
  [InlineData("MicrosoftClientSecret", "  ")]
  public void ConfigureAuth_MissingRequiredSetting_IdentifiesKeyAtStartup(string key, string value)
  {
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
    builder.Configuration["MicrosoftTenantId"] = "test-tenant";
    builder.Configuration["MicrosoftClientId"] = "test-client";
    builder.Configuration["MicrosoftClientSecret"] = "test-only";
    builder.Configuration[key] = value;

    var error = Assert.Throws<InvalidOperationException>(builder.ConfigureAuth);

    Assert.Equal($"{key} is not configured.", error.Message);
  }

  [Theory]
  [InlineData("/login", "Sign in with Microsoft")]
  [InlineData("/denied", "You do not have access to this service.")]
  public async Task GetLandingPage_AnonymousVisitor_RendersPage(string path, string expected)
  {
    using var client = factory.CreateClient();
    Assert.Contains(expected, await client.GetStringAsync(path, TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task GetTickets_AnonymousVisitor_RedirectsToLoginWithReturnPath()
  {
    using var client = factory.CreateClient();
    var response = await client.GetAsync("/tickets/", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("/login", response.Headers.Location.AbsolutePath);
    Assert.Equal("/tickets/", QueryHelpers.ParseQuery(response.Headers.Location.Query)["path"].ToString());
  }

  [Theory]
  [InlineData("/login/challenge", "/tickets/")]
  [InlineData("/login/challenge?path=%2Ftickets%2F12", "/tickets/12")]
  [InlineData("/login/challenge?path=~%2Fstats", "/stats")]
  [InlineData("/login/challenge?path=https%3A%2F%2Fother.example.test", "/tickets/")]
  [InlineData("/login/challenge?path=%2F%2Fother.example.test", "/tickets/")]
  [InlineData("/login/challenge?path=%2F%5Cother.example.test", "/tickets/")]
  [InlineData("/login/challenge?path=%252F%252Fother.example.test", "/tickets/")]
  public async Task Challenge_AnonymousVisitor_RequestsMicrosoftSignInWithReturnPath(string path, string returnPath)
  {
    using var client = factory.CreateClient();
    var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("https://identity.example.invalid/authorize", response.Headers.Location.GetLeftPart(UriPartial.Path));
    var query = QueryHelpers.ParseQuery(response.Headers.Location.Query);
    Assert.Equal("code", query["response_type"].ToString());
    var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("Microsoft");
    var properties = options.StateDataFormat.Unprotect(query["state"].ToString());
    Assert.Equal(returnPath, properties.RedirectUri);
    Assert.True(properties.IsPersistent);
  }

  [Fact]
  public async Task Login_EncodedPathAndQuery_PreservesDestinationThroughMicrosoftChallenge()
  {
    const string destination = "/tickets/a%2Fb?term=a+b%26c&next=%2Fstats&term=%2B";
    using var client = factory.CreateClient();
    var login = await client.GetStringAsync(QueryHelpers.AddQueryString("/login", "path", destination), TestContext.Current.CancellationToken);
    var challenge = QueryHelpers.AddQueryString("/login/challenge", "path", destination);
    Assert.Contains($"href=\"{WebUtility.HtmlEncode(challenge)}\"", login);

    using var response = await client.GetAsync(challenge, TestContext.Current.CancellationToken);

    var query = QueryHelpers.ParseQuery(response.Headers.Location.Query);
    var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("Microsoft");
    Assert.Equal(destination, options.StateDataFormat.Unprotect(query["state"]).RedirectUri);
  }

  [Theory]
  [InlineData("STAFF@EXAMPLE.TEST", true)]
  [InlineData("unknown@example.test", false)]
  [InlineData(null, false)]
  public async Task ReceiveMicrosoftTicket_SignInClaim_AdmitsOnlyKnownStaff(string upn, bool admitted)
  {
    const string email = "staff@example.test";
    School.Instance.StaffByEmail[email] = new Staff { Id = 42, Email = email };
    var identity = new ClaimsIdentity("Microsoft");
    if (upn is not null)
      identity.AddClaim(new Claim("upn", upn));
    var scheme = await factory.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync("Microsoft");
    var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("Microsoft");
    var http = new DefaultHttpContext { RequestServices = factory.Services };
    var context = new TicketReceivedContext(http, scheme, options, new AuthenticationTicket(new ClaimsPrincipal(identity), scheme.Name));
    await options.Events.TicketReceived(context);
    if (admitted)
    {
      Assert.Null(context.Result);
      Assert.Equal(email, context.Principal.Identity.Name);
      Assert.Equal("42", context.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
      Assert.Equal(AuthConfig.AuthVersion, context.Principal.FindFirstValue(ClaimTypes.Version));
      Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, context.Principal.Identity.AuthenticationType);
    }
    else
    {
      Assert.True(context.Result.Handled);
      Assert.Equal(StatusCodes.Status302Found, http.Response.StatusCode);
      Assert.Equal("/denied", http.Response.Headers.Location.ToString());
    }
  }

  [Fact]
  public async Task RenewSession_StaffEmailReassigned_FollowsOriginalStaffIdAndCurrentRoles()
  {
    const string email = "staff@example.test";
    const string renamed = "renamed@example.test";
    School.Instance.StaffByEmail[email] = new Staff { Id = 42, Email = email };
    using var client = factory.WithCookie(email, TimeSpan.FromDays(1), [AuthConstants.Administrator]);
    School.Instance.Admins = [email];
    storage.SetBlob("config", "staff.csv", $"Id,Email,Title,FirstName,LastName\n43,{email},Ms,New,Owner\n42,{renamed},Mr,Old,Owner\n");
    await BlobService.LoadConfigAsync();

    using var response = await client.GetAsync("/api/tickets", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
      .Get(CookieAuthenticationDefaults.AuthenticationScheme);
    var cookie = SetCookieHeaderValue.Parse(Assert.Single(response.Headers.GetValues("Set-Cookie")));
    var principal = options.TicketDataFormat.Unprotect(cookie.Value.ToString()).Principal;
    Assert.Equal("42", principal.FindFirstValue(ClaimTypes.NameIdentifier));
    Assert.Equal(renamed, principal.Identity.Name);
    Assert.False(principal.IsInRole(AuthConstants.Administrator));
  }

  [Theory]
  [InlineData(42, 43)]
  [InlineData(42, null)]
  [InlineData(null, 43)]
  public async Task CallApi_StaffIdChangedAtSameEmail_RejectsFreshSession(int? previousId, int? currentId)
  {
    const string email = "staff@example.test";
    School.Instance.StaffByEmail[email] = new Staff { Id = previousId, Email = email };
    using var client = factory.WithCookie(email, TimeSpan.Zero, []);
    storage.SetBlob("config", "staff.csv", $"Id,Email,Title,FirstName,LastName\n{currentId},{email},Ms,New,Owner\n");
    await BlobService.LoadConfigAsync();

    using var response = await client.GetAsync("/api/tickets", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task Logout_AuthenticatedVisitor_EndsSessionAndRedirectsToLogin()
  {
    using var client = await factory.SignedInWithTokenAsync("staff@example.test");
    using var response = await client.PostAsync("/logout", null, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("/login", response.Headers.Location.OriginalString);
    using var next = await client.GetAsync("/tickets/", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
    Assert.Equal("/login", next.Headers.Location.AbsolutePath);
  }

  [Theory]
  [InlineData("GET", null, HttpStatusCode.MethodNotAllowed)]
  [InlineData("POST", null, HttpStatusCode.BadRequest)]
  [InlineData("POST", "invalid", HttpStatusCode.BadRequest)]
  public async Task Logout_InvalidMethodOrToken_PreservesSession(string method, string token, HttpStatusCode expected)
  {
    using var client = factory.SignedIn("staff@example.test");
    using var request = new HttpRequestMessage(new HttpMethod(method), "/logout");
    if (token is not null) request.Headers.Add("X-XSRF-TOKEN", token);

    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    using var next = await client.GetAsync("/api/tickets", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.OK, next.StatusCode);
  }

  [Theory]
  [InlineData("GET", "/api/tickets")]
  [InlineData("GET", "/api/refresh")]
  [InlineData("POST", "/api/tickets")]
  public async Task CallApi_AnonymousVisitor_ReturnsUnauthorized(string method, string path)
  {
    using var client = factory.CreateClient();
    using var request = new HttpRequestMessage(new HttpMethod(method), path);
    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Theory]
  [InlineData("Administrator", "Administrator,Dispatcher,Manager")]
  [InlineData("Manager", "Dispatcher,Manager")]
  [InlineData("Dispatcher", "Dispatcher")]
  [InlineData("Staff", "")]
  public async Task RenewSession_KnownStaff_RefreshesCookieWithCurrentRoles(string role, string expectedRoles)
  {
    const string email = "staff@example.test";
    School.Instance.StaffByEmail[email] = new Staff { Email = email, Name = "Test Staff" };
    School.Instance.Admins = role == AuthConstants.Administrator ? [email.ToUpperInvariant()] : [];
    School.Instance.Managers = role == AuthConstants.Manager ? [email] : [];
    School.Instance.Dispatchers = role == AuthConstants.Dispatcher ? [email] : [];
    using var client = factory.WithCookie(email, TimeSpan.FromDays(1), ["RemovedRole"]);
    using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("/tickets/", response.Headers.Location.OriginalString);
    var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
      .Get(CookieAuthenticationDefaults.AuthenticationScheme);
    var cookie = Assert.Single(SetCookieHeaderValue.ParseList([.. response.Headers.GetValues("Set-Cookie")]),
      c => c.Name.ToString() == options.Cookie.Name);
    var ticket = options.TicketDataFormat.Unprotect(cookie.Value.ToString());
    Assert.Equal(AppFactory.Now, ticket.Properties.IssuedUtc);
    Assert.Equal(AppFactory.Now.AddDays(60), ticket.Properties.ExpiresUtc);
    var principal = ticket.Principal;
    Assert.Equal(email, principal.Identity.Name);
    Assert.Equal(AuthConfig.AuthVersion, principal.FindFirstValue(ClaimTypes.Version));
    Assert.Equal(expectedRoles, string.Join(",", principal.FindAll(ClaimTypes.Role).Select(c => c.Value).Order(StringComparer.Ordinal)));
  }

  [Theory]
  [InlineData(true, HttpStatusCode.OK)]
  [InlineData(false, HttpStatusCode.Forbidden)]
  public async Task CallApi_ChangedAdministratorAccess_AppliesCurrentRolesWithoutRenewing(bool isAdmin, HttpStatusCode expected)
  {
    const string email = "staff@example.test";
    School.Instance.StaffByEmail[email] = new Staff { Email = email };
    School.Instance.Admins = isAdmin ? [email] : [];
    using var client = factory.WithCookie(email, TimeSpan.FromSeconds(86399), isAdmin ? [] : [AuthConstants.Administrator]);

    using var response = await client.GetAsync("/api/recalculatestats", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    Assert.False(response.Headers.Contains("Set-Cookie"));
  }

  [Fact]
  public async Task RenewSession_MissingIssueTime_RepairsCookieOnce()
  {
    const string email = "staff@example.test";
    School.Instance.StaffByEmail[email] = new Staff { Email = email };
    using var client = factory.WithCookie(email, null, []);

    using var response = await client.GetAsync("/api/tickets", TestContext.Current.CancellationToken);
    using var next = await client.GetAsync("/api/tickets", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.True(response.Headers.Contains("Set-Cookie"));
    Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    Assert.False(next.Headers.Contains("Set-Cookie"));
  }

  [Theory]
  [InlineData("staff@example.test", null)]
  [InlineData("staff@example.test", "0")]
  [InlineData(null, AuthConfig.AuthVersion)]
  [InlineData("removed@example.test", AuthConfig.AuthVersion)]
  public async Task CallApi_InvalidFreshCookie_RejectsAndClearsSession(string email, string version)
  {
    const string known = "staff@example.test";
    School.Instance.StaffByEmail[known] = new Staff { Email = known };
    using var client = factory.WithCookie(email, TimeSpan.Zero, [AuthConstants.Administrator], version);

    using var response = await client.GetAsync("/api/tickets", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    var deleted = SetCookieHeaderValue.Parse(Assert.Single(response.Headers.GetValues("Set-Cookie")));
    Assert.Equal(".AspNetCore.Cookies", deleted.Name.ToString());
    Assert.Empty(deleted.Value.ToString());
  }
}
