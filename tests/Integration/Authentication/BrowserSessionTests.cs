using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Authentication;

[Trait("Category", "Integration")]
[Trait("Feature", "Authentication")]
[Trait("Infrastructure", "Browser")]
public sealed class BrowserSessionTests(BrowserFixture browser) : BrowserTest(browser, AppFactory.Reviewer)
{
  [Fact]
  public async Task ResolveReview_SignedInBrowser_RequiresPageTokenAndClearsCookieAtLogout()
  {
    await TableService.UpsertReviewEntityAsync(new(AppFactory.Member, "review", "Review me", 0m), AppFactory.Group);

    var script = await Page.RunAndWaitForResponseAsync(() => Page.GotoAsync("/"),
      response => new Uri(response.Url).AbsolutePath == "/js/site.js");
    Assert.True(script.Ok);
    Assert.Equal("/", new Uri(Page.Url).AbsolutePath);
    var cookies = await Context.CookiesAsync();
    var session = Assert.Single(cookies, cookie => cookie.Name == ".AspNetCore.Cookies");
    Assert.True(session.Secure);
    Assert.True(session.HttpOnly);
    Assert.Contains(cookies, cookie => cookie.Name.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));

    const string resolve = """
      async includeToken => {
        const headers = includeToken ? { 'X-XSRF-TOKEN': antiforgeryToken } : {};
        return (await fetch('/api/conversations/staff/review/resolve', { method: 'POST', headers })).status;
      }
      """;
    Assert.Equal(400, await Page.EvaluateAsync<int>(resolve, false));
    Assert.True(await TableService.ReviewExistsAsync(AppFactory.Group, "review"));
    Assert.Equal(204, await Page.EvaluateAsync<int>(resolve, true));
    Assert.False(await TableService.ReviewExistsAsync(AppFactory.Group, "review"));

    await Page.Locator("#logout-btn").ClickAsync();
    await Page.WaitForURLAsync("**/auth/login");
    Assert.DoesNotContain(await Context.CookiesAsync(), cookie => cookie.Name == session.Name);
    await Page.GotoAsync("/");
    Assert.Equal("/auth/login", new Uri(Page.Url).AbsolutePath);
  }
}
