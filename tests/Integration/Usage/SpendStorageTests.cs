using Azure;
using TestTables = OrgAI.Tests.Infrastructure.TableStorage;

namespace OrgAI.Tests.Integration.Usage;

[Trait("Category", "Integration")]
[Trait("Feature", "Usage")]
[Trait("Infrastructure", "InProcess")]
public class SpendStorageTests
{
  public SpendStorageTests() => TestTables.Isolate();

  [Fact]
  public async Task GetSpendAsync_HistoricalRowsAndOtherUsers_ReturnsZeroForCurrentUserWeek()
  {
    await TestTables.Spend.AddEntityAsync(new SpendEntity { PartitionKey = "2001-06-03", RowKey = "alice", Spent = "30", UserGroup = "staff" },
      TestContext.Current.CancellationToken);
    await TableService.RecordSpendAsync("bob", 10m, "staff");

    Assert.Equal(0m, await TableService.GetSpendAsync("alice"));
    Assert.Equal(10m, await TableService.GetSpendAsync("bob"));
  }

  [Theory]
  [InlineData(false, 409)]
  [InlineData(true, 412)]
  public async Task RecordSpendAsync_TwoConflictingWrites_RecordsChargeOnce(bool exists, int conflict)
  {
    if (exists) await TableService.RecordSpendAsync("alice", 1.25m, "staff");
    TestTables.Spend.FailNextWrites(conflict, conflict);

    var total = await TableService.RecordSpendAsync("alice", 0.125m, "staff");

    Assert.Equal(exists ? 1.375m : 0.125m, total);
    Assert.Equal(total, await TableService.GetSpendAsync("alice"));
    var row = Assert.Single(await TableService.GetUsageDataAsync(["staff"]));
    Assert.Equal(DayOfWeek.Sunday, DateOnly.ParseExact(row.PartitionKey, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).DayOfWeek);
  }

  [Theory]
  [InlineData(false, 409)]
  [InlineData(true, 412)]
  public async Task RecordSpendAsync_ThreeConflictingWrites_ReportsExhaustedRetriesWithoutCharging(bool exists, int conflict)
  {
    if (exists) await TableService.RecordSpendAsync("alice", 1m, "staff");
    TestTables.Spend.FailNextWrites(conflict, conflict, conflict);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TableService.RecordSpendAsync("alice", 2m, "staff"));

    Assert.Contains("3 attempts", error.Message);
    Assert.Equal(exists ? 1m : 0m, await TableService.GetSpendAsync("alice"));
  }

  [Fact]
  public async Task RecordSpendAsync_UnexpectedStorageError_PropagatesWithoutCharging()
  {
    TestTables.Spend.FailNextWrites(503);

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => TableService.RecordSpendAsync("alice", 0.25m, "staff"));

    Assert.Equal(503, error.Status);
    Assert.Equal(0m, await TableService.GetSpendAsync("alice"));
  }

  [Fact]
  public async Task GetUsageDataAsync_SelectedGroupsAcrossWeeks_FiltersAndOrdersByWeekThenGroup()
  {
    foreach (var (week, user, group) in new[] {
      ("2024-03-10", "charlie", "staff"), ("2024-03-03", "other", "external"),
      ("2024-03-03", "bob", "students"), ("2024-03-03", "alice", "staff") })
    {
      await TestTables.Spend.AddEntityAsync(new SpendEntity { PartitionKey = week, RowKey = user, UserGroup = group, Spent = "0.75" },
        TestContext.Current.CancellationToken);
    }

    var rows = await TableService.GetUsageDataAsync(["students", "staff"]);

    Assert.Equal(["alice", "bob", "charlie"], rows.Select(r => r.RowKey));
    Assert.All(rows, r => Assert.Equal("0.75", r.Spent));
  }

  [Fact]
  public async Task GetUsageDataAsync_DifferentMagnitudeAmounts_OrdersHighestSpendFirst()
  {
    foreach (var (user, spent) in new[] { ("alice", "9"), ("bob", "10") })
    {
      await TestTables.Spend.AddEntityAsync(new SpendEntity { PartitionKey = "2024-03-03", RowKey = user, UserGroup = "staff", Spent = spent },
        TestContext.Current.CancellationToken);
    }

    var rows = await TableService.GetUsageDataAsync(["staff"]);

    Assert.Equal(["10", "9"], rows.Select(r => r.Spent));
  }
}
