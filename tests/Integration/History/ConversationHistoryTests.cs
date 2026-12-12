using System.Net;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.History;

[Trait("Category", "Integration")]
[Trait("Feature", "History")]
public class ConversationHistoryTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData(AppFactory.Member, HttpStatusCode.OK)]
  [InlineData(AppFactory.Reviewer, HttpStatusCode.NotFound)]
  public async Task GetConversation_SavedConversation_ReturnsContentOnlyForOwner(string requester, HttpStatusCode expected)
  {
    var conversation = new Conversation
    {
      Preset = new Preset { Id = "original" },
      Turns = [new ConversationTurn { Role = "user", Text = "An earlier question" }]
    };
    await BlobService.CreateOrUpdateConversationAsync("saved", conversation);
    await TableService.UpsertConversationAsync(new ConversationEntity(AppFactory.Member, "saved", "History", 0));
    using var client = await Host.ClientAsync(requester, antiforgery: false);

    using var response = await client.GetAsync("/api/conversations/saved", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    if (expected == HttpStatusCode.OK)
    {
      var loaded = await response.Content.ReadFromJsonAsync<Conversation>(TestContext.Current.CancellationToken);
      Assert.Equal("original", loaded.Preset.Id);
      Assert.Equal("An earlier question", Assert.Single(loaded.Turns).Text);
    }
  }

  [Theory]
  [InlineData(AppFactory.Member, HttpStatusCode.NoContent, false)]
  [InlineData(AppFactory.Reviewer, HttpStatusCode.NotFound, true)]
  public async Task DeleteConversation_MemberChat_OnlyOwnerCanHideItFromHistory(string requester, HttpStatusCode expected, bool inHistory)
  {
    var entity = new ConversationEntity(AppFactory.Member, "flagged", "Flagged chat", 0);
    await TableService.UpsertConversationAsync(entity);
    await TableService.UpsertReviewEntityAsync(entity, AppFactory.Group);
    await BlobService.CreateOrUpdateConversationAsync("flagged", new Conversation());
    using var client = await Host.ClientAsync(requester);

    using var response = await client.DeleteAsync("/api/conversations/flagged", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(inHistory, (await TableService.GetConversationsAsync(AppFactory.Member, false)).Any(c => c.RowKey == "flagged"));
    Assert.True(await TableService.ReviewExistsAsync(AppFactory.Group, "flagged"));
    Assert.NotNull(await BlobService.GetConversationAsync("flagged"));
  }

  [Fact]
  public async Task GetConversation_DeletedByMember_ReturnsNotFound()
  {
    await TableService.UpsertConversationAsync(new ConversationEntity(AppFactory.Member, "removed", "Old chat", 0));
    await BlobService.CreateOrUpdateConversationAsync("removed", new Conversation());
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var deletion = await client.DeleteAsync("/api/conversations/removed", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);

    using var response = await client.GetAsync("/api/conversations/removed", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Fact]
  public async Task DeleteConversation_AlreadyDeletedByMember_ReturnsNotFound()
  {
    var entity = new ConversationEntity(AppFactory.Member, "removed", "Old chat", 0) { IsDeleted = true };
    await TableService.UpsertConversationAsync(entity);
    using var client = await Host.ClientAsync(AppFactory.Member);

    using var response = await client.DeleteAsync("/api/conversations/removed", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Fact]
  public async Task DeleteConversation_ReviewerDeletingOwnChat_RemovesMetadataAndContent()
  {
    await TableService.UpsertConversationAsync(new ConversationEntity(AppFactory.Reviewer, "owned", "History", 0));
    await BlobService.CreateOrUpdateConversationAsync("owned", new Conversation());
    using var client = await Host.ClientAsync(AppFactory.Reviewer);

    using var response = await client.DeleteAsync("/api/conversations/owned", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    Assert.False(await TableService.ConversationExistsAsync(AppFactory.Reviewer, "owned"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => BlobService.GetConversationAsync("owned"));
  }
}
