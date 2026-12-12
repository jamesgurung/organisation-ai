using System.Net;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Authentication;

[Trait("Category", "Integration")]
[Trait("Feature", "Authentication")]
public sealed class AntiforgeryTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData(null)]
  [InlineData("invalid-token")]
  public async Task ResolveReview_InvalidToken_RejectsRequestBeforeAuthorization(string token)
  {
    using var client = await Host.ClientAsync(AppFactory.Member);
    client.DefaultRequestHeaders.Remove("X-XSRF-TOKEN");
    if (token is not null)
      client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", token);

    using var response = await client.PostAsync($"/api/conversations/{AppFactory.Group}/test/resolve", null, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Contains("Antiforgery token validation failed.", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task ResolveReview_MemberWithValidToken_AppliesReviewerAuthorization()
  {
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var response = await client.PostAsync($"/api/conversations/{AppFactory.Group}/test/resolve", null, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
  }

  [Fact]
  public async Task ReadConversation_NoRequestToken_ReachesLookup()
  {
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);
    using var response = await client.GetAsync("/api/conversations/missing", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }
}
