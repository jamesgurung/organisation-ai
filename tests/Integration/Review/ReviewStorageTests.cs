namespace OrgAI.Tests.Integration.Review;

[Trait("Category", "Integration")]
[Trait("Feature", "Review")]
[Trait("Infrastructure", "InProcess")]
public class ReviewStorageTests
{
  public ReviewStorageTests() => Infrastructure.TableStorage.Isolate();

  [Fact]
  public async Task GetReviewEntitiesAsync_MultipleGroups_ReturnsTheirReviewsNewestFirst()
  {
    await TableService.UpsertReviewEntityAsync(new("alice", "first", "Earlier", 1m), "reviewer's group");
    await TableService.UpsertReviewEntityAsync(new("bob", "excluded", "Unrelated", 0m), "another group");
    await TableService.UpsertReviewEntityAsync(new("charlie", "second", "Later", 2m), "staff");

    var rows = await TableService.GetReviewEntitiesAsync(["staff", "reviewer's group"]);

    Assert.Equal([("staff", "second", "charlie", "Later"), ("reviewer's group", "first", "alice", "Earlier")],
      rows.Select(r => (r.PartitionKey, r.RowKey, r.User, r.Title)));
  }

  [Fact]
  public async Task DeleteReviewEntityAsync_SharedRowKey_RemovesOnlySelectedGroupReview()
  {
    await TableService.UpsertReviewEntityAsync(new("alice", "shared", "My conversation", 0m), "staff");
    await TableService.UpsertReviewEntityAsync(new("bob", "shared", "Another conversation", 0m), "students");

    await TableService.DeleteReviewEntityAsync("staff", "shared");

    Assert.False(await TableService.ReviewExistsAsync("staff", "shared"));
    Assert.True(await TableService.ReviewExistsAsync("students", "shared"));
  }
}
