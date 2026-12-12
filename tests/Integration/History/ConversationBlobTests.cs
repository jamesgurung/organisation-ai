using Azure;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.History;

[Trait("Category", "Integration")]
[Trait("Feature", "History")]
[Trait("Infrastructure", "InProcess")]
public class ConversationBlobTests : ApplicationTest
{
  private const string Id = "example-conversation";

  [Fact]
  public async Task CreateOrUpdateConversation_ExistingConversation_ReplacesPreviousContentAndVersion()
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new());
    var previous = await BlobService.GetConversationSnapshotAsync(Id);
    var replacement = new Conversation { Preset = new() { Id = "tutor" }, Turns = [new() { Role = "user", Text = "Hello" }] };

    await BlobService.CreateOrUpdateConversationAsync(Id, replacement);

    var latest = await BlobService.GetConversationSnapshotAsync(Id);
    Assert.NotEqual(previous.ETag, latest.ETag);
    Assert.Equal("tutor", latest.Conversation.Preset.Id);
    Assert.Equal("Hello", Assert.Single(latest.Conversation.Turns).Text);
    Assert.Empty(previous.Conversation.Turns);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task DeleteConversation_ExistingOrMissingBlob_LeavesConversationUnavailable(bool exists)
  {
    if (exists)
      await BlobService.CreateOrUpdateConversationAsync(Id, new());

    await BlobService.DeleteConversationAsync(Id);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BlobService.GetConversationAsync(Id));
    Assert.Equal("Conversation not found", error.Message);
    Assert.Equal(404, Assert.IsType<RequestFailedException>(error.InnerException).Status);
  }

  [Fact]
  public async Task UpdateConversation_ConcurrentWriter_HoldsLeaseUntilMetadataIsCommitted()
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new());
    var snapshot = await BlobService.GetConversationSnapshotAsync(Id);
    var winner = new Conversation { Turns = [new() { Role = "assistant", Text = "winner" }] };
    var commits = 0;
    await BlobService.UpdateConversationAsync(Id, winner, snapshot, async () =>
    {
      var competingSnapshot = await BlobService.GetConversationSnapshotAsync(Id);
      var conflict = await Assert.ThrowsAsync<RequestFailedException>(() =>
        BlobService.UpdateConversationAsync(Id, new(), competingSnapshot, () => throw new InvalidOperationException()));
      Assert.Equal(409, conflict.Status);
      commits++;
    });

    var latest = await BlobService.GetConversationSnapshotAsync(Id);
    Assert.Equal(1, commits);
    Assert.Equal("winner", Assert.Single(latest.Conversation.Turns).Text);
    await BlobService.UpdateConversationAsync(Id, new(), latest, () => Task.CompletedTask);
    Assert.Empty((await BlobService.GetConversationAsync(Id)).Turns);
  }

  [Fact]
  public async Task UpdateConversation_StaleSnapshot_PreservesWinningContentAndSkipsMetadata()
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new());
    var stale = await BlobService.GetConversationSnapshotAsync(Id);
    await BlobService.CreateOrUpdateConversationAsync(Id, new() { Preset = new() { Id = "winner" } });
    var winner = await BlobService.GetConversationSnapshotAsync(Id);

    var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
      BlobService.UpdateConversationAsync(Id, new(), stale, () => throw new InvalidOperationException("Metadata must not be written.")));

    Assert.Equal(412, error.Status);
    var latest = await BlobService.GetConversationSnapshotAsync(Id);
    Assert.Equal(winner.ETag, latest.ETag);
    Assert.Equal("winner", latest.Conversation.Preset.Id);
  }

  [Theory]
  [InlineData("conversationId")]
  [InlineData("conversation")]
  [InlineData("expectedSnapshot")]
  [InlineData("updateMetadataAsync")]
  public async Task UpdateConversation_MissingArgument_RejectsWriteBeforeUpdatingBlob(string missing)
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new());
    var snapshot = await BlobService.GetConversationSnapshotAsync(Id);

    await Assert.ThrowsAsync<ArgumentNullException>(missing, () => BlobService.UpdateConversationAsync(
      missing == "conversationId" ? null : Id,
      missing == "conversation" ? null : snapshot.Conversation,
      missing == "expectedSnapshot" ? null : snapshot,
      missing == "updateMetadataAsync" ? null : () => Task.CompletedTask));

    Assert.Equal(snapshot.ETag, (await BlobService.GetConversationSnapshotAsync(Id)).ETag);
  }

  [Fact]
  public async Task UpdateConversation_MetadataFailure_RestoresOriginalBytesAndReleasesLease()
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new() { Preset = new() { Title = "First title" } });
    var snapshot = await BlobService.GetConversationSnapshotAsync(Id);
    snapshot.Conversation.Preset.Title = "Edited in memory";
    var failure = new InvalidOperationException("Metadata unavailable.");

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      BlobService.UpdateConversationAsync(Id, snapshot.Conversation, snapshot, () => Task.FromException(failure)));

    Assert.Same(failure, error);
    var restored = await BlobService.GetConversationSnapshotAsync(Id);
    Assert.Equal(snapshot.Content.ToArray(), restored.Content.ToArray());
    Assert.Equal("First title", restored.Conversation.Preset.Title);
    await BlobService.UpdateConversationAsync(Id, snapshot.Conversation, restored, () => Task.CompletedTask);
    Assert.Equal("Edited in memory", (await BlobService.GetConversationAsync(Id)).Preset.Title);
  }

  [Fact]
  public async Task UpdateConversation_LeaseExpiresBeforeRollback_ReportsBothFailuresAndPreservesNewerWrite()
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new());
    var snapshot = await BlobService.GetConversationSnapshotAsync(Id);
    var failure = new InvalidOperationException("Metadata unavailable.");

    var error = await Assert.ThrowsAsync<AggregateException>(() =>
      BlobService.UpdateConversationAsync(Id, new(), snapshot, async () =>
      {
        Blobs.ExpireLease(Id);
        await BlobService.CreateOrUpdateConversationAsync(Id, new() { Preset = new() { Title = "Winner" } });
        throw failure;
      }));

    Assert.Collection(error.InnerExceptions,
      first => Assert.Same(failure, first),
      second => Assert.Equal(412, Assert.IsType<RequestFailedException>(second).Status));
    Assert.Equal("Winner", (await BlobService.GetConversationAsync(Id)).Preset.Title);
  }

  [Fact]
  public async Task UpdateConversation_MetadataAndRollbackFail_ReportsBothFailures()
  {
    await BlobService.CreateOrUpdateConversationAsync(Id, new());
    var snapshot = await BlobService.GetConversationSnapshotAsync(Id);
    var failure = new InvalidOperationException("Metadata unavailable.");

    var error = await Assert.ThrowsAsync<AggregateException>(() =>
      BlobService.UpdateConversationAsync(Id, new(), snapshot, () =>
      {
        Blobs.FailNextConversationUpload(Id, 503);
        return Task.FromException(failure);
      }));

    Assert.Collection(error.InnerExceptions,
      first => Assert.Same(failure, first),
      second => Assert.Equal(503, Assert.IsType<RequestFailedException>(second).Status));
  }
}
