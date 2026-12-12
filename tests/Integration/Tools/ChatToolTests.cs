using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Tools;

[Trait("Category", "Integration")]
[Trait("Feature", "Tools")]
public partial class ChatToolTests(AppFactory host) : ApplicationTest(host)
{
  [Fact]
  public async Task Chat_RetiredModel_UsesReplacementAndIgnoresCitationsWithoutSearch()
  {
    var preset = new Preset { Model = "retired", ReasoningEffort = "low", Temperature = 0.5m };
    var handler = new ToolResponse(JsonNode.Parse("""
      [{"id":"msg","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Read this.","annotations":[
        {"type":"url_citation","url":"https://library.test/book","title":"Book","start_index":0,"end_index":4},
        {"type":"file_citation","file_id":"file-book","filename":"book.pdf","index":4}]}]}]
      """).AsArray());
    Host.Foundry.Tools = handler;

    var (stream, reply) = await ContinueAsync("legacy", preset, "Suggest a book");

    Assert.Equal("test-model", handler.ChatRequest["model"].GetValue<string>());
    Assert.Equal(0.5, handler.ChatRequest["temperature"].GetValue<double>());
    Assert.Equal("test-model", (await BlobService.GetConversationAsync("legacy")).Preset.Model);
    Assert.Equal("Read this.", reply.Text);
    Assert.Null(reply.Activities);
    Assert.Empty(ActivityEvents(stream));
  }

