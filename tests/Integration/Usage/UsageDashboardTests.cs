using OrgAI.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace OrgAI.Tests.Integration.Usage;

[Trait("Category", "Integration")]
[Trait("Feature", "Usage")]
[Trait("Infrastructure", "Browser")]
public class UsageDashboardTests(BrowserFixture browser) : BrowserTest(browser, AppFactory.Reviewer)
{
  [Theory]
  [InlineData("start", "2025-01-12", "reader@test.invalid", "$12.50")]
  [InlineData("end", "2025-01-05", "writer@test.invalid", "$8.25")]
  public async Task FilterUsage_CrossedWeekBounds_AlignsDatesAndRecalculatesGroupTotals(
    string changed, string week, string expectedUser, string spend)
  {
    Blobs.SetConfig("students.json", $$"""{"presets":[],"reviewers":["{{AppFactory.Reviewer}}"]}""");
    await BlobService.UpdateUsersAsync($"Email,UserGroup\n{AppFactory.Reviewer},staff\nlearner@test.invalid,students");
    foreach (var (date, user, group, amount) in new[]
    {
      ("2025-01-05", "writer@test.invalid", "staff", "8.25"),
      ("2025-01-12", "reader@test.invalid", "staff", "12.50"),
      ("2025-01-12", "learner@test.invalid", "students", "3.00")
    })
    {
      await Infrastructure.TableStorage.Spend.AddEntityAsync(new SpendEntity
      {
        PartitionKey = date, RowKey = user, UserGroup = group, Spent = amount
      }, TestContext.Current.CancellationToken);
    }

    await Page.GotoAsync("/usage");
    await Expect(Page.Locator("#total")).ToHaveTextAsync("Total $23.75");
    await Page.Locator("#groupSelect").SelectOptionAsync("staff");
    await Expect(Page.Locator("#total")).ToHaveTextAsync("Total $20.75");
    var opposite = changed == "start" ? "#endSelect" : "#startSelect";
    await Page.Locator(opposite).SelectOptionAsync(changed == "start" ? "2025-01-05" : "2025-01-12");

    await Page.Locator($"#{changed}Select").SelectOptionAsync(week);

    await Expect(Page.Locator(opposite)).ToHaveValueAsync(week);
    await Expect(Page.Locator("#total")).ToHaveTextAsync("Total " + spend);
    var row = Page.Locator("#usersTable tbody tr");
    await Expect(row).ToHaveCountAsync(1);
    await Expect(row.Locator("td")).ToHaveTextAsync([expectedUser, "staff", spend]);
  }
}
