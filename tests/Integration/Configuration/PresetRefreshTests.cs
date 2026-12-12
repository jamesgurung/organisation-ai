using System.Net;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Configuration;

[Trait("Category", "Integration")]
[Trait("Feature", "Configuration")]
public class PresetRefreshTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData(AppFactory.Member, HttpStatusCode.Forbidden)]
  [InlineData(AppFactory.Reviewer, HttpStatusCode.OK)]
  public async Task Refresh_UpdatedPreset_OnlyReviewerCanLoadChanges(string requester, HttpStatusCode expected)
  {
    using var client = await Host.ClientAsync(requester, antiforgery: false);
    Blobs.SetConfig("staff.json", """
      {"presets":[{"id":"new-preset","title":"Updated preset"}],"reviewers":[]}
      """);

    using var response = await client.GetAsync("/api/refresh", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    var presets = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary;
    if (expected == HttpStatusCode.OK)
    {
      Assert.Equal("Refreshed presets.", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
      Assert.Equal("Updated preset", presets["new-preset"].Title);
    }
    else
    {
      Assert.DoesNotContain("new-preset", presets.Keys);
      Assert.Contains(AppFactory.PresetId, presets.Keys);
    }
  }
}