  private static Preset SearchPreset()
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.WebSearch = true;
    preset.VectorStore = "vs_library";
    UserGroup.Current.Models[preset.Model] = new()
    {
      Name = preset.Model, CostPer1KWebSearchCalls = 5m, CostPer1KFileSearchCalls = 8m
    };
    return preset;
  }

  [Fact]
  public async Task Chat_WebAndFileSearch_AssociatesDistinctCitationsAndChargesEachCall()
  {
    var preset = SearchPreset();
    var handler = new ToolResponse(JsonNode.Parse("""
      [
        {"id":"search-1","type":"web_search_call","status":"completed","action":{"type":"search","query":"guide","sources":[{"type":"url","url":"https://library.test/guide"}]}},
        {"id":"search-2","type":"web_search_call","status":"completed","action":{"type":"open_page","url":"https://library.test/archive"}},
        {"id":"files-1","type":"file_search_call","status":"completed","queries":["index"],"results":[{"file_id":"file-guide","filename":"guide.pdf","text":"Overview","score":1}]},
        {"id":"msg-1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Read the guide.","annotations":[
          {"type":"url_citation","url":"https://library.test/guide","title":"Library guide","start_index":0,"end_index":4},
          {"type":"url_citation","url":"https://library.test/guide","title":"Library guide","start_index":9,"end_index":14},
          {"type":"file_citation","file_id":"file-guide","filename":"guide.pdf","index":10},
          {"type":"file_citation","file_id":"file-guide","filename":"guide.pdf","index":12}]}]}
      ]
      """).AsArray());
    Host.Foundry.Tools = handler;

    var (stream, reply) = await ContinueAsync("search", preset, "Find the guide");

    var tools = handler.ChatRequest["tools"].AsArray();
    Assert.Contains(tools, tool => tool["type"].GetValue<string>() == "web_search");
    var fileTool = Assert.Single(tools, tool => tool["type"].GetValue<string>() == "file_search");
    Assert.Equal(preset.VectorStore, Assert.Single(fileTool["vector_store_ids"].AsArray()).GetValue<string>());
    Assert.Equal("Read the guide.", reply.Text);
    var web = Assert.Single(reply.Activities, item => item.Id == "search-1");
    var webSource = Assert.Single(web.Sources);
    Assert.Equal("Library guide", webSource.Title);
    Assert.Equal("https://library.test/guide", webSource.Uri);
    Assert.Null(Assert.Single(reply.Activities, item => item.Id == "search-2").Sources);
    var file = Assert.Single(reply.Activities, item => item.Id == "files-1");
    Assert.Equal("guide.pdf", Assert.Single(file.Sources).Filename);
    var sourceEvents = ActivityEvents(stream).Where(activity => activity["event"].GetValue<string>() == "sources").ToList();
    Assert.Equal(["search-1", "files-1"], sourceEvents.Select(activity => activity["id"].GetValue<string>()));
    Assert.All(sourceEvents, activity => Assert.Single(activity["sources"].AsArray()));
    Assert.Equal(0.018m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Fact]
  public async Task Chat_SearchProgressAndPartialResults_UsesMatchingOrMostRecentSourceAndIgnoresUnsafeLinks()
  {
    var preset = SearchPreset();
    var handler = new ToolResponse(JsonNode.Parse("""
      [
        {"id":"web","type":"web_search_call","status":"completed","action":{"type":"find_in_page","pattern":"price","url":"https://library.test/book"}},
        {"id":"files","type":"file_search_call","status":"completed","queries":["index"]},
        {"id":"recent","type":"web_search_call","status":"completed","action":{"type":"search","query":"price"}},
        {"id":"msg","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Price list.","annotations":[
          {"type":"url_citation","url":"https://library.test/book","title":"","start_index":0,"end_index":5},
          {"type":"url_citation","url":"https://library.test/list","title":"List","start_index":6,"end_index":10},
          {"type":"url_citation","url":"ftp://library.test/list","title":"Private","start_index":6,"end_index":10},
          {"type":"file_citation","file_id":"file-price","filename":"","index":1},
          {"type":"file_citation","file_id":"","filename":"list.pdf","index":2}]}]}
      ]
      """).AsArray());
    handler.StreamItem(0,
      new() { ["type"] = "response.web_search_call.in_progress" },
      new() { ["type"] = "response.web_search_call.searching", ["item_id"] = "web-alias" },
      new() { ["type"] = "response.web_search_call.completed" });
    handler.StreamItem(1,
      new() { ["type"] = "response.file_search_call.in_progress" },
      new() { ["type"] = "response.file_search_call.searching", ["item_id"] = "" },
      new() { ["type"] = "response.file_search_call.completed" });
    Host.Foundry.Tools = handler;

    var (stream, reply) = await ContinueAsync("progress", preset, "Find prices");

    Assert.Collection(reply.Activities,
      web => Assert.Equal("https://library.test/book", Assert.Single(web.Sources).Title),
      files => Assert.Equal(["file-price", "list.pdf"], files.Sources.Select(source => source.Filename)),
      recent => Assert.Equal("List", Assert.Single(recent.Sources).Title));
    var events = ActivityEvents(stream).ToList();
    Assert.Equal(["web", "files", "recent"], events.Select(item => item["id"].GetValue<string>()).Distinct());
    Assert.All(events.GroupBy(item => item["id"].GetValue<string>()), group =>
      Assert.Equal(["started", "completed", "sources"], group.Select(item => item["event"].GetValue<string>())));
  }

  [Fact]
  public async Task Chat_CitationsBeforeSearchResults_PrefersLastMatchingSearchOverLastSearch()
  {
    var preset = SearchPreset();
    var handler = new ToolResponse(JsonNode.Parse("""
      [
        {"id":"msg","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Price list.","annotations":[
          {"type":"url_citation","url":"http://library.test/book","title":"Book","start_index":0,"end_index":5},
          {"type":"url_citation","url":"https://library.test/list","title":"List","start_index":6,"end_index":10},
          {"type":"file_citation","file_id":"FILE-PRICE","filename":"price.pdf","index":1},
          {"type":"file_citation","file_id":"file-list","filename":"list.pdf","index":2}]}]},
        {"id":"web-1","type":"web_search_call","status":"completed","action":{"type":"open_page","url":"http://library.test/book"}},
        {"id":"web-2","type":"web_search_call","status":"completed","action":{"type":"open_page","url":"http://library.test/book"}},
        {"id":"web-3","type":"web_search_call","status":"completed","action":{"type":"search","query":"list"}},
        {"id":"file-1","type":"file_search_call","status":"completed","queries":["price"],"results":[{"file_id":"file-price","filename":"price.pdf","text":"Price","score":1}]},
        {"id":"file-2","type":"file_search_call","status":"completed","queries":["book"],"results":[{"file_id":"file-price","filename":"price.pdf","text":"Book","score":1}]},
        {"id":"file-3","type":"file_search_call","status":"completed","queries":["list"]}
      ]
      """).AsArray());
    Host.Foundry.Tools = handler;

    var (_, reply) = await ContinueAsync("early", preset, "Find prices");

    Assert.Collection(reply.Activities,
      first => Assert.Null(first.Sources),
      match => Assert.Equal("Book", Assert.Single(match.Sources).Title),
      fallback => Assert.Equal("List", Assert.Single(fallback.Sources).Title),
      first => Assert.Null(first.Sources),
      match => Assert.Equal("price.pdf", Assert.Single(match.Sources).Filename),
      fallback => Assert.Equal("list.pdf", Assert.Single(fallback.Sources).Filename));
  }

  [Fact]
  public async Task Chat_ReasoningDeltas_JoinsSummaryPartsWithoutRepeatingFinalSummary()
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    var handler = new ToolResponse(JsonNode.Parse("""
      [{"id":"rs","type":"reasoning","status":"completed","encrypted_content":"replay",
        "summary":[{"type":"summary_text","text":"Checked prices."},{"type":"summary_text","text":"Compared."}]}]
      """).AsArray());
    static JsonObject Delta(int index, string text) => new()
    {
      ["type"] = "response.reasoning_summary_text.delta", ["summary_index"] = index, ["delta"] = text
    };
    handler.StreamItem(0, Delta(0, "Checked"), Delta(0, " prices."), Delta(1, "Compared."));
    Host.Foundry.Tools = handler;

    var (stream, reply) = await ContinueAsync("reason", preset, "Compare prices");

    Assert.Equal("Checked prices.\n\nCompared.", Assert.Single(reply.Activities).Summary);
    var events = ActivityEvents(stream).ToList();
    Assert.Equal(["started", "summary_delta", "summary_delta", "summary_delta", "completed"],
      events.Select(item => item["event"].GetValue<string>()));
    Assert.Equal(["Checked", " prices.", "\n\nCompared."],
      events.Where(item => item["delta"] is not null).Select(item => item["delta"].GetValue<string>()));
  }

  [Theory]
  [InlineData("low", true)]
  [InlineData("medium", true)]
  [InlineData("none", false)]
  [InlineData("minimal", false)]
  public async Task Chat_ReasoningEffort_ControlsVisibleSummaryAndRetainsReplayToken(string effort, bool showsSummary)
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.ReasoningEffort = effort;
    var handler = new ToolResponse(JsonNode.Parse("""
      [{"id":"rs_test","type":"reasoning","status":"completed","encrypted_content":"opaque-test-token",
        "summary":[{"type":"summary_text","text":"Checked the catalogue."}]},
       {"id":"msg_test","type":"message","status":"completed","role":"assistant",
        "content":[{"type":"output_text","text":"Available.","annotations":[]}]}]
      """).AsArray());
    if (!showsSummary)
    {
      handler.StreamItem(0, new JsonObject
      {
        ["type"] = "response.reasoning_summary_text.delta", ["summary_index"] = 0, ["delta"] = "Checked the catalogue."
      });
    }
    Host.Foundry.Tools = handler;

    var (stream, reply) = await ContinueAsync("reason", preset, "Check availability");

    Assert.Equal(effort, handler.ChatRequest["reasoning"]["effort"].GetValue<string>());
    Assert.Equal(showsSummary ? "auto" : null, handler.ChatRequest["reasoning"]["summary"]?.GetValue<string>());
    Assert.Equal("Available.", reply.Text);
    Assert.Equal("opaque-test-token", Assert.Single(reply.EncryptedReasoningContent));
    var events = ActivityEvents(stream).ToList();
    if (showsSummary)
    {
      var activity = Assert.Single(reply.Activities);
      Assert.Equal("reasoning", activity.Kind);
      Assert.Equal("Checked the catalogue.", activity.Summary);
      Assert.Equal(["started", "summary_delta", "completed"], events.Select(item => item["event"].GetValue<string>()));
      Assert.All(events, item => Assert.Equal("rs_test", item["id"].GetValue<string>()));
      Assert.Equal(activity.Summary, events[1]["delta"].GetValue<string>());
    }
    else
    {
      Assert.Null(reply.Activities);
      Assert.Empty(events);
    }
  }

  [Theory]
  [InlineData(false, true, 34)]
  [InlineData(true, true, 61)]
  [InlineData(true, false, 22)]
  public async Task Chat_StreamedImage_ChargesApplicableInputCacheAndOutputRates(bool upload, bool imageRates, int millionths)
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.ImageModel = "image-test";
    UserGroup.Current.Models[preset.ImageModel] = new()
    {
      Name = preset.ImageModel, CostPer1MInputTokens = 2, CostPer1MCachedInputTokens = 1, CostPer1MOutputTokens = 3,
      CostPer1MImageInputTokens = imageRates ? 5 : null, CostPer1MImageCachedInputTokens = imageRates ? 4 : null,
      CostPer1MImageOutputTokens = imageRates ? 6 : null, CostPer1MCacheWriteTokens = imageRates ? 8 : null
    };
    var handler = new ToolResponse(JsonNode.Parse($$"""
      [{"type":"image_generation_call","id":"img","status":"completed","result":"{{ToolResponse.Png}}"}]
      """).AsArray())
    {
      InputTokenDetails = new() { ["cached_tokens"] = 4 }
    };
    if (imageRates) handler.InputTokenDetails["cache_write_tokens"] = 1;
    handler.StreamItem(0,
      new() { ["type"] = "response.image_generation_call.in_progress" },
      new() { ["type"] = "response.image_generation_call.generating" },
      new() { ["type"] = "response.image_generation_call.partial_image", ["partial_image_index"] = 0, ["partial_image_b64"] = "AQID" },
      new() { ["type"] = "response.image_generation_call.completed" });
    Host.Foundry.Tools = handler;

    var (stream, reply) = await ContinueAsync("image", preset, "Draw a bird", upload);

    Assert.Null(handler.ImageRequest);
    Assert.Equal(ToolResponse.Png, Assert.Single(reply.Images).Content);
    Assert.Contains($":::[image=image/png;{ToolResponse.Png}]:::", stream);
    Assert.DoesNotContain(":::[image=image/png;AQID]:::", stream);
    Assert.Equal("image_generation", Assert.Single(reply.Activities).Kind);
    Assert.Equal(["started", "completed"], ActivityEvents(stream).Select(item => item["event"].GetValue<string>()));
    // Ten inputs include four cache hits and, when priced separately, one cache write. Two outputs.
    Assert.Equal(millionths / 1_000_000m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Fact]
  public async Task Chat_ImageModelRemovedDuringGeneration_PersistsImageAndChargesOriginalRate()
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.ImageModel = "old-image";
    UserGroup.Current.Models[preset.ImageModel] = new() { Name = preset.ImageModel, CostPer1MImageOutputTokens = 3m };
    Host.Foundry.Tools = new ToolResponse(JsonNode.Parse("""
      [{"type":"function_call","id":"fc_draw","call_id":"call_draw","status":"completed",
        "name":"generate_image","arguments":"{\"prompt\":\"Draw a blue bird\"}"}]
      """).AsArray());
    Host.Foundry.Expect(FoundryCall.Image);
    Host.Foundry.BeforeReplyAsync = call => call == FoundryCall.Image ? BlobService.LoadConfigAsync() : Task.CompletedTask;

    var (_, reply) = await ContinueAsync("refresh", preset, "Make an illustration");

    Assert.DoesNotContain(preset.ImageModel, UserGroup.Current.Models.Keys);
    Assert.Equal(ToolResponse.Png, Assert.Single(reply.Images).Content);
    Assert.Equal(0.000015m, await TableService.GetSpendAsync(AppFactory.Member));
  }

  [Theory]
  [InlineData(true, 55)]
  [InlineData(false, 43)]
  public async Task Chat_ImageFunctionCall_StreamsAndStoresGeneratedImageAndBillsBothModels(bool imageRates, int millionths)
  {
    var preset = UserGroup.ConfigByGroupName[AppFactory.Group].PresetDictionary[AppFactory.PresetId];
    preset.ImageModel = "image-test";
    UserGroup.Current.Models[preset.Model] = new()
    {
      Name = preset.Model, CostPer1MInputTokens = 2m, CostPer1MOutputTokens = 3m
    };
    UserGroup.Current.Models[preset.ImageModel] = new()
    {
      Name = preset.ImageModel, CostPer1MInputTokens = 1m, CostPer1MOutputTokens = 1m,
      CostPer1MImageInputTokens = imageRates ? 2m : null, CostPer1MImageOutputTokens = imageRates ? 3m : null
    };
    var handler = new ToolResponse(JsonNode.Parse("""
      [{"type":"function_call","id":"fc_other","call_id":"call_other","status":"completed","name":"other","arguments":"{}"},
       {"type":"function_call","id":"fc_missing","call_id":"call_missing","status":"completed","name":"generate_image","arguments":"{}"},
       {"type":"function_call","id":"fc_blank","call_id":"call_blank","status":"completed","name":"generate_image","arguments":"{\"prompt\":\" \"}"},
       {"type":"function_call","id":"fc_draw","call_id":"call_draw","status":"completed",
        "name":"generate_image","arguments":"{\"prompt\":\"Draw a blue bird\"}"}]
      """).AsArray());
    Host.Foundry.Tools = handler;

    Host.Foundry.Expect(FoundryCall.Image);
    var (stream, reply) = await ContinueAsync("draw", preset, "Make an illustration");

    var tool = Assert.Single(handler.ChatRequest["tools"].AsArray());
    Assert.Equal("generate_image", tool["name"].GetValue<string>());
    Assert.Equal("Draw a blue bird", handler.ImageRequest["prompt"].GetValue<string>());
    Assert.Equal(preset.ImageModel, handler.ImageRequest["model"].GetValue<string>());
    var image = Assert.Single(reply.Images);
    Assert.Equal("image/png", image.Type);
    Assert.Equal(ToolResponse.Png, image.Content);
    Assert.Contains($":::[image=image/png;{ToolResponse.Png}]:::", stream);
    Assert.Equal("image_generation", Assert.Single(reply.Activities).Kind);
    // Text costs 26 millionths. Image generation adds 29 at image rates or 17 at text rates.
    Assert.Equal(millionths / 1_000_000m, await TableService.GetSpendAsync(AppFactory.Member));
    var metadata = await TableService.GetConversationAsync(AppFactory.Member, "draw");
    Assert.Equal(millionths / 1_000_000m, decimal.Parse(metadata.Cost, CultureInfo.InvariantCulture));
  }

  private static IEnumerable<JsonNode> ActivityEvents(string stream) =>
    ActivityMarkerRegex.Matches(stream)
      .Select(match => JsonNode.Parse(Convert.FromBase64String(match.Groups[1].Value)));

  private async Task<(string Stream, ConversationTurn Reply)> ContinueAsync(string id, Preset preset, string prompt, bool upload = false)
  {
    Host.Foundry.Expect(string.IsNullOrEmpty(preset.VectorStore) ? FoundryCall.Chat : FoundryCall.FileSearch);
    await BlobService.CreateOrUpdateConversationAsync(id, new() { Preset = preset });
    await TableService.UpsertConversationAsync(new(AppFactory.Member, id, "Tool conversation", 0m));
    using var client = await Host.ClientAsync(AppFactory.Member);
    using var form = new MultipartFormDataContent
    {
      { new StringContent(id), "id" }, { new StringContent(prompt), "prompt" }
    };
    var cancellation = TestContext.Current.CancellationToken;
    if (upload)
    {
      var image = new ByteArrayContent(Convert.FromBase64String(ToolResponse.Png));
      image.Headers.ContentType = new("image/png");
      form.Add(image, "files", "input.png");
    }
    using var response = await client.PostAsync("/api/chat", form, cancellation);
    var stream = await response.Content.ReadAsStringAsync(cancellation);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var saved = await BlobService.GetConversationAsync(id);
    return (stream, saved.Turns[^1]);
  }

  [GeneratedRegex(@":::\[activity=([A-Za-z0-9+/=]+)\]:::")]
  private static partial Regex ActivityMarkerRegex { get; }
}
