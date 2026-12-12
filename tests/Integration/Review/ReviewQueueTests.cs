using System.Net;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Review;

[Trait("Category", "Integration")]
[Trait("Feature", "Review")]
public class ReviewQueueTests(AppFactory host) : ApplicationTest(host)
{
  [Fact]
  public async Task Review_MixedCaseReviewerEmail_AllowsReadingAndResolvingQueuedItem()
  {
    Blobs.SetConfig("staff.json", """{"presets":[],"reviewers":["Reviewer@Test.Invalid"]}""");
    await BlobService.LoadConfigAsync();
    await TableService.UpsertReviewEntityAsync(new(AppFactory.Member, "flagged", "Review me", 0), AppFactory.Group);
    await BlobService.CreateOrUpdateConversationAsync("flagged", new Conversation());
    using var client = await Host.ClientAsync(AppFactory.Reviewer);

    using var read = await client.GetAsync("/api/conversations/staff/flagged", TestContext.Current.CancellationToken);
    using var resolve = await client.PostAsync("/api/conversations/staff/flagged/resolve", null, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    Assert.Equal(HttpStatusCode.NoContent, resolve.StatusCode);
    Assert.False(await TableService.ReviewExistsAsync(AppFactory.Group, "flagged"));
  }

  [Theory]
  [InlineData(AppFactory.Reviewer, AppFactory.Group, HttpStatusCode.OK)]
  [InlineData(AppFactory.Member, AppFactory.Group, HttpStatusCode.Forbidden)]
  [InlineData(AppFactory.Reviewer, "other-group", HttpStatusCode.Forbidden)]
  public async Task GetReview_FlaggedConversation_RequiresReviewerForRequestedGroup(string requester, string group, HttpStatusCode expected)
  {
    var entity = new ConversationEntity(AppFactory.Member, "flagged", "Flagged chat", 0);
    await TableService.UpsertReviewEntityAsync(entity, AppFactory.Group);
    var conversation = new Conversation { Turns = [new ConversationTurn { Role = "assistant", Text = "Needs review" }] };
    await BlobService.CreateOrUpdateConversationAsync("flagged", conversation);
    using var client = await Host.ClientAsync(requester, antiforgery: false);

    using var response = await client.GetAsync($"/api/conversations/{group}/flagged", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    if (expected == HttpStatusCode.OK)
    {
      var reviewed = await response.Content.ReadFromJsonAsync<Conversation>(TestContext.Current.CancellationToken);
      Assert.Equal("Needs review", Assert.Single(reviewed.Turns).Text);
    }
  }

  [Fact]
  public async Task GetReview_UnflaggedConversation_ReturnsNotFound()
  {
    await BlobService.CreateOrUpdateConversationAsync("unflagged", new Conversation());
    using var client = await Host.ClientAsync(AppFactory.Reviewer, antiforgery: false);

    using var response = await client.GetAsync($"/api/conversations/{AppFactory.Group}/unflagged", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Theory]
  [InlineData(AppFactory.Reviewer, HttpStatusCode.NoContent)]
  [InlineData(AppFactory.Member, HttpStatusCode.Forbidden)]
  public async Task ResolveReview_FlaggedConversation_OnlyReviewerCanRemoveFromQueue(string requester, HttpStatusCode expected)
  {
    var entity = new ConversationEntity(AppFactory.Member, "flagged", "Keep original", 0);
    await TableService.UpsertConversationAsync(entity);
    await TableService.UpsertReviewEntityAsync(entity, AppFactory.Group);
    await BlobService.CreateOrUpdateConversationAsync("flagged", new Conversation());
    using var client = await Host.ClientAsync(requester);

    using var response = await client.PostAsync($"/api/conversations/{AppFactory.Group}/flagged/resolve", null, TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    var stillInQueue = await TableService.ReviewExistsAsync(AppFactory.Group, "flagged");
    Assert.Equal(expected == HttpStatusCode.Forbidden, stillInQueue);
    Assert.True(await TableService.ConversationExistsAsync(AppFactory.Member, "flagged"));
    Assert.NotNull(await BlobService.GetConversationAsync("flagged"));
  }
}
