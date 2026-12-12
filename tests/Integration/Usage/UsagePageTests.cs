using System.Net;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Usage;

[Trait("Category", "Integration")]
[Trait("Feature", "Usage")]
public class UsagePageTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData(AppFactory.Reviewer, true)]
  [InlineData(AppFactory.Member, false)]
  public async Task GetUsage_RecordedSpend_OnlyIncludesGroupsReviewedByUser(string requester, bool canSeeStaff)
  {
    await TableService.RecordSpendAsync("visible-cost@test.invalid", 0.12m, AppFactory.Group);
    await TableService.RecordSpendAsync("private-cost@test.invalid", 0.34m, "other-group");
    using var client = await Host.ClientAsync(requester, antiforgery: false);

    using var response = await client.GetAsync("/usage", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var page = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains("AI Usage Dashboard", page);
    Assert.Equal(canSeeStaff, page.Contains("visible-cost@test.invalid", StringComparison.Ordinal));
    Assert.DoesNotContain("private-cost@test.invalid", page);
  }
}
