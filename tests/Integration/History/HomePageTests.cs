using System.Net;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.History;

[Trait("Category", "Integration")]
[Trait("Feature", "History")]
public class HomePageTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData(AppFactory.Member, false)]
  [InlineData(AppFactory.Reviewer, true)]
  public async Task GetHome_StoredChats_ShowsOwnHistoryAndReviewerQueue(string requester, bool isReviewer)
  {
    var own = new ConversationEntity(requester, "own", "My visible title", 0);
    var other = new ConversationEntity("other@test.invalid", "other", "Another users private title", 0);
    var deleted = new ConversationEntity(requester, "deleted", "Removed history title", 0) { IsDeleted = true };
    var flagged = new ConversationEntity("reported@test.invalid", "review-id", "Review queue title", 0);
    await TableService.UpsertConversationAsync(own);
    await TableService.UpsertConversationAsync(other);
    await TableService.UpsertConversationAsync(deleted);
    await TableService.UpsertReviewEntityAsync(flagged, AppFactory.Group);
    using var client = await Host.ClientAsync(requester, antiforgery: false);

    using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var page = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains(own.Title, page);
    Assert.DoesNotContain(other.Title, page);
    Assert.DoesNotContain(deleted.Title, page);
    Assert.Equal(isReviewer, page.Contains(flagged.Title, StringComparison.Ordinal));
    Assert.Equal(isReviewer, page.Contains("href=\"/usage\"", StringComparison.Ordinal));
  }

  [Theory]
  [InlineData(99, false)]
  [InlineData(100, true)]
  [InlineData(101, true)]
  public async Task GetHome_WeeklySpend_ExposesLimitStateAtConfiguredThreshold(int cents, bool reached)
  {
    Blobs.SetConfig("staff.json", """
      {"presets":[],"reviewers":[],"userMaxWeeklySpend":1}
      """);
    await BlobService.LoadConfigAsync();
    await TableService.RecordSpendAsync(AppFactory.Member, cents / 100m, AppFactory.Group);
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);

    using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var page = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains($"let spendLimitReached = {reached.ToString().ToLowerInvariant()};", page);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task GetHome_ConfiguredPreset_OnlyExposesInstructionsWhenDetailsEnabled(bool showDetails)
  {
    Blobs.SetConfig("staff.json", $$"""
      {"showPresetDetails":{{showDetails.ToString().ToLowerInvariant()}},"reviewers":[],
       "presets":[{"id":"writing","title":"Writing assistant","instructions":"Private preset instructions"}]}
      """);
    await BlobService.LoadConfigAsync();
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);

    using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var page = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains("Writing assistant", page);
    Assert.Equal(showDetails, page.Contains("Private preset instructions", StringComparison.Ordinal));
  }
}
