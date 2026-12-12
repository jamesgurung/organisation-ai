using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Chat;

[Trait("Category", "Integration")]
[Trait("Feature", "Chat")]
public partial class ChatTests(AppFactory host) : ApplicationTest(host)
{
  [Fact]
  public async Task Chat_PricingRefreshDuringTitleRequest_ChargesOriginalRatesForBothReplies()
  {
    var model = OpenAIConfig.Instance.TitleSummarisationModel;
    UserGroup.Current.Models[model] = new() { Name = model, CostPer1MOutputTokens = 1 };
    Host.Foundry.Expect(FoundryCall.Title, FoundryCall.Chat);
    Host.Foundry.BeforeReplyAsync = call => call == FoundryCall.Title ? BlobService.LoadConfigAsync() : Task.CompletedTask;
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Hello");

    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(0m, UserGroup.Current.Models[model].CostPer1MOutputTokens);
    Assert.Equal(0.000040m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Fact]
  public async Task Chat_PresetOmitsReasoningEffort_ReturnsSuccessfulReply()
  {
    Host.Foundry.Expect(FoundryCall.Title, FoundryCall.Chat);
    UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId].ReasoningEffort = null;
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Hello");
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Contains(":::[conversation=", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task Chat_NewConversationWithUploads_StreamsReplyAndPersistsConversationAndSpend()
  {
    Host.Foundry.Expect(FoundryCall.Title, FoundryCall.Chat);
    var group = UserGroup.ConfigByGroupName[AppFactory.Group];
    var preset = group.PresetDictionary[AppFactory.PresetId];
    preset.Instructions = "Answers: [RANDOM_10_ABCD]";
    group.AllowUploads = true;
    OpenAIConfig.Instance.TitleSummarisationModel = preset.Model;
    UserGroup.Current.Models[preset.Model] = new()
    {
      Name = preset.Model, CostPer1MInputTokens = 2, CostPer1MCachedInputTokens = 1,
      CostPer1MCacheWriteTokens = 4, CostPer1MOutputTokens = 10
    };
    await TableService.RecordSpendAsync(AppFactory.Member, group.UserMaxWeeklySpend - 0.0008m, AppFactory.Group);
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Describe attachments");
    foreach (var (name, type) in new[] { ("photo.png", "image/png"), ("note.txt", "text/plain"), ("table.csv", "text/csv") })
    {
      var part = new ByteArrayContent([1, 2, 3]);
      part.Headers.ContentType = new MediaTypeHeaderValue(type);
      form.Add(part, "files", name);
    }
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
    Assert.Equal("text/plain", response.Content.Headers.ContentType.MediaType);
    var stream = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains(":::[spend_limit_reached]:::", stream);
    Assert.Contains($":::[text={Convert.ToBase64String("Test answer"u8)}]:::", stream);
    var match = ConversationMarkerRegex.Match(stream);
    Assert.True(match.Success, stream);
    using var created = JsonDocument.Parse(Convert.FromBase64String(match.Groups[1].Value));
    var id = created.RootElement.GetProperty("id").GetString();
    Assert.True(Guid.TryParse(id, out _));
    Assert.Equal("Test title", created.RootElement.GetProperty("title").GetString());

    var saved = await BlobService.GetConversationAsync(id);
    Assert.Matches("^Answers: [abcd](, [abcd]){9}$", saved.Preset.Instructions);
    Assert.Equal("Answers: [RANDOM_10_ABCD]", preset.Instructions);
    Assert.Equal(["Describe attachments", "Test answer"], saved.Turns.Select(turn => turn.Text));
    Assert.Equal("AQID", Assert.Single(saved.Turns[0].Images).Content);
    Assert.Equal(["note.txt", "table.csv"], saved.Turns[0].Files.Select(file => file.Filename));
    var entity = await TableService.GetConversationAsync(AppFactory.Member, id);
    Assert.Equal(0.0008m, decimal.Parse(entity.Cost, CultureInfo.InvariantCulture));
    Assert.Equal(group.UserMaxWeeklySpend, await TableService.GetSpendAsync(AppFactory.Member));
    Assert.True(await TableService.ReviewExistsAsync(AppFactory.Group, id));
  }

  [Theory]
  [InlineData("Upstream error", "Foundry unavailable")]
  [InlineData("Unspecified failure", "The response failed.")]
  [InlineData("Interrupted stream", "The response ended unexpectedly.")]
  public async Task Chat_UpstreamFailure_StreamsErrorWithoutSaving(string prompt, string expected)
  {
    Host.Foundry.Expect(FoundryCall.Title, FoundryCall.Chat);
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt(prompt);
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
    var stream = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains($":::[error={Convert.ToBase64String(Encoding.UTF8.GetBytes(expected))}]:::", stream);
    Assert.DoesNotContain(":::[conversation=", stream);
    Assert.Empty(await TableService.GetConversationsAsync(AppFactory.Member, true));
    Assert.Equal(0m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Fact]
  public async Task Chat_FilteredReply_QueuesFlaggedConversationAndRejectsFollowUp()
  {
    Host.Foundry.Expect(FoundryCall.Title, FoundryCall.Chat);
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Filtered prompt");
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);
    Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
    Assert.Contains(":::[flagged]:::", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    var entity = Assert.Single(await TableService.GetConversationsAsync(AppFactory.Member, true));
    Assert.Equal($"{Api.FlagIcon} Content flagged", entity.Title);
    Assert.True(await TableService.ReviewExistsAsync(AppFactory.Group, entity.RowKey));
    var conversation = await BlobService.GetConversationAsync(entity.RowKey);
    Assert.Equal(Api.FlagToken, conversation.Turns[^1].Text);

    using var continuation = Prompt("Continue", id: entity.RowKey);
    using var followUp = await client.PostAsync("/api/chat", continuation, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.BadRequest, followUp.StatusCode);
    Assert.Equal("Cannot continue a conversation that has been flagged.", await followUp.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  [Theory]
  [InlineData(1, false, HttpStatusCode.BadRequest)]
  [InlineData(2, false, HttpStatusCode.OK)]
  [InlineData(0, false, HttpStatusCode.OK)]
  [InlineData(-1, false, HttpStatusCode.OK)]
  [InlineData(1, true, HttpStatusCode.OK)]
  public async Task Chat_ExistingConversation_HonoursTurnLimitForTextOnly(int limit, bool voice, HttpStatusCode expected)
  {
    if (expected == HttpStatusCode.OK) Host.Foundry.Expect(FoundryCall.Chat);
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.MaxTurns = limit;
    preset.Voice = voice ? "alloy" : null;
    var conversation = new Conversation { Preset = preset, Turns = [new() { Role = "user", Text = "Earlier" }] };
    const string id = "previous-chat";
    await BlobService.CreateOrUpdateConversationAsync(id, conversation);
    await TableService.UpsertConversationAsync(new(AppFactory.Member, id, "Original title", 0m));
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Continue", id: id);
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.True(expected == response.StatusCode, $"Expected {expected}, got {response.StatusCode}: {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
    var saved = await BlobService.GetConversationAsync(id);
    if (expected == HttpStatusCode.BadRequest)
    {
      Assert.Equal("Maximum conversation turns reached.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
      Assert.Single(saved.Turns);
    }
    else
    {
      Assert.Equal(["Earlier", "Continue", "Test answer"], saved.Turns.Select(turn => turn.Text));
      Assert.DoesNotContain(":::[conversation=", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
  }

  [Fact]
  public async Task Chat_DeletedConversation_ReturnsNotFoundAndLeavesStoredContentUntouched()
  {
    const string id = "removed";
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    await BlobService.CreateOrUpdateConversationAsync(id, new() { Preset = preset });
    await TableService.UpsertConversationAsync(new(AppFactory.Member, id, "Deleted", 0m) { IsDeleted = true });
    var snapshot = await BlobService.GetConversationSnapshotAsync(id);
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Continue", id: id);

    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    Assert.Equal(snapshot.ETag, (await BlobService.GetConversationSnapshotAsync(id)).ETag);
    Assert.Equal(0m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Fact]
  public async Task Chat_FilteredReviewerFollowUp_FlagsOriginalTitleWithoutQueuingOwnConversation()
  {
    Host.Foundry.Expect(FoundryCall.Chat);
    const string id = "reviewer-chat";
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    await BlobService.CreateOrUpdateConversationAsync(id, new() { Preset = preset, Turns = [new() { Role = "user", Text = "Earlier" }] });
    await TableService.UpsertConversationAsync(new(AppFactory.Reviewer, id, "Original title", 1m));
    using var client = await Host.ClientAsync(AppFactory.Reviewer);
    using var form = Prompt("Filtered prompt", id: id);

    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Contains(":::[flagged]:::", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    Assert.Equal($"{Api.FlagIcon} Original title", (await TableService.GetConversationAsync(AppFactory.Reviewer, id)).Title);
    Assert.Equal(Api.FlagToken, (await BlobService.GetConversationAsync(id)).Turns[^1].Text);
    Assert.False(await TableService.ReviewExistsAsync(AppFactory.Group, id));
  }

  [Fact]
  public async Task Chat_StaleConversation_StreamsReloadErrorAndPreservesSavedTurn()
  {
    Host.Foundry.Expect(FoundryCall.Chat);
    const string id = "stale-chat";
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    await BlobService.CreateOrUpdateConversationAsync(id, new() { Preset = preset, Turns = [new() { Role = "user", Text = "Original" }] });
    await TableService.UpsertConversationAsync(new(AppFactory.Member, id, "Original title", 1m));
    var original = await TableService.GetConversationAsync(AppFactory.Member, id);
    TableStorage.Conversations.FailNextWrites(412);
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Continue", id: id);
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var stream = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    var error = Convert.ToBase64String("This conversation was updated elsewhere. Reload it and try again."u8);
    Assert.Contains($":::[error={error}]:::", stream);
    var saved = await BlobService.GetConversationAsync(id);
    Assert.Equal("Original", Assert.Single(saved.Turns).Text);
    Assert.Equal(original.ETag, (await TableService.GetConversationAsync(AppFactory.Member, id)).ETag);
  }

  [Fact]
  public async Task Chat_EmptyPrompt_ReturnsBadRequestWithoutSaving()
  {
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("");
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Empty(await TableService.GetConversationsAsync(AppFactory.Member, true));
  }

  [Theory]
  [InlineData(4, 1, true, "Too many files.")]
  [InlineData(1, 10485761, true, "File size exceeds 10 MB.")]
  [InlineData(1, 1, false, "File uploads are not allowed.")]
  [InlineData(1, 10485760, true, "Invalid preset name.")]
  public async Task Chat_UploadValidation_ReturnsApplicableError(int count, int size, bool allowUploads, string expected)
  {
    UserGroup.ConfigByGroupName[AppFactory.Group].AllowUploads = allowUploads;
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Check upload", "missing-preset");
    for (var i = 0; i < count; i++)
      form.Add(new ByteArrayContent(new byte[size]), "files", $"file-{i}");
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(expected, await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  public enum ModelOption { Web, File, Image }

  [Theory]
  [InlineData(ModelOption.Web, "Web search cost is not configured for this model.")]
  [InlineData(ModelOption.File, "File search cost is not configured for this model.")]
  [InlineData(ModelOption.Image, "Image model not supported.")]
  public async Task Chat_UnconfiguredModelOption_ReturnsSpecificError(ModelOption option, string expected)
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.WebSearch = option == ModelOption.Web;
    preset.VectorStore = option == ModelOption.File ? "test-vector-store" : null;
    preset.ImageModel = option == ModelOption.Image ? "missing-model" : null;
    UserGroup.Current.Models[preset.Model] = new() { Name = preset.Model };
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Check option");
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(expected, await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  public async Task Chat_AtOrAboveWeeklyLimit_ReturnsTooManyRequests(int excess)
  {
    var group = UserGroup.ConfigByGroupName[AppFactory.Group];
    await TableService.RecordSpendAsync(AppFactory.Member, group.UserMaxWeeklySpend + excess, AppFactory.Group);
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = Prompt("Hello");
    using var response = await client.PostAsync("/api/chat", form, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
  }

  private static MultipartFormDataContent Prompt(string text, string presetId = AppFactory.PresetId, string id = null)
  {
    var form = new MultipartFormDataContent { { new StringContent(text), "prompt" } };
    if (id is null)
      form.Add(new StringContent(presetId), "presetId");
    else
      form.Add(new StringContent(id), "id");
    return form;
  }

  [GeneratedRegex(@":::\[conversation=([A-Za-z0-9+/=]+)\]:::")]
  private static partial Regex ConversationMarkerRegex { get; }
}
