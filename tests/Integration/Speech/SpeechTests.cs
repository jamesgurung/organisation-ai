using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Speech;

[Trait("Category", "Integration")]
[Trait("Feature", "Speech")]
public class SpeechTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData("high")]
  [InlineData(null)]
  public async Task Token_ConfiguredPreset_SendsSessionOptionsAndReturnsCallEndpoint(string effort)
  {
    Host.Foundry.Expect(FoundryCall.Session);
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.Instructions = "Speak clearly";
    preset.Voice = "alloy";
    preset.ReasoningEffort = effort;
    UserGroup.Current.Models[OpenAIConfig.TranscriptionModelName] = new() { Name = OpenAIConfig.TranscriptionModelName };
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);
    using var response = await client.GetAsync($"/api/token?presetId={AppFactory.PresetId}", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var result = await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken);
    Assert.Equal("ephemeral-token", result["value"].GetValue<string>());
    Assert.Equal("https://foundry.test.invalid/openai/v1/realtime/calls?webrtcfilter=on", result["realtime_endpoint"].GetValue<string>());
    Assert.Equal(OpenAIConfig.Instance.AIFoundryApiKey, Host.Foundry.LastSessionApiKey);
    var session = Host.Foundry.LastSession;
    Assert.Equal(preset.Model, session["model"].GetValue<string>());
    Assert.Equal("Speak clearly", session["instructions"].GetValue<string>());
    Assert.Equal("alloy", session["audio"]["output"]["voice"].GetValue<string>());
    Assert.Equal(effort, session["reasoning"]?["effort"]?.GetValue<string>());
  }

  [Fact]
  public async Task Token_NullProviderResult_ForwardsNullWithoutAddingCallEndpoint()
  {
    Host.Foundry.Expect(FoundryCall.Session);
    UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId].Instructions = "Null token";
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);

    using var response = await client.GetAsync($"/api/token?presetId={AppFactory.PresetId}", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType);
    Assert.Equal("null", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task Token_ProviderUnavailable_ForwardsStatusAndJsonError()
  {
    Host.Foundry.Expect(FoundryCall.Session);
    UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId].Instructions = "Busy upstream";
    UserGroup.Current.Models[OpenAIConfig.TranscriptionModelName] = new() { Name = OpenAIConfig.TranscriptionModelName };
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);
    using var response = await client.GetAsync($"/api/token?presetId={AppFactory.PresetId}", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType);
    var result = await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken);
    Assert.Equal("overloaded", result["error"].GetValue<string>());
    Assert.False(result.ContainsKey("realtime_endpoint"));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Token_WeeklyLimitMet_RejectsTokenEvenForUnknownPreset(bool unknownPreset)
  {
    var limit = UserGroup.ConfigByGroupName[AppFactory.Group].UserMaxWeeklySpend;
    await TableService.RecordSpendAsync(AppFactory.Member, limit, AppFactory.Group);
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: false);
    using var response = await client.GetAsync($"/api/token?presetId={(unknownPreset ? "missing" : AppFactory.PresetId)}", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
  }

  [Theory]
  [InlineData("token")]
  [InlineData("record")]
  public async Task StartSession_UnknownPreset_RejectsRequest(string action)
  {
    UserGroup.Current.Models[OpenAIConfig.TranscriptionModelName] = new() { Name = OpenAIConfig.TranscriptionModelName };
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: action == "record");
    using var response = action == "token"
      ? await client.GetAsync("/api/token?presetId=missing", TestContext.Current.CancellationToken)
      : await client.PostAsJsonAsync("/api/record", new { presetId = "missing" }, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Invalid preset name.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  [Theory]
  [InlineData("token")]
  [InlineData("record")]
  public async Task StartSession_MissingTranscriptionModel_ReturnsUnavailable(string action)
  {
    UserGroup.Current.Models.Remove(OpenAIConfig.TranscriptionModelName);
    using var client = await Host.ClientAsync(AppFactory.Member, antiforgery: action == "record");
    using var response = action == "token"
      ? await client.GetAsync($"/api/token?presetId={AppFactory.PresetId}", TestContext.Current.CancellationToken)
      : await client.PostAsJsonAsync("/api/record", new { presetId = AppFactory.PresetId }, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
  }

  [Fact]
  public async Task Record_UnsupportedVoiceModel_ReturnsValidationError()
  {
    UserGroup.Current.Models[OpenAIConfig.TranscriptionModelName] = new() { Name = OpenAIConfig.TranscriptionModelName };
    UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId].Model = "missing";
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var response = await client.PostAsJsonAsync("/api/record", new { presetId = AppFactory.PresetId }, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Model not supported.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Record_MissingOrDeletedConversation_ReturnsNotFoundWithoutCharging(bool deleted)
  {
    const string id = "unavailable";
    if (deleted)
      await TableService.UpsertConversationAsync(new ConversationEntity(AppFactory.Member, id, "Old chat", 0) { IsDeleted = true });
    using var client = await Host.ClientAsync(AppFactory.Member);
    var entry = new { currentChatId = id, userTranscript = "Continue", assistantTranscript = "Answer" };

    using var response = await client.PostAsJsonAsync("/api/record", entry, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    Assert.Equal("Conversation not found.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
    Assert.Equal(0m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Fact]
  public async Task Record_RetiredModel_UsesReplacementPricesAndPersistsReplacement()
  {
    const string id = "retired";
    var preset = new Preset { Model = "retired", Voice = "alloy" };
    await BlobService.CreateOrUpdateConversationAsync(id, new() { Preset = preset });
    await TableService.UpsertConversationAsync(new(AppFactory.Member, id, "Previous title", 1m));
    UserGroup.Current.Models["test-model"] = new()
    {
      Name = "test-model", CostPer1MCachedInputTokens = 3m, CostPer1MOutputTokens = 5m
    };
    var entry = new RealtimeConversationEntry
    {
      CurrentChatId = id, UserTranscript = "Question", AssistantTranscript = "Answer",
      CachedInputAudioTokens = 4, OutputTextTokens = 2
    };
    using var client = await Host.ClientAsync(AppFactory.Member);

    using var response = await client.PostAsJsonAsync("/api/record", entry, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("test-model", (await BlobService.GetConversationAsync(id)).Preset.Model);
    Assert.Equal(0.000022m, await TableService.GetSpendAsync(AppFactory.Member));
    var metadata = await TableService.GetConversationAsync(AppFactory.Member, id);
    Assert.Equal(1.000022m, decimal.Parse(metadata.Cost, CultureInfo.InvariantCulture));
  }

  [Fact]
  public async Task Record_StaleConversation_ReturnsConflictAndPreservesSavedTurn()
  {
    const string id = "stale-speech";
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    await BlobService.CreateOrUpdateConversationAsync(id, new() { Preset = preset, Turns = [new() { Role = "user", Text = "Original" }] });
    await TableService.UpsertConversationAsync(new(AppFactory.Member, id, "Original title", 1m));
    var original = await TableService.GetConversationAsync(AppFactory.Member, id);
    TableStorage.Conversations.FailNextWrites(412);
    using var client = await Host.ClientAsync(AppFactory.Member);
    var entry = new { currentChatId = id, userTranscript = "Continue", assistantTranscript = "New answer" };
    using var response = await client.PostAsJsonAsync("/api/record", entry, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Equal("This conversation was updated elsewhere. Reload it and try again.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
    var saved = await BlobService.GetConversationAsync(id);
    Assert.Equal("Original", Assert.Single(saved.Turns).Text);
    Assert.Equal(original.ETag, (await TableService.GetConversationAsync(AppFactory.Member, id)).ETag);
  }

  [Fact]
  public async Task Record_FirstAndFollowingTurn_AppendsTranscriptsAndChargesBothTurns()
  {
    Host.Foundry.Expect(FoundryCall.Title);
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    UserGroup.Current.Models[preset.Model] = new()
    {
      Name = preset.Model, CostPer1MInputTokens = 1, CostPer1MAudioInputTokens = 2, CostPer1MCachedInputTokens = 3,
      CostPer1MAudioCachedInputTokens = 4, CostPer1MOutputTokens = 5, CostPer1MAudioOutputTokens = 6
    };
    UserGroup.Current.Models[OpenAIConfig.TranscriptionModelName] = new()
    {
      Name = OpenAIConfig.TranscriptionModelName, CostPer1MInputTokens = 7, CostPer1MAudioInputTokens = 8, CostPer1MOutputTokens = 9
    };
    OpenAIConfig.Instance.TitleSummarisationModel = "summary";
    UserGroup.Current.Models["summary"] = new() { Name = "summary", CostPer1MOutputTokens = 10 };
    var entry = new RealtimeConversationEntry
    {
      PresetId = AppFactory.PresetId, UserTranscript = "First question", AssistantTranscript = "First answer",
      InputTextTokens = 1, InputAudioTokens = 2, CachedInputTextTokens = 3, CachedInputAudioTokens = 4,
      OutputTextTokens = 5, OutputAudioTokens = 6, TranscriptionInputTextTokens = 7,
      TranscriptionInputAudioTokens = 8, TranscriptionOutputTokens = 9
    };
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var response = await client.PostAsJsonAsync("/api/record", entry, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var first = await response.Content.ReadFromJsonAsync<ChatResponse>(TestContext.Current.CancellationToken);
    Assert.True(Guid.TryParse(first.Id, out _));
    Assert.Equal("Test title", first.Title);
    Assert.Equal("First answer", first.Content.Text);
    Assert.False(first.SpendLimitReached);
    // Speech costs 285 millionths per turn. The first turn also incurs 200 for the title.
    Assert.Equal(0.000485m, await TableService.GetSpendAsync(AppFactory.Member));

    entry.CurrentChatId = first.Id;
    entry.UserTranscript = "Next question";
    entry.AssistantTranscript = "Next answer";
    using var continuation = await client.PostAsJsonAsync("/api/record", entry, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.OK, continuation.StatusCode);
    var second = await continuation.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken);
    Assert.False(second.ContainsKey("id"));
    Assert.False(second.ContainsKey("title"));
    Assert.Equal("Next answer", second["content"]["text"].GetValue<string>());
    var conversation = await BlobService.GetConversationAsync(first.Id);
    Assert.Equal(["First question", "First answer", "Next question", "Next answer"], conversation.Turns.Select(turn => turn.Text));
    Assert.Equal(["user", "assistant", "user", "assistant"], conversation.Turns.Select(turn => turn.Role));
    var entity = await TableService.GetConversationAsync(AppFactory.Member, first.Id);
    Assert.Equal(0.000770m, decimal.Parse(entity.Cost, CultureInfo.InvariantCulture));
    Assert.Equal(0.000770m, await TableService.GetSpendAsync(AppFactory.Member));
  }
}
