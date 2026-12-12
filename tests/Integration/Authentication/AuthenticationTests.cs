using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Authentication;

[Trait("Category", "Integration")]
[Trait("Feature", "Authentication")]
public sealed class AuthenticationTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData("POST", "/api/chat")]
  [InlineData("GET", "/api/conversations/example")]
  [InlineData("GET", "/api/conversations/staff/example")]
  [InlineData("DELETE", "/api/conversations/example")]
  [InlineData("POST", "/api/conversations/staff/example/resolve")]
  [InlineData("GET", "/api/refresh")]
  [InlineData("GET", "/api/token?presetId=chat")]
  [InlineData("POST", "/api/record")]
  public async Task CallApi_AnonymousRequestWithoutAjaxHeader_RequiresAuthentication(string method, string path)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    using var request = new HttpRequestMessage(new HttpMethod(method), path);
    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task OpenPage_AlwaysOnProbe_OnlyBypassesLoginAtRoot()
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AlwaysOn");

    using var root = await client.GetAsync("/", TestContext.Current.CancellationToken);
    using var usage = await client.GetAsync("/usage", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, root.StatusCode);
    Assert.Empty(await root.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    Assert.Equal(HttpStatusCode.Redirect, usage.StatusCode);
    Assert.Equal("/auth/login", usage.Headers.Location.AbsolutePath);
  }

  [Fact]
  public async Task OpenPage_AlternateHost_RedirectsToCanonicalHostBeforeLogin()
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    using var request = new HttpRequestMessage(HttpMethod.Get, "/usage?view=weekly");
    request.Headers.Host = "alias.example.test";

    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
    Assert.Equal("https://orgai.test/usage?view=weekly", response.Headers.Location.AbsoluteUri);
  }

  [Theory]
  [InlineData("/")]
  [InlineData("/usage?view=weekly")]
  public async Task OpenPage_Anonymous_RedirectsToLoginWithRequestedPath(string path)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("/auth/login", response.Headers.Location.AbsolutePath);
    Assert.Equal(path, QueryHelpers.ParseQuery(response.Headers.Location.Query)["path"].ToString());
  }

  [Theory]
  [InlineData("/auth/login", "Sign in with Microsoft")]
  [InlineData("/auth/denied", "You do not have access to this service.")]
  public async Task OpenAuthPage_Anonymous_ShowsPublicPage(string path, string message)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    var html = await client.GetStringAsync(path, TestContext.Current.CancellationToken);

    Assert.Contains(message, html);
  }

  [Theory]
  [InlineData(null, "/")]
  [InlineData("/usage", "/usage")]
  [InlineData("~/usage", "/usage")]
  [InlineData("/a%2Fb?x=1+2&x=%2B%26", "/a%2Fb?x=1+2&x=%2B%26")]
  [InlineData("https://other.invalid/", "/")]
  [InlineData("//other.invalid/", "/")]
  [InlineData("/\\other.invalid/", "/")]
  [InlineData("%2F%2Fother.invalid/", "/")]
  public async Task Challenge_ReturnPath_StartsMicrosoftCodeFlowWithLocalDestination(string path, string expectedPath)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    var challenge = "/auth/login/challenge";
    if (path is not null) challenge = QueryHelpers.AddQueryString(challenge, "path", path);
    using var response = await client.GetAsync(challenge, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("identity.test.invalid", response.Headers.Location.Host);
    var query = QueryHelpers.ParseQuery(response.Headers.Location.Query);
    Assert.Equal("code", query["response_type"].ToString());
    var options = Host.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("Microsoft");
    var properties = options.StateDataFormat.Unprotect(query["state"].ToString());
    Assert.Equal(expectedPath, properties.RedirectUri);
    Assert.True(properties.IsPersistent);
  }

  [Fact]
  public async Task Login_EncodedReturnPath_PreservesPathAndQueryInChallengeLink()
  {
    const string path = "/a%2Fb?x=1+2&x=%2B%26";
    using var client = Host.CreateClient(AppFactory.HttpOptions);

    var page = await client.GetStringAsync(QueryHelpers.AddQueryString("/auth/login", "path", path), TestContext.Current.CancellationToken);

    Assert.Contains($"href=\"{QueryHelpers.AddQueryString("/auth/login/challenge", "path", path)}\"", page);
  }

  [Theory]
  [InlineData("MEMBER@TEST.INVALID", true)]
  [InlineData("unknown@test.invalid", false)]
  [InlineData("legacy#member@test.invalid", false)]
  [InlineData(null, false)]
  public async Task ReceiveTicket_IdentityClaim_AdmitsOnlyRegisteredUsers(string email, bool admitted)
  {
    UserGroup.GroupNameByUserEmail["legacy#member@test.invalid"] = AppFactory.Group;
    using var scope = Host.Services.CreateScope();
    var services = scope.ServiceProvider;
    var scheme = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync("Microsoft");
    var options = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(scheme.Name);
    var identity = new ClaimsIdentity(scheme.Name);
    if (email is not null)
      identity.AddClaim(new Claim("upn", email));
    var context = new TicketReceivedContext(new DefaultHttpContext { RequestServices = services }, scheme, options,
      new AuthenticationTicket(new ClaimsPrincipal(identity), new AuthenticationProperties(), scheme.Name));

    await options.Events.TicketReceived(context);

    if (admitted)
    {
      Assert.Null(context.Result);
      Assert.Equal(AppFactory.Member, context.Principal.Identity.Name);
      Assert.Equal(AuthConfig.AuthVersion, context.Principal.FindFirstValue(ClaimTypes.Version));
    }
    else
    {
      Assert.True(context.Result.Handled);
      Assert.Equal("/auth/denied", context.Response.Headers.Location.ToString());
    }
  }

  [Theory]
  [InlineData(null)]
  [InlineData("0")]
  public async Task ReadConversation_FreshCookieWithInvalidVersion_EndsSessionImmediately(string version)
  {
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false, version: version);

    using var response = await client.GetAsync("/api/conversations/missing", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.StartsWith(".AspNetCore.Cookies=;", Assert.Single(response.Headers.GetValues("Set-Cookie")));
  }

  [Fact]
  public async Task ReadConversation_RemovedMember_EndsSessionEvenImmediatelyAfterRenewal()
  {
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);
    Host.Advance(TimeSpan.FromDays(1));
    using var renewed = await client.GetAsync("/api/conversations/missing", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.NotFound, renewed.StatusCode);
    UserGroup.GroupNameByUserEmail.Remove(AppFactory.Member);

    using var response = await client.GetAsync("/api/conversations/missing", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.StartsWith(".AspNetCore.Cookies=;", Assert.Single(response.Headers.GetValues("Set-Cookie")));
  }

  [Theory]
  [InlineData(AppFactory.Member, HttpStatusCode.OK)]
  [InlineData(AppFactory.Reviewer, HttpStatusCode.Forbidden)]
  public async Task Refresh_ReviewerChanged_AppliesPermissionWithoutRenewingCookie(string email, HttpStatusCode expected)
  {
    using var client = await Host.ClientAsync(email, antiforgery: false);
    Blobs.SetConfig("staff.json", $$"""{"presets":[],"reviewers":["{{AppFactory.Member}}"]}""");
    await BlobService.LoadConfigAsync();

    using var response = await client.GetAsync("/api/refresh", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    Assert.False(response.Headers.Contains("Set-Cookie"));
  }

  [Theory]
  [InlineData(86399, false)]
  [InlineData(86400, true)]
  [InlineData(null, true)]
  public async Task ReadConversation_CookieAge_RenewsOnlyWhenDue(int? seconds, bool renew)
  {
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false, includeIssuedUtc: seconds.HasValue);
    Host.Advance(TimeSpan.FromSeconds(seconds ?? 0));

    using var response = await client.GetAsync("/api/conversations/missing", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    Assert.Equal(renew, response.Headers.Contains("Set-Cookie"));
    if (!renew) return;
    var options = Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
    var cookie = SetCookieHeaderValue.Parse(Assert.Single(response.Headers.GetValues("Set-Cookie")));
    var ticket = options.TicketDataFormat.Unprotect(cookie.Value.ToString());
    Assert.Equal(options.TimeProvider.GetUtcNow(), ticket.Properties.IssuedUtc);
    Assert.Equal(ticket.Properties.IssuedUtc + TimeSpan.FromDays(60), ticket.Properties.ExpiresUtc);
    Assert.Equal(AuthConfig.AuthVersion, ticket.Principal.FindFirstValue(ClaimTypes.Version));
    using var next = await client.GetAsync("/api/conversations/missing", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, next.StatusCode);
    Assert.False(next.Headers.Contains("Set-Cookie"));
  }

  [Theory]
  [InlineData("GET", null, HttpStatusCode.MethodNotAllowed)]
  [InlineData("POST", null, HttpStatusCode.BadRequest)]
  [InlineData("POST", "invalid-token", HttpStatusCode.BadRequest)]
  public async Task Logout_InvalidRequest_PreservesSession(string method, string token, HttpStatusCode expected)
  {
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);
    using var request = new HttpRequestMessage(new HttpMethod(method), "/auth/logout");
    if (token is not null) request.Headers.Add("X-XSRF-TOKEN", token);

    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
    using var next = await client.GetAsync("/usage", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(HttpStatusCode.OK, next.StatusCode);
  }

  [Fact]
  public async Task Logout_Authenticated_ClearsCookieAndReturnsToLogin()
  {
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var logout = await client.PostAsync("/auth/logout", null, TestContext.Current.CancellationToken);
    using var next = await client.GetAsync("/usage", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
    Assert.Equal("/auth/login", logout.Headers.Location.OriginalString);
    Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
    Assert.Equal("/auth/login", next.Headers.Location.AbsolutePath);
  }
}
