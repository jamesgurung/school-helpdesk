using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace SchoolHelpdesk;

public static class AuthConfig
{
  internal const string AuthVersion = "1";

  public static void ConfigureAuth(this WebApplicationBuilder builder)
  {
    ArgumentNullException.ThrowIfNull(builder);
    var tenantId = RequiredSetting("MicrosoftTenantId");
    var clientId = RequiredSetting("MicrosoftClientId");
    var clientSecret = RequiredSetting("MicrosoftClientSecret");

    builder.Services
      .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
      .AddCookie(o =>
      {
        o.Cookie.Path = "/";
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.LoginPath = "/login";
        o.LogoutPath = "/logout";
        o.ExpireTimeSpan = TimeSpan.FromDays(60);
        o.SlidingExpiration = false;
        o.ReturnUrlParameter = "path";
        o.Events = new()
        {
          OnRedirectToAccessDenied = context =>
          {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
          },
          OnValidatePrincipal = async context =>
          {
            var school = School.Instance;
            var staff = GetSessionStaff(school, context.Principal);
            if (staff is null)
            {
              context.RejectPrincipal();
              await context.HttpContext.SignOutAsync();
              return;
            }

            context.ReplacePrincipal(CreatePrincipal(school, staff));
            var now = context.Options.TimeProvider.GetUtcNow();
            if (context.Properties.IssuedUtc is { } issued && now - issued < TimeSpan.FromDays(1)) return;

            if (context.Properties.IssuedUtc is null || context.Properties.ExpiresUtc is null)
            {
              context.Properties.IssuedUtc = now;
              context.Properties.ExpiresUtc = now + context.Options.ExpireTimeSpan;
            }
            context.ShouldRenew = true;
          }
        };
      })
      .AddOpenIdConnect("Microsoft", o =>
      {
        o.Authority = $"https://login.microsoftonline.com/{tenantId}/v2.0/";
        o.ClientId = clientId;
        o.ClientSecret = clientSecret;
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.ResponseMode = OpenIdConnectResponseMode.Query;
        o.MapInboundClaims = false;
        o.Scope.Clear();
        o.Scope.Add("openid");
        o.Scope.Add("profile");
        o.Events = new()
        {
          OnTicketReceived = context =>
          {
            var email = context.Principal.FindFirstValue("upn")?.ToLowerInvariant();
            var school = School.Instance;
            if (!string.IsNullOrWhiteSpace(email) && school.StaffByEmail.TryGetValue(email, out var staff))
            {
              context.Principal = CreatePrincipal(school, staff);
            }
            else
            {
              context.Fail("Unauthorised");
              context.Response.Redirect("/denied");
              context.HandleResponse();
            }
            return Task.CompletedTask;
          }
        };
      });

    builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

    string RequiredSetting(string key)
    {
      var value = builder.Configuration[key];
      return string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{key} is not configured.") : value;
    }
  }

  private static Staff GetSessionStaff(School school, ClaimsPrincipal principal)
  {
    if (principal?.FindFirstValue(ClaimTypes.Version) != AuthVersion) return null;
    if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is { } value)
    {
      return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
        ? school.StaffById.GetValueOrDefault(id) : null;
    }
    // A directory without Bromcom IDs can still identify staff by email.
    return principal.Identity?.Name is { } email && school.StaffByEmail.TryGetValue(email, out var staff) && staff.Id is null
      ? staff : null;
  }

  private static ClaimsPrincipal CreatePrincipal(School school, Staff staff)
  {
    var email = staff.Email;
    var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
    if (staff.Id is { } id) identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id.ToString(CultureInfo.InvariantCulture)));
    identity.AddClaim(new Claim(ClaimTypes.Name, email));
    identity.AddClaim(new Claim(ClaimTypes.Version, AuthVersion));

    var isAdmin = school.Admins.Contains(email, StringComparer.OrdinalIgnoreCase);
    var isManager = isAdmin || school.Managers.Contains(email, StringComparer.OrdinalIgnoreCase);
    var isDispatcher = isManager || school.Dispatchers.Contains(email, StringComparer.OrdinalIgnoreCase);

    if (isAdmin) identity.AddClaim(new Claim(ClaimTypes.Role, AuthConstants.Administrator));
    if (isManager) identity.AddClaim(new Claim(ClaimTypes.Role, AuthConstants.Manager));
    if (isDispatcher) identity.AddClaim(new Claim(ClaimTypes.Role, AuthConstants.Dispatcher));

    return new ClaimsPrincipal(identity);
  }

  private static readonly string[] authenticationSchemes = ["Microsoft"];

  public static void MapAuthPaths(this WebApplication app)
  {
    app.MapGet("/login/challenge", [AllowAnonymous] (HttpRequest request, [FromQuery] string path = null) =>
    {
      var redirectUri = RedirectHttpResult.IsLocalUrl(path) ? path : request.PathBase.Add("/tickets/").Value;
      if (redirectUri.StartsWith("~/", StringComparison.Ordinal))
        redirectUri = request.PathBase.Value + redirectUri[1..];
      var authProperties = new AuthenticationProperties { RedirectUri = redirectUri, AllowRefresh = true, IsPersistent = true };
      return Results.Challenge(authProperties, authenticationSchemes);
    });

    app.MapPost("/logout", async (HttpContext context) =>
    {
      await context.SignOutAsync();
      return Results.Redirect("/login");
    }).RequireAuthorization().ValidateAntiforgery();
  }
}

public static class AuthConstants
{
  public const string Administrator = nameof(Administrator);
  public const string Manager = nameof(Manager);
  public const string Dispatcher = nameof(Dispatcher);
}
