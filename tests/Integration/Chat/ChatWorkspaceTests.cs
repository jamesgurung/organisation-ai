using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using OrgAI.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace OrgAI.Tests.Integration.Chat;

[Trait("Category", "Integration")]
[Trait("Feature", "Chat")]
[Trait("Infrastructure", "Browser")]
public sealed class ChatWorkspaceTests(BrowserFixture browser) : BrowserTest(browser, AppFactory.Member)
{
  protected override async ValueTask SetUpAsync()
  {
    await base.SetUpAsync();
    var group = UserGroup.ConfigByGroupName[AppFactory.Group];
    group.AllowUploads = true;
    group.ShowPresetDetails = true;
    group.IntroMessage = "Choose a tool";
    group.StopCommands = [];
    group.Presets = [
      new() { Id = "default", Title = "Writing", Model = "text-model", MaxTurns = 1 },
      new() { Id = "translate", Title = "Translation", Model = "text-model" },
      new() { Id = "voice", Title = "Practice speaking", Model = "speech-model", Voice = "alloy" }
    ];
    group.PresetDictionary = group.Presets.ToDictionary(p => p.Id);
    group.PresetJson = JsonSerializer.Serialize(group.Presets);
  }

  [Theory]
  [InlineData("?template=voice", "speech-model", true)]
  [InlineData("?template=unknown", "text-model", false)]
  [InlineData("?template=voice&conversation=unknown", "text-model", false)]
  public async Task OpenChat_SelectionQuery_RendersMatchingOrDefaultTool(string query, string model, bool voice)
  {
    await Page.GotoAsync("/" + query);

    await Expect(Page.Locator("#model-display")).ToHaveTextAsync(model);
    await Expect(Page.Locator(voice ? "#speak" : "#user-input")).ToBeVisibleAsync();
    await Expect(Page.Locator(voice ? "#chat-form" : "#voice-area")).ToBeHiddenAsync();
    Assert.Equal(voice ? "?template=voice" : "", new Uri(Page.Url).Query);
  }

  [Fact]
  public async Task SelectTool_MobileSidebar_ClosesSidebarAndFocusesComposer()
  {
    await Page.SetViewportSizeAsync(390, 844);
    await Page.GotoAsync("/");
    await Page.AddStyleTagAsync(new() { Content = "#sidebar { transition: none; }" });
    var tool = Page.GetByText("Translation", new() { Exact = true });
    await Expect(tool).Not.ToBeInViewportAsync();
    await Page.Locator("#mobile-sidebar-toggle").ClickAsync();
    await Expect(tool).ToBeInViewportAsync();

    await tool.ClickAsync();

    await Expect(tool).Not.ToBeInViewportAsync();
    await Expect(Page.Locator("#user-input")).ToBeFocusedAsync();
    Assert.Equal("?template=translate", new Uri(Page.Url).Query);
  }

  [Fact]
  public async Task SendMessage_FinalAllowedTurn_RendersMarkdownAndDisablesFurtherInput()
  {
    await Page.GotoAsync("/");
    var title = Convert.ToBase64String("""{"id":"saved","title":"Saved reply"}"""u8.ToArray());
    var text = Convert.ToBase64String(Encoding.UTF8.GetBytes("**Ready** ✓"));
    await Page.RouteAsync("**/api/chat", route => route.FulfillAsync(new()
    {
      ContentType = "text/plain; charset=utf-8",
      Body = $":::[text={text}]::::::[conversation={title}]:::"
    }));

    await Page.Locator("#user-input").FillAsync("Please summarise");
    await Page.Locator("#user-input").PressAsync("Enter");

    await Expect(Page.Locator(".user-message .message-text")).ToHaveTextAsync("Please summarise");
    await Expect(Page.Locator(".assistant-message strong")).ToHaveTextAsync("Ready");
    await Expect(Page.Locator(".assistant-message .message-text")).ToContainTextAsync("✓");
    await Expect(Page.Locator("#max-turns-warning")).ToBeVisibleAsync();
    await Expect(Page.Locator("#user-input")).ToBeDisabledAsync();
    Assert.Equal("?conversation=saved", new Uri(Page.Url).Query);
    await Page.Locator("#history-tab").ClickAsync();
    await Expect(Page.Locator("#chat-saved")).ToContainTextAsync("Saved reply");
  }

