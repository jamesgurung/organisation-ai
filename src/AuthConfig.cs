using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace OrgAI;

public static class AuthConfig
{
  internal const string AuthVersion = "1";
  private static readonly string[] _authenticationSchemes = ["Microsoft"];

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
        o.LoginPath = "/auth/login";
        o.LogoutPath = "/auth/logout";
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
            if (context.Principal?.FindFirstValue(ClaimTypes.Version) != AuthVersion || !UserExists(context.Principal.Identity?.Name))
            {
              context.RejectPrincipal();
              await context.HttpContext.SignOutAsync();
              return;
            }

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
            if (UserExists(email))
            {
              var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
              identity.AddClaim(new Claim(ClaimTypes.Name, email));
              identity.AddClaim(new Claim(ClaimTypes.Version, AuthVersion));
              context.Principal = new ClaimsPrincipal(identity);
            }
            else
            {
              context.Fail("Unauthorised");
              context.Response.Redirect("/auth/denied");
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

  private static bool UserExists(string email) => !string.IsNullOrWhiteSpace(email) && TableService.IsValidRowKey(email) &&
    UserGroup.Current.TryGetUserGroup(email, out _, out _);

  public static void MapAuthPaths(this WebApplication app)
  {
    app.MapGet("/auth/login/challenge", [AllowAnonymous] (HttpRequest request, [FromQuery] string path = null) =>
    {
      var redirectUri = RedirectHttpResult.IsLocalUrl(path) ? path : request.PathBase.Add("/").Value;
      if (redirectUri.StartsWith("~/", StringComparison.Ordinal))
        redirectUri = request.PathBase.Value + redirectUri[1..];
      var authProperties = new AuthenticationProperties { RedirectUri = redirectUri, AllowRefresh = true, IsPersistent = true };
      return Results.Challenge(authProperties, _authenticationSchemes);
    });

    app.MapPost("/auth/logout", async (HttpContext context) =>
    {
      await context.SignOutAsync();
      return Results.Redirect("/auth/login");
    }).RequireAuthorization().ValidateAntiforgery();
  }
}
