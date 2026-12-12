using Microsoft.Playwright;
using OrgAI.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace OrgAI.Tests.Integration.Review;

[Trait("Category", "Integration")]
[Trait("Feature", "Review")]
[Trait("Infrastructure", "Browser")]
public class ReviewWorkspaceTests(BrowserFixture browser) : BrowserTest(browser, AppFactory.Reviewer)
{
  [Fact]
  public async Task ResolveReview_SelectedItem_ClearsBadgeAndRestoresToolSelection()
  {
    var group = UserGroup.ConfigByGroupName[AppFactory.Group];
    group.StopCommands = [];
    var entity = new ConversationEntity(AppFactory.Member, "flagged", "Flagged chat", 0);
    await TableService.UpsertReviewEntityAsync(entity, AppFactory.Group);
    await BlobService.CreateOrUpdateConversationAsync("flagged", new()
    {
      Preset = group.PresetDictionary[AppFactory.PresetId],
      Turns = [new() { Role = "user", Text = "A question for review" }]
    });
    await Page.GotoAsync("/");
    await Page.Locator("#review-tab").ClickAsync();
    await Expect(Page.Locator("#review-badge")).ToHaveTextAsync("1");
    await Page.Locator("#review-flagged").PressAsync("Enter");
    await Expect(Page.Locator("#user")).ToHaveTextAsync("User: " + AppFactory.Member);
    await Expect(Page.Locator(".user-message .message-text")).ToHaveTextAsync("A question for review");
    await Expect(Page.Locator("#input-container")).ToBeHiddenAsync();

    await Page.GetByRole(AriaRole.Button, new() { Name = "Resolve" }).ClickAsync();

    await Expect(Page.Locator("#review-badge")).ToBeHiddenAsync();
    await Expect(Page.Locator("#presets-list")).ToBeVisibleAsync();
    Assert.False(await TableService.ReviewExistsAsync(AppFactory.Group, "flagged"));
  }
}