  [Fact]
  public async Task SendMessage_ResponseContainsCustomStopToken_ShowsConfiguredMessageAndDisablesComposer()
  {
    UserGroup.ConfigByGroupName[AppFactory.Group].StopCommands = [
      new() { Token = "[FINISH]", Message = "This **exercise** is complete." }
    ];
    await Page.GotoAsync("/?template=translate");
    var text = Convert.ToBase64String("Draft answer [FINISH]"u8.ToArray());
    await Page.RouteAsync("**/api/chat", route => route.FulfillAsync(new()
    {
      ContentType = "text/plain; charset=utf-8", Body = $":::[text={text}]:::"
    }));

    var composer = Page.Locator("#user-input");
    await composer.FillAsync("Finish this exercise");
    await composer.PressAsync("Enter");

    await Expect(Page.Locator(".assistant-message .message-text")).ToHaveTextAsync("This exercise is complete.");
    await Expect(composer).ToHaveAttributeAsync("placeholder", "Please start over.");
    await Expect(composer).ToBeDisabledAsync();
  }

  [Fact]
  public async Task OpenHistory_SavedConversation_RendersTranscriptAndCanStartFresh()
  {
    await TableService.UpsertConversationAsync(new(AppFactory.Member, "saved", "Previous conversation", 0));
    await BlobService.CreateOrUpdateConversationAsync("saved", new Conversation
    {
      Preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary["default"],
      Turns = [
        new() { Role = "user", Text = "A saved question" },
        new() { Role = "assistant", Text = "A saved answer" }
      ]
    });
    await Page.GotoAsync("/?conversation=saved");

    await Expect(Page.Locator(".assistant-message .message-text")).ToHaveTextAsync("A saved answer");
    await Expect(Page.Locator("#max-turns-warning")).ToBeVisibleAsync();
    await Page.GetByRole(AriaRole.Button, new() { Name = "New Chat" }).ClickAsync();

    await Expect(Page.Locator("#welcome-message")).ToBeVisibleAsync();
    await Expect(Page.Locator(".message")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#user-input")).ToBeEnabledAsync();
    Assert.Empty(new Uri(Page.Url).Query);
  }

  [Fact]
  public async Task AttachFiles_DuplicateAndRemovedFiles_OnlyRetainedPreviewsRemain()
  {
    await Page.GotoAsync("/");
    var pdf = new FilePayload { Name = "notes.pdf", MimeType = "application/pdf", Buffer = "%PDF-1.7"u8.ToArray() };
    var input = Page.Locator("#file-input");
    await input.SetInputFilesAsync(pdf);
    await Expect(Page.Locator(".pdf-thumbnail")).ToHaveCountAsync(1);
    await input.SetInputFilesAsync(pdf);
    await Expect(Page.Locator(".pdf-thumbnail")).ToHaveCountAsync(1);

    await Page.Locator(".remove-file").ClickAsync();

    await Expect(Page.Locator(".file-thumbnail")).ToHaveCountAsync(0);
  }

  [Fact]
  public async Task StartVoiceChat_TokenServiceUnavailable_ShowsFailureAndDisablesStart()
  {
    await Page.GotoAsync("/?template=voice");
    await Page.RouteAsync("**/api/token?*", route => route.FulfillAsync(new() { Status = 503, Body = "" }));
    await Page.Locator("#speak").ClickAsync();

    await Expect(Page.Locator("#speak")).ToHaveTextAsync("Voice unavailable.");
    await Expect(Page.Locator("#speak")).ToBeDisabledAsync();
  }
}
