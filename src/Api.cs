using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Azure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenAI;
using OpenAI.Images;
using OpenAI.Responses;

namespace OrgAI;

public static class Api
{
  public const string FlagToken = "[FLAG]";
  public const string FlagIcon = "\uD83D\uDEA9";
  private const string GenerateImageToolName = "generate_image";

  private static OpenAIClient CreateClient(Uri endpoint, PipelineTransport transport)
  {
    var options = new OpenAIClientOptions { NetworkTimeout = TimeSpan.FromMinutes(10), Endpoint = endpoint };
    if (transport is not null) options.Transport = transport;
    return new OpenAIClient(new ApiKeyCredential(OpenAIConfig.Instance.AIFoundryApiKey), options);
  }

  public static Uri GetFoundryOpenAIEndpoint(string configuredEndpoint)
  {
    const string cognitiveServicesHostSuffix = ".cognitiveservices.azure.com";
    var endpoint = new Uri(configuredEndpoint.TrimEnd('/'));
    var endpointBuilder = new UriBuilder(endpoint) { Path = string.Empty, Query = string.Empty };
    if (!endpoint.Host.EndsWith(cognitiveServicesHostSuffix, StringComparison.OrdinalIgnoreCase)) return endpointBuilder.Uri;

    var resourceName = endpoint.Host[..^cognitiveServicesHostSuffix.Length];
    endpointBuilder.Host = $"{resourceName}.openai.azure.com";
    return endpointBuilder.Uri;
  }

  public static void MapApiPaths(this WebApplication app)
  {
    var transport = app.Services.GetService<PipelineTransport>();
    var endpoint = GetFoundryOpenAIEndpoint(OpenAIConfig.Instance.AIFoundryEndpoint);
    var aiClient = CreateClient(new Uri(endpoint, "/openai/v1/"), transport);
    var projectEndpoint = OpenAIConfig.Instance.AIFoundryProjectEndpoint;
    var fileSearchClient = string.IsNullOrWhiteSpace(projectEndpoint) ? null :
      CreateClient(new Uri($"{projectEndpoint.TrimEnd('/')}/openai/v1/"), transport).GetResponsesClient();

    var group = app.MapGroup("/api").RequireAuthorization().DisableCookieRedirect().ValidateAntiforgery();

    group.MapPost("/chat", async ([FromForm] string id, [FromForm] string presetId, [FromForm] string prompt, [FromForm] IFormFileCollection files, HttpContext context) =>
    {
      var userEmail = context.User.Identity.Name;
      var directory = UserGroup.Current;
      if (!directory.TryGetUserGroup(userEmail, out var userGroupName, out var userGroup)) return Results.Forbid();
      var isReviewer = directory.IsReviewer(userEmail, userGroupName);
      var isFirstTurn = string.IsNullOrEmpty(id);

      if (string.IsNullOrEmpty(prompt)) return Results.BadRequest("Prompt cannot be empty.");
      if (files is not null && files.Count > 3) return Results.BadRequest("Too many files.");
      if (files is not null && files.Any(file => file.Length > 10 * 1024 * 1024)) return Results.BadRequest("File size exceeds 10 MB.");
      if ((files?.Count ?? 0) > 0 && !userGroup.AllowUploads) return Results.BadRequest("File uploads are not allowed.");

      var spend = await TableService.GetSpendAsync(userEmail);
      if (spend >= userGroup.UserMaxWeeklySpend) return Results.StatusCode(429);

      Conversation conversation = null;
      ConversationEntity conversationEntity = null;
      ConversationSnapshot conversationSnapshot = null;

      if (isFirstTurn)
      {
        if (string.IsNullOrEmpty(presetId) || !userGroup.PresetDictionary.TryGetValue(presetId, out var preset))
        {
          return Results.BadRequest("Invalid preset name.");
        }
        if (preset.Instructions.Contains("[RANDOM_10_ABCD]", StringComparison.OrdinalIgnoreCase))
        {
          preset = JsonSerializer.Deserialize<Preset>(JsonSerializer.Serialize(preset));
          var randomString = string.Join(", ", Enumerable.Range(0, 10).Select(_ => new[] { 'a', 'b', 'c', 'd' }[Random.Shared.Next(4)]));
          preset.Instructions = preset.Instructions.Replace("[RANDOM_10_ABCD]", randomString, StringComparison.OrdinalIgnoreCase);
        }

        conversation = new Conversation { Preset = preset };
        id = Guid.NewGuid().ToString();
      }
      else
      {
        conversationEntity = await TableService.TryGetConversationAsync(userEmail, id);
        if (conversationEntity is null) return Results.NotFound("Conversation not found.");
        conversationSnapshot = await BlobService.GetConversationSnapshotAsync(id);
        conversation = conversationSnapshot.Conversation;
        if (conversation.Turns.Any(o => o.Role == "assistant" && o.Text == FlagToken))
        {
          return Results.BadRequest("Cannot continue a conversation that has been flagged.");
        }
      }
      var maxTurns = conversation.Preset.MaxTurns.GetValueOrDefault();
      if (string.IsNullOrEmpty(conversation.Preset.Voice) && maxTurns > 0 && conversation.Turns.Count(o => o.Role == "user") >= maxTurns)
      {
        return Results.BadRequest("Maximum conversation turns reached.");
      }
      if (!directory.Models.TryGetValue(conversation.Preset.Model, out var model))
      {
        model = directory.Models.Values.First();
        conversation.Preset.Model = model.Name;
      }
      if (conversation.Preset.WebSearch && model.CostPer1KWebSearchCalls is null)
      {
        return Results.BadRequest("Web search cost is not configured for this model.");
      }
      var vectorStore = conversation.Preset.VectorStore;
      var useFileSearch = !string.IsNullOrWhiteSpace(vectorStore);
      if (useFileSearch && model.CostPer1KFileSearchCalls is null)
      {
        return Results.BadRequest("File search cost is not configured for this model.");
      }
      var imageModel = string.IsNullOrWhiteSpace(conversation.Preset.ImageModel) ? null : directory.Models.GetValueOrDefault(conversation.Preset.ImageModel);
      if (!string.IsNullOrWhiteSpace(conversation.Preset.ImageModel) && imageModel is null)
      {
        return Results.BadRequest("Image model not supported.");
      }

      Task<SummaryResponse> summaryTask = null;
      if (isFirstTurn)
      {
        var preset = conversation.Preset;
        var titleModel = directory.Models[OpenAIConfig.Instance.TitleSummarisationModel];
        summaryTask = SummariseAsync(aiClient, titleModel, string.IsNullOrEmpty(preset.Introduction) ? null : preset.Title, prompt, id);
      }

      var userTurn = new ConversationTurn
      {
        Role = "user",
        Text = prompt,
        Timestamp = DateTime.UtcNow
      };
      if (files is not null)
      {
        foreach (var file in files)
        {
          using var stream = new MemoryStream();
          await file.CopyToAsync(stream);
          var base64Content = Convert.ToBase64String(stream.ToArray());
          if (file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
          {
            userTurn.Images ??= [];
            userTurn.Images.Add(new ConversationTurnImage { Content = base64Content, Type = file.ContentType });
          }
          else
          {
            userTurn.Files ??= [];
            userTurn.Files.Add(new ConversationTurnFile { Content = base64Content, Filename = file.FileName, Type = file.ContentType });
          }
        }
      }
      conversation.Turns.Add(userTurn);

      var chatClient = (useFileSearch ? fileSearchClient : null) ?? aiClient.GetResponsesClient();
      var chatOptions = new CreateResponseOptions
      {
        Model = model.Name,
        EndUserId = id,
        Temperature = conversation.Preset.Temperature is null ? null : Convert.ToSingle(conversation.Preset.Temperature, CultureInfo.InvariantCulture),
        StoredOutputEnabled = false,
        StreamingEnabled = true
      };
      var reasoningEffort = conversation.Preset.ReasoningEffort;
      var showReasoningSummary = reasoningEffort is not ("none" or "minimal");
      if (!string.IsNullOrWhiteSpace(reasoningEffort))
      {
        chatOptions.ReasoningOptions = new() { ReasoningEffortLevel = reasoningEffort };
        if (showReasoningSummary)
          chatOptions.ReasoningOptions.ReasoningSummaryVerbosity = ResponseReasoningSummaryVerbosity.Auto;
      }
      chatOptions.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
      if (conversation.Preset.WebSearch)
      {
        chatOptions.IncludedProperties.Add(IncludedResponseProperty.WebSearchCallActionSources);
        chatOptions.Tools.Add(ResponseTool.CreateWebSearchTool());
      }
      if (useFileSearch)
      {
        chatOptions.IncludedProperties.Add(IncludedResponseProperty.FileSearchCallResults);
        chatOptions.Tools.Add(ResponseTool.CreateFileSearchTool(vectorStoreIds: [vectorStore]));
      }
      if (!string.IsNullOrWhiteSpace(conversation.Preset.ImageModel))
      {
        chatOptions.Tools.Add(ResponseTool.CreateFunctionTool(
          GenerateImageToolName,
          BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "prompt": {
                  "type": "string",
                  "description": "A detailed prompt describing the image to generate."
                }
              },
              "required": ["prompt"],
              "additionalProperties": false
            }
            """),
          true,
          $"Generate an image using {conversation.Preset.ImageModel}."));
      }

      if (!string.IsNullOrEmpty(conversation.Preset.Instructions))
        chatOptions.InputItems.Add(ResponseItem.CreateDeveloperMessageItem(conversation.Preset.Instructions));
      foreach (var responseItem in conversation.AsResponseItems())
        chatOptions.InputItems.Add(responseItem);

      return Results.Stream(async outputStream =>
      {
        var ct = context.RequestAborted;
        using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(10));
        using var upstreamCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatTask = heartbeat.WaitForNextTickAsync(ct).AsTask();
        var responseStreamTask = chatClient.CreateResponseStreamingAsync(chatOptions, cancellationToken: upstreamCancellation.Token);
        try
        {
          while (await Task.WhenAny(responseStreamTask, heartbeatTask) == heartbeatTask)
            await StreamHeartbeatAsync();
        }
        catch
        {
          try
          {
            await upstreamCancellation.CancelAsync();
            await using var abandonedStream = await responseStreamTask;
          }
          catch
          {
            // Preserve the heartbeat failure if upstream cleanup also fails.
          }
          throw;
        }

        await using var responseStream = await responseStreamTask;
        var responseEnumerator = ((IAsyncEnumerable<StreamingResponseUpdate>)responseStream).GetAsyncEnumerator(ct);
        var nextUpdateTask = responseEnumerator.MoveNextAsync().AsTask();
        var activities = new List<TrackedActivity>();
        var activitiesById = new Dictionary<string, TrackedActivity>();

        while (!ct.IsCancellationRequested)
        {
          var completedTask = await Task.WhenAny(heartbeatTask, nextUpdateTask);

          if (completedTask == heartbeatTask)
          {
            await StreamHeartbeatAsync();
            continue;
          }

          if (!await nextUpdateTask) break;

          switch (responseEnumerator.Current)
          {
            case StreamingResponseOutputTextDeltaUpdate text:
              await StreamTextDeltaAsync(text.Delta);
              break;
            case StreamingResponseReasoningSummaryTextDeltaUpdate summary when showReasoningSummary:
              var reasoning = await StartActivityAsync(summary.ItemId, "reasoning", summary.OutputIndex);
              var summaryDelta = reasoning.SummaryIndex is not null && reasoning.SummaryIndex != summary.SummaryIndex && !string.IsNullOrEmpty(reasoning.Activity.Summary)
                ? $"\n\n{summary.Delta}"
                : summary.Delta;
              reasoning.SummaryIndex = summary.SummaryIndex;
              reasoning.Activity.Summary += summaryDelta;
              await StreamActivityAsync(new { @event = "summary_delta", id = reasoning.Activity.Id, delta = summaryDelta });
              break;
            case StreamingResponseOutputItemAddedUpdate item when showReasoningSummary && item.Item is ReasoningResponseItem reasoningItem:
              await StartActivityAsync(reasoningItem.Id, "reasoning", item.OutputIndex);
              break;
            case StreamingResponseOutputItemAddedUpdate item when item.Item is WebSearchCallResponseItem webSearchItem:
              await StartActivityAsync(webSearchItem.Id, "web_search", item.OutputIndex);
              break;
            case StreamingResponseOutputItemAddedUpdate item when item.Item is FileSearchCallResponseItem fileSearchItem:
              await StartActivityAsync(fileSearchItem.Id, "file_search", item.OutputIndex);
              break;
            case StreamingResponseOutputItemAddedUpdate item when item.Item is ImageGenerationCallResponseItem imageItem:
              await StartActivityAsync(imageItem.Id, "image_generation", item.OutputIndex);
              break;
            case StreamingResponseOutputItemDoneUpdate item when showReasoningSummary && item.Item is ReasoningResponseItem:
              await CompleteActivityAsync(item.Item.Id, "reasoning", item.OutputIndex);
              break;
            case StreamingResponseOutputItemDoneUpdate item when item.Item is WebSearchCallResponseItem:
              await CompleteActivityAsync(item.Item.Id, "web_search", item.OutputIndex);
              break;
            case StreamingResponseOutputItemDoneUpdate item when item.Item is FileSearchCallResponseItem:
              await CompleteActivityAsync(item.Item.Id, "file_search", item.OutputIndex);
              break;
            case StreamingResponseOutputItemDoneUpdate item when item.Item is ImageGenerationCallResponseItem:
              await CompleteActivityAsync(item.Item.Id, "image_generation", item.OutputIndex);
              break;
            case StreamingResponseFileSearchCallSearchingUpdate fileSearch:
              await StartActivityAsync(fileSearch.ItemId, "file_search", fileSearch.OutputIndex);
              break;
            case StreamingResponseFileSearchCallInProgressUpdate fileSearchProgress:
              await StartActivityAsync(fileSearchProgress.ItemId, "file_search", fileSearchProgress.OutputIndex);
              break;
            case StreamingResponseFileSearchCallCompletedUpdate fileSearchCompleted:
              await CompleteActivityAsync(fileSearchCompleted.ItemId, "file_search", fileSearchCompleted.OutputIndex);
              break;
            case StreamingResponseWebSearchCallInProgressUpdate webSearch:
              await StartActivityAsync(webSearch.ItemId, "web_search", webSearch.OutputIndex);
              break;
            case StreamingResponseWebSearchCallSearchingUpdate webSearchSearching:
              await StartActivityAsync(webSearchSearching.ItemId, "web_search", webSearchSearching.OutputIndex);
              break;
            case StreamingResponseWebSearchCallCompletedUpdate webSearchCompleted:
              await CompleteActivityAsync(webSearchCompleted.ItemId, "web_search", webSearchCompleted.OutputIndex);
              break;
            case StreamingResponseImageGenerationCallInProgressUpdate imageProgress:
              await StartActivityAsync(imageProgress.ItemId, "image_generation", imageProgress.OutputIndex);
              break;
            case StreamingResponseImageGenerationCallGeneratingUpdate imageGenerating:
              await StartActivityAsync(imageGenerating.ItemId, "image_generation", imageGenerating.OutputIndex);
              break;
            case StreamingResponseImageGenerationCallPartialImageUpdate partialImage:
              await StartActivityAsync(partialImage.ItemId, "image_generation", partialImage.OutputIndex);
              break;
            case StreamingResponseImageGenerationCallCompletedUpdate imageCompleted:
              await CompleteActivityAsync(imageCompleted.ItemId, "image_generation", imageCompleted.OutputIndex);
              break;
            case StreamingResponseFailedUpdate failed:
              await StreamErrorAsync(failed.Response.Error?.Message ?? "The response failed.");
              return;
            case StreamingResponseCompletedUpdate completion:
              await FinishStreamAsync(completion.Response);
              return;
            case StreamingResponseIncompleteUpdate filtered:
              await FinishStreamAsync(filtered.Response, FlagToken);
              return;
            default:
              break;
          }

          nextUpdateTask = responseEnumerator.MoveNextAsync().AsTask();
        }

        if (!ct.IsCancellationRequested)
          await StreamErrorAsync("The response ended unexpectedly.");

        async Task StreamHeartbeatAsync()
        {
          await heartbeatTask;
          await StreamText(":::[heartbeat]:::");
          heartbeatTask = heartbeat.WaitForNextTickAsync(ct).AsTask();
        }

        async Task StreamText(string text)
        {
          await outputStream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
          await outputStream.FlushAsync(ct);
        }

        async Task StreamActivityAsync(object activityEvent)
        {
          var json = JsonSerializer.SerializeToUtf8Bytes(activityEvent);
          await StreamText($":::[activity={Convert.ToBase64String(json)}]:::");
        }

        async Task StreamTextDeltaAsync(string text)
        {
          var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
          await StreamText($":::[text={encoded}]:::");
        }

        async Task StreamErrorAsync(string error)
        {
          var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(error));
          await StreamText($":::[error={encoded}]:::");
        }

        async Task<TrackedActivity> StartActivityAsync(string activityId, string kind, int outputIndex)
        {
          var fallbackId = $"{kind}-{outputIndex}";
          activityId = string.IsNullOrWhiteSpace(activityId) ? fallbackId : activityId;
          if (activitiesById.TryGetValue(activityId, out var existing)) return existing;
          existing = activities.FirstOrDefault(o => o.Activity.Kind == kind && o.OutputIndex == outputIndex);
          if (existing is not null)
          {
            activitiesById[activityId] = existing;
            activitiesById[fallbackId] = existing;
            return existing;
          }

          var activity = new TrackedActivity(activityId, kind, outputIndex);
          activities.Add(activity);
          activitiesById.Add(activityId, activity);
          activitiesById[fallbackId] = activity;
          await StreamActivityAsync(new { @event = "started", id = activityId, kind });
          return activity;
        }

        async Task<TrackedActivity> CompleteActivityAsync(string activityId, string kind, int outputIndex)
        {
          var activity = await StartActivityAsync(activityId, kind, outputIndex);
          if (activity.Completed) return activity;

          activity.Stopwatch.Stop();
          activity.Activity.DurationMs = activity.Stopwatch.ElapsedMilliseconds;
          activity.Completed = true;
          await StreamActivityAsync(new { @event = "completed", id = activity.Activity.Id, durationMs = activity.Activity.DurationMs });
          return activity;
        }

        async Task FinishStreamAsync(ResponseResult response, string textOverride = null)
        {
          var manualImageCost = 0m;
          var text = textOverride ?? response.GetOutputText();
          var images = textOverride is null ? GetGeneratedImages(response) : [];
          if (textOverride is null && imageModel is not null)
          {
            foreach (var entry in response.OutputItems.Select((item, index) => (Item: item, Index: index)))
            {
              if (entry.Item is not FunctionCallResponseItem function || function.FunctionName != GenerateImageToolName) continue;
              using var document = JsonDocument.Parse(function.FunctionArguments);
              if (!document.RootElement.TryGetProperty("prompt", out var promptElement)) continue;
              var imagePrompt = promptElement.GetString();
              if (string.IsNullOrWhiteSpace(imagePrompt)) continue;

              var imageActivity = await StartActivityAsync(function.Id ?? function.CallId, "image_generation", entry.Index);
              var generatedImage = await GenerateImageAsync(aiClient, imageModel, imagePrompt, id, ct);
              await CompleteActivityAsync(imageActivity.Activity.Id, "image_generation", entry.Index);
              images.Add(generatedImage.Image);
              manualImageCost += generatedImage.Cost;
            }
          }

          for (var outputIndex = 0; outputIndex < response.OutputItems.Count; outputIndex++)
          {
            switch (response.OutputItems[outputIndex])
            {
              case ReasoningResponseItem reasoningItem when showReasoningSummary:
                var reasoningActivity = await StartActivityAsync(reasoningItem.Id, "reasoning", outputIndex);
                if (string.IsNullOrEmpty(reasoningActivity.Activity.Summary))
                {
                  var summary = string.Join("\n\n", reasoningItem.SummaryParts
                    .OfType<ReasoningSummaryTextPart>()
                    .Select(o => o.Text)
                    .Where(o => !string.IsNullOrWhiteSpace(o)));
                  if (!string.IsNullOrWhiteSpace(summary))
                  {
                    reasoningActivity.Activity.Summary = summary;
                    await StreamActivityAsync(new { @event = "summary_delta", id = reasoningActivity.Activity.Id, delta = summary });
                  }
                }
                await CompleteActivityAsync(reasoningActivity.Activity.Id, "reasoning", outputIndex);
                break;
              case WebSearchCallResponseItem webSearchItem:
                var webSearchActivity = await CompleteActivityAsync(webSearchItem.Id, "web_search", outputIndex);
                switch (webSearchItem.Action)
                {
                  case WebSearchSearchAction searchAction:
                    foreach (var source in (searchAction.Sources ?? []).OfType<WebSearchActionUriSource>())
                      if (source.Uri is not null) webSearchActivity.WebSourceUris.Add(source.Uri.AbsoluteUri);
                    break;
                  case WebSearchOpenPageAction openPageAction when openPageAction.Uri is not null:
                    webSearchActivity.WebSourceUris.Add(openPageAction.Uri.AbsoluteUri);
                    break;
                  case WebSearchFindInPageAction findInPageAction when findInPageAction.Uri is not null:
                    webSearchActivity.WebSourceUris.Add(findInPageAction.Uri.AbsoluteUri);
                    break;
                }
                break;
              case FileSearchCallResponseItem fileSearchItem:
                var fileSearchActivity = await CompleteActivityAsync(fileSearchItem.Id, "file_search", outputIndex);
                foreach (var result in fileSearchItem.Results ?? [])
                  if (!string.IsNullOrWhiteSpace(result.FileId)) fileSearchActivity.FileIds.Add(result.FileId);
                break;
              case ImageGenerationCallResponseItem imageItem:
                await CompleteActivityAsync(imageItem.Id, "image_generation", outputIndex);
                break;
            }
          }

          if (textOverride is null)
          {
            var uriCitations = new List<(UriCitationMessageAnnotation Citation, int OutputIndex)>();
            var fileCitations = new List<(FileCitationMessageAnnotation Citation, int OutputIndex)>();
            for (var outputIndex = 0; outputIndex < response.OutputItems.Count; outputIndex++)
            {
              if (response.OutputItems[outputIndex] is not MessageResponseItem message) continue;
              foreach (var annotation in (message.Content ?? []).SelectMany(content => content.OutputTextAnnotations ?? []))
              {
                if (annotation is UriCitationMessageAnnotation uriCitation)
                  uriCitations.Add((uriCitation, outputIndex));
                else if (annotation is FileCitationMessageAnnotation fileCitation)
                  fileCitations.Add((fileCitation, outputIndex));
              }
            }

            foreach (var (citation, outputIndex) in uriCitations
              .Where(o => o.Citation.Uri is not null && o.Citation.Uri.Scheme is "http" or "https"))
            {
              var uri = citation.Uri.AbsoluteUri;
              var matches = activities
                .Where(o => o.Activity.Kind == "web_search" && o.WebSourceUris.Contains(uri))
                .OrderBy(o => o.OutputIndex)
                .ToList();
              var activity = matches.LastOrDefault(o => o.OutputIndex < outputIndex)
                ?? matches.LastOrDefault()
                ?? activities.Where(o => o.Activity.Kind == "web_search" && o.OutputIndex < outputIndex).MaxBy(o => o.OutputIndex)
                ?? activities.LastOrDefault(o => o.Activity.Kind == "web_search");
              if (activity is null) continue;
              var title = string.IsNullOrWhiteSpace(citation.Title) ? uri : citation.Title;
              activity.AddSource(uri, new ConversationActivitySource { Title = title, Uri = uri });
            }

            foreach (var (citation, outputIndex) in fileCitations)
            {
              var matches = activities
                .Where(o => o.Activity.Kind == "file_search" && o.FileIds.Contains(citation.FileId))
                .OrderBy(o => o.OutputIndex)
                .ToList();
              var activity = matches.LastOrDefault(o => o.OutputIndex < outputIndex)
                ?? matches.LastOrDefault()
                ?? activities.Where(o => o.Activity.Kind == "file_search" && o.OutputIndex < outputIndex).MaxBy(o => o.OutputIndex)
                ?? activities.LastOrDefault(o => o.Activity.Kind == "file_search");
              if (activity is null) continue;
              var filename = string.IsNullOrWhiteSpace(citation.Filename) ? citation.FileId : citation.Filename;
              var sourceKey = string.IsNullOrWhiteSpace(citation.FileId) ? filename : citation.FileId;
              activity.AddSource(sourceKey, new ConversationActivitySource { Title = filename, Filename = filename });
            }

            foreach (var activity in activities.Where(o => (o.Activity.Sources?.Count ?? 0) > 0))
              await StreamActivityAsync(new { @event = "sources", id = activity.Activity.Id, sources = activity.Activity.Sources });
          }

          foreach (var image in images)
          {
            await StreamText($":::[image={image.Type};{image.Content}]:::");
          }
          var reasoningItems = response.OutputItems.OfType<ReasoningResponseItem>().ToList();
          var encryptedReasoningContent = reasoningItems
            .Select(o => o.EncryptedContent)
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .ToList();
          conversation.Turns.Add(new()
          {
            Role = "assistant",
            Text = text,
            Images = images.Count > 0 ? images : null,
            EncryptedReasoningContent = encryptedReasoningContent.Count > 0 ? encryptedReasoningContent : null,
            Activities = activities.Count > 0 ? activities.Select(o => o.Activity).ToList() : null
          });
          var responseCost = manualImageCost == 0 && images.Count > 0
            ? CalculateImageCost(imageModel, response.Usage, (userTurn.Images?.Count ?? 0) > 0)
            : CalculateCost(model, response.Usage, CountWebSearchCalls(response), CountFileSearchCalls(response));
          var cost = manualImageCost + responseCost;
          if (isFirstTurn)
          {
            string title;
            if (text == FlagToken)
            {
              title = $"{FlagIcon} Content flagged";
            }
            else
            {
              var summaryResponse = await summaryTask;
              cost += summaryResponse.Cost;
              title = summaryResponse.Title;
            }
            conversationEntity = new ConversationEntity(userEmail, id, title, cost);
          }
          else
          {
            var existingCost = decimal.Parse(conversationEntity.Cost, CultureInfo.InvariantCulture);
            conversationEntity.Cost = (existingCost + cost).ToString(CultureInfo.InvariantCulture);
            if (text == FlagToken)
            {
              conversationEntity.Title = $"{FlagIcon} {conversationEntity.Title}";
            }
          }
          var spend = await TableService.RecordSpendAsync(userEmail, cost, userGroupName);
          ct.ThrowIfCancellationRequested();

          Task updateBlobTask;
          if (isFirstTurn)
          {
            updateBlobTask = BlobService.CreateOrUpdateConversationAsync(id, conversation);
          }
          else
          {
            try
            {
              await BlobService.UpdateConversationAsync(id, conversation, conversationSnapshot,
                () => TableService.UpdateConversationAsync(conversationEntity));
            }
            catch (RequestFailedException ex) when (ex.Status is 409 or 412)
            {
              await StreamErrorAsync("This conversation was updated elsewhere. Reload it and try again.");
              return;
            }
            updateBlobTask = Task.CompletedTask;
          }

          var updateEntityTask = isFirstTurn
            ? TableService.UpsertConversationAsync(conversationEntity)
            : Task.CompletedTask;
          var reviewTask = isReviewer
            ? Task.CompletedTask
            : TableService.UpsertReviewEntityAsync(conversationEntity, userGroupName);
          await Task.WhenAll(updateBlobTask, updateEntityTask, reviewTask);
          var spendLimitReached = spend >= userGroup.UserMaxWeeklySpend;

          if (isFirstTurn)
          {
            var conversationEvent = JsonSerializer.SerializeToUtf8Bytes(new { id, title = conversationEntity.Title });
            await outputStream.WriteAsync(Encoding.UTF8.GetBytes($":::[conversation={Convert.ToBase64String(conversationEvent)}]:::"));
          }
          if (text == FlagToken)
          {
            await outputStream.WriteAsync(Encoding.UTF8.GetBytes($":::[flagged]:::"));
          }
          if (spendLimitReached)
          {
            await outputStream.WriteAsync(Encoding.UTF8.GetBytes($":::[spend_limit_reached]:::"));
          }
          await outputStream.FlushAsync();
        }
      }, "text/plain; charset=utf-8");
    });

    group.MapGet("/conversations/{id}", async (string id, HttpContext context) =>
    {
      var userEmail = context.User.Identity.Name;
      if (!await TableService.ConversationExistsAsync(userEmail, id)) return Results.NotFound();
      var conversation = await BlobService.GetConversationAsync(id);
      return Results.Ok(conversation);
    });

    group.MapGet("/conversations/{group}/{id}", async (string group, string id, HttpContext context) =>
    {
      var userEmail = context.User.Identity.Name;
      if (!UserGroup.Current.IsReviewer(userEmail, group)) return Results.Forbid();
      var tableTask = TableService.ReviewExistsAsync(group, id);
      var blobTask = BlobService.GetConversationAsync(id);
      var entityExists = await tableTask;
      if (!entityExists) return Results.NotFound();
      var conversation = await blobTask;
      return Results.Ok(conversation);
    });

    group.MapDelete("/conversations/{id}", async (string id, HttpContext context) =>
    {
      var userEmail = context.User.Identity.Name;
      var directory = UserGroup.Current;
      if (!directory.Memberships.TryGetValue(userEmail, out var userGroupName)) return Results.Forbid();
      var conversationEntity = await TableService.TryGetConversationAsync(userEmail, id);
      if (conversationEntity is null) return Results.NotFound("Conversation not found.");
      if (directory.IsReviewer(userEmail, userGroupName))
      {
        await TableService.DeleteConversationAsync(userEmail, id);
        await BlobService.DeleteConversationAsync(id);
      }
      else
      {
        conversationEntity.IsDeleted = true;
        await TableService.UpsertConversationAsync(conversationEntity);
      }
      return Results.NoContent();
    });

    group.MapPost("/conversations/{group}/{id}/resolve", async (string group, string id, HttpContext context) =>
    {
      var userEmail = context.User.Identity.Name;
      if (!UserGroup.Current.IsReviewer(userEmail, group)) return Results.Forbid();
      await TableService.DeleteReviewEntityAsync(group, id);
      return Results.NoContent();
    });

    group.MapGet("/refresh", async (HttpContext context) =>
    {
      if (!UserGroup.Current.IsReviewer(context.User.Identity.Name)) return Results.Forbid();
      await BlobService.LoadConfigAsync();
      return Results.Content("Refreshed presets.", "text/plain");
    });

    group.MapGet("/token", async ([FromQuery] string presetId, HttpContext context, IHttpClientFactory httpClientFactory) =>
    {
      var userEmail = context.User.Identity.Name;
      var directory = UserGroup.Current;
      if (!directory.TryGetUserGroup(userEmail, out _, out var userGroup)) return Results.Forbid();

      var spend = await TableService.GetSpendAsync(userEmail);
      if (spend >= userGroup.UserMaxWeeklySpend) return Results.StatusCode(429);

      if (string.IsNullOrEmpty(presetId) || !userGroup.PresetDictionary.TryGetValue(presetId, out var preset))
      {
        return Results.BadRequest("Invalid preset name.");
      }
      if (!directory.Models.ContainsKey(OpenAIConfig.TranscriptionModelName)) return Results.StatusCode(503);

      var client = httpClientFactory.CreateClient("OpenAI");
      client.DefaultRequestHeaders.Add("api-key", OpenAIConfig.Instance.AIFoundryApiKey);
      var request = new RealtimeSessionRequest
      {
        Session = new()
        {
          Model = preset.Model,
          Instructions = preset.Instructions,
          Reasoning = string.IsNullOrWhiteSpace(preset.ReasoningEffort) ? null : new() { Effort = preset.ReasoningEffort },
          Audio = new() { Output = new() { Voice = preset.Voice } }
        }
      };
      var response = await client.PostAsJsonAsync("/openai/v1/realtime/client_secrets", request);
      var json = await response.Content.ReadAsStringAsync();
      if (!response.IsSuccessStatusCode) return Results.Content(json, "application/json", statusCode: (int)response.StatusCode);

      var tokenResponse = JsonNode.Parse(json)?.AsObject();
      if (tokenResponse is null) return Results.Content(json, "application/json");

      tokenResponse["realtime_endpoint"] = new Uri(client.BaseAddress, "/openai/v1/realtime/calls?webrtcfilter=on").ToString();
      return Results.Json(tokenResponse);
    });

    group.MapPost("/record", async ([FromBody] RealtimeConversationEntry entry, HttpContext context) =>
    {
      var userEmail = context.User.Identity.Name;
      var directory = UserGroup.Current;
      if (!directory.TryGetUserGroup(userEmail, out var userGroupName, out var userGroup)) return Results.Forbid();

      if (entry is null) return Results.BadRequest("Entry cannot be null.");
      if (!directory.Models.TryGetValue(OpenAIConfig.TranscriptionModelName, out var transcriptionModel)) return Results.StatusCode(503);
      var isFirstTurn = string.IsNullOrEmpty(entry.CurrentChatId);

      string id = null;
      string title = null;
      decimal cost;
      ConversationEntity conversationEntity = null;
      Conversation conversation = null;
      ConversationSnapshot conversationSnapshot = null;
      if (isFirstTurn)
      {
        id = Guid.NewGuid().ToString();
        if (string.IsNullOrEmpty(entry.PresetId) || !userGroup.PresetDictionary.TryGetValue(entry.PresetId, out var preset))
        {
          return Results.BadRequest("Invalid preset name.");
        }
        if (!directory.Models.TryGetValue(preset.Model, out var model))
        {
          return Results.BadRequest("Model not supported.");
        }
        cost = CalculateSpeechCost(model, transcriptionModel, entry);

        var titleModel = directory.Models[OpenAIConfig.Instance.TitleSummarisationModel];
        var summaryResponse = await SummariseAsync(aiClient, titleModel, null, entry.UserTranscript, id);
        cost += summaryResponse.Cost;
        title = summaryResponse.Title;

        conversationEntity = new ConversationEntity(userEmail, id, title, cost);
        conversation = new Conversation { Preset = preset };
      }
      else
      {
        id = entry.CurrentChatId;
        conversationEntity = await TableService.TryGetConversationAsync(userEmail, id);
        if (conversationEntity is null) return Results.NotFound("Conversation not found.");
        conversationSnapshot = await BlobService.GetConversationSnapshotAsync(id);
        conversation = conversationSnapshot.Conversation;
        if (!directory.Models.TryGetValue(conversation.Preset.Model, out var model))
        {
          model = directory.Models.Values.First();
          conversation.Preset.Model = model.Name;
        }
        cost = CalculateSpeechCost(model, transcriptionModel, entry);
        var existingCost = decimal.Parse(conversationEntity.Cost, CultureInfo.InvariantCulture);
        conversationEntity.Cost = (existingCost + cost).ToString(CultureInfo.InvariantCulture);
      }

      conversation.Turns.Add(new ConversationTurn { Role = "user", Text = entry.UserTranscript, Timestamp = DateTime.UtcNow });
      conversation.Turns.Add(new ConversationTurn { Role = "assistant", Text = entry.AssistantTranscript, Timestamp = DateTime.UtcNow });
      var spend = await TableService.RecordSpendAsync(userEmail, cost, userGroupName);
      context.RequestAborted.ThrowIfCancellationRequested();
      if (isFirstTurn)
      {
        await Task.WhenAll(
          BlobService.CreateOrUpdateConversationAsync(id, conversation),
          TableService.UpsertConversationAsync(conversationEntity));
      }
      else
      {
        try
        {
          await BlobService.UpdateConversationAsync(id, conversation, conversationSnapshot,
            () => TableService.UpdateConversationAsync(conversationEntity));
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
          return Results.Conflict("This conversation was updated elsewhere. Reload it and try again.");
        }
      }

      return Results.Ok(new ChatResponse
      {
        Id = isFirstTurn ? id : null,
        Title = isFirstTurn ? title : null,
        SpendLimitReached = spend >= userGroup.UserMaxWeeklySpend,
        Content = conversation.Turns[^1]
      });
    });

    app.MapPut("/api/users", [AllowAnonymous] async (HttpContext context) =>
    {
      if (string.IsNullOrEmpty(Organisation.Instance.SyncApiKey)) return Results.Conflict("A sync API key is not configured.");
      if (!context.Request.Headers.TryGetValue("X-Api-Key", out var apiKey) || apiKey != Organisation.Instance.SyncApiKey) return Results.Unauthorized();
      if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
          !string.Equals(contentType.MediaType, "text/csv", StringComparison.OrdinalIgnoreCase))
      {
        return Results.BadRequest("Content type must be text/csv.");
      }
      using var reader = new StreamReader(context.Request.Body);
      var csvData = await reader.ReadToEndAsync();
      if (string.IsNullOrWhiteSpace(csvData)) return Results.BadRequest("CSV data cannot be empty.");
      try
      {
        await BlobService.UpdateUsersAsync(csvData);
      }
      catch (InvalidDataException ex)
      {
        return Results.BadRequest(ex.Message);
      }
      catch (InvalidOperationException ex) when (ex.InnerException is RequestFailedException { Status: 404 })
      {
        return Results.BadRequest(ex.Message);
      }
      return Results.NoContent();
    });
  }

  private static async Task<SummaryResponse> SummariseAsync(OpenAIClient aiClient, OpenAIModelConfig model, string presetTitle, string prompt, string id)
  {
    var summaryClient = aiClient.GetResponsesClient();
    var summaryOptions = new CreateResponseOptions
    {
      Model = model.Name,
      EndUserId = id,
      ReasoningOptions = new() { ReasoningEffortLevel = ResponseReasoningEffortLevel.Low },
      StoredOutputEnabled = false
    };
    summaryOptions.InputItems.Add(ResponseItem.CreateDeveloperMessageItem("""
      The user will post a prompt. Do NOT respond to the prompt.
      **Summarise it as succinctly as possible, in 3 words or less, for use as a conversation title in the UI.**
      The first word MUST start with a capital letter, and then use sentence case. Do not use punctuation. Prefer short words.
      Try to capture the full context of the query, not just the task category.
      Only respond with the plaintext title (3 words or less) and nothing else (no introduction or conclusion).
      """));
    var summaryPrompt = string.IsNullOrEmpty(presetTitle) ? prompt : $"{presetTitle}: {prompt}";
    summaryOptions.InputItems.Add(ResponseItem.CreateUserMessageItem(summaryPrompt));
    summaryOptions.Patch.Set("$.prompt_cache_options.mode"u8, "explicit");
    var summaryResponse = await summaryClient.CreateResponseAsync(summaryOptions);
    return new SummaryResponse
    {
      Title = string.Join(' ', summaryResponse.Value.GetOutputText().Split(' ', 5, StringSplitOptions.RemoveEmptyEntries).Take(4)).Trim('*'),
      Cost = CalculateCost(model, summaryResponse.Value.Usage)
    };
  }

  private static int CountWebSearchCalls(ResponseResult response) => response.OutputItems.OfType<WebSearchCallResponseItem>().Count();

  private static int CountFileSearchCalls(ResponseResult response) => response.OutputItems.OfType<FileSearchCallResponseItem>().Count();

  private static List<ConversationTurnImage> GetGeneratedImages(ResponseResult response)
  {
    return response.OutputItems
      .OfType<ImageGenerationCallResponseItem>()
      .Where(item => item.ImageResultBytes is not null)
      .Select(item => new ConversationTurnImage
      {
        Type = "image/png",
        Content = Convert.ToBase64String(item.ImageResultBytes.ToArray())
      })
      .ToList();
  }

  private static async Task<GeneratedConversationImage> GenerateImageAsync(OpenAIClient aiClient, OpenAIModelConfig model, string prompt, string endUserId, CancellationToken ct)
  {
    var imageResponse = await aiClient.GetImageClient(model.Name).GenerateImageAsync(prompt, new() { EndUserId = endUserId, Quality = GeneratedImageQuality.LowQuality }, ct);
    var image = imageResponse.Value;
    return new(new ConversationTurnImage { Type = "image/png", Content = Convert.ToBase64String(image.ImageBytes.ToArray()) },
      CalculateImageCost(model, GetGeneratedImageUsage(imageResponse.GetRawResponse().Content)));
  }

  private static GeneratedImageUsage GetGeneratedImageUsage(BinaryData content)
  {
    using var document = JsonDocument.Parse(content.ToMemory());
    var usage = document.RootElement.GetProperty("usage");
    var inputDetails = usage.GetProperty("input_tokens_details");

    return new()
    {
      InputTokenDetails = new()
      {
        ImageTokenCount = inputDetails.GetProperty("image_tokens").GetInt32(),
        TextTokenCount = inputDetails.GetProperty("text_tokens").GetInt32()
      },
      OutputTokenCount = usage.GetProperty("output_tokens").GetInt32()
    };
  }

  private static decimal CalculateCost(OpenAIModelConfig model, ResponseTokenUsage usage, int webSearchCallCount = 0, int fileSearchCallCount = 0)
  {
#if DEBUG
    return 0;
#else
    var cacheWriteTokenCount = usage.InputTokenDetails.Patch.TryGetValue("$.cache_write_tokens"u8, out int value) ? value : 0;
    return ((usage.InputTokenCount - usage.InputTokenDetails.CachedTokenCount - cacheWriteTokenCount) * model.CostPer1MInputTokens / 1_000_000m) +
           (usage.InputTokenDetails.CachedTokenCount * model.CostPer1MCachedInputTokens / 1_000_000m) +
           (cacheWriteTokenCount * (model.CostPer1MCacheWriteTokens ?? model.CostPer1MInputTokens) / 1_000_000m) +
           (usage.OutputTokenCount * model.CostPer1MOutputTokens / 1_000_000m) +
           (webSearchCallCount * (model.CostPer1KWebSearchCalls ?? 0) / 1_000m) +
           (fileSearchCallCount * (model.CostPer1KFileSearchCalls ?? 0) / 1_000m);
#endif
  }

  private static decimal CalculateImageCost(OpenAIModelConfig model, ResponseTokenUsage usage, bool hasInputImage)
  {
#if DEBUG
    return 0;
#else
    var inputCost = hasInputImage ? model.CostPer1MImageInputTokens ?? model.CostPer1MInputTokens : model.CostPer1MInputTokens;
    var cachedInputCost = hasInputImage ? model.CostPer1MImageCachedInputTokens ?? model.CostPer1MCachedInputTokens : model.CostPer1MCachedInputTokens;
    var cacheWriteTokenCount = usage.InputTokenDetails.Patch.TryGetValue("$.cache_write_tokens"u8, out int value) ? value : 0;
    var outputCost = model.CostPer1MImageOutputTokens ?? model.CostPer1MOutputTokens;
    return ((usage.InputTokenCount - usage.InputTokenDetails.CachedTokenCount - cacheWriteTokenCount) * inputCost / 1_000_000m) +
           (usage.InputTokenDetails.CachedTokenCount * cachedInputCost / 1_000_000m) +
           (cacheWriteTokenCount * (model.CostPer1MCacheWriteTokens ?? inputCost) / 1_000_000m) +
           (usage.OutputTokenCount * outputCost / 1_000_000m);
#endif
  }

  private static decimal CalculateImageCost(OpenAIModelConfig model, GeneratedImageUsage usage) =>
#if DEBUG
    0;
#else
    (usage.InputTokenDetails.TextTokenCount * model.CostPer1MInputTokens / 1_000_000m) +
           (usage.InputTokenDetails.ImageTokenCount * (model.CostPer1MImageInputTokens ?? model.CostPer1MInputTokens) / 1_000_000m) +
           (usage.OutputTokenCount * (model.CostPer1MImageOutputTokens ?? model.CostPer1MOutputTokens) / 1_000_000m);
#endif

  private static decimal CalculateSpeechCost(OpenAIModelConfig model, OpenAIModelConfig transcriptionModel, RealtimeConversationEntry entry) =>
#if DEBUG
    0;
#else
    (entry.InputTextTokens * model.CostPer1MInputTokens / 1_000_000m) +
           (entry.InputAudioTokens * (model.CostPer1MAudioInputTokens ?? 0) / 1_000_000m) +
           (entry.OutputTextTokens * model.CostPer1MOutputTokens / 1_000_000m) +
           (entry.OutputAudioTokens * (model.CostPer1MAudioOutputTokens ?? 0) / 1_000_000m) +
           (entry.CachedInputTextTokens * model.CostPer1MCachedInputTokens / 1_000_000m) +
           (entry.CachedInputAudioTokens * (model.CostPer1MAudioCachedInputTokens ?? model.CostPer1MCachedInputTokens) / 1_000_000m) +
           (entry.TranscriptionInputTextTokens * transcriptionModel.CostPer1MInputTokens / 1_000_000m) +
           (entry.TranscriptionInputAudioTokens * (transcriptionModel.CostPer1MAudioInputTokens ?? 0) / 1_000_000m) +
           (entry.TranscriptionOutputTokens * transcriptionModel.CostPer1MOutputTokens / 1_000_000m);
#endif

  private record GeneratedConversationImage(ConversationTurnImage Image, decimal Cost);

  private class TrackedActivity
  {
    public TrackedActivity(string id, string kind, int outputIndex)
    {
      Activity = new() { Id = id, Kind = kind };
      OutputIndex = outputIndex;
    }

    public ConversationActivity Activity { get; }
    public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();
    public int OutputIndex { get; }
    public int? SummaryIndex { get; set; }
    public bool Completed { get; set; }
    public HashSet<string> WebSourceUris { get; } = new(StringComparer.Ordinal);
    public HashSet<string> FileIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> SourceKeys { get; } = new(StringComparer.Ordinal);

    public void AddSource(string key, ConversationActivitySource source)
    {
      if (string.IsNullOrWhiteSpace(key) || !SourceKeys.Add(key)) return;
      Activity.Sources ??= [];
      Activity.Sources.Add(source);
    }
  }

  private class GeneratedImageUsage
  {
    public GeneratedImageInputTokenDetails InputTokenDetails { get; set; }
    public int OutputTokenCount { get; set; }
  }

  private class GeneratedImageInputTokenDetails
  {
    public int ImageTokenCount { get; set; }
    public int TextTokenCount { get; set; }
  }
}

public class ChatResponse
{
  [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string Id { get; set; }
  [JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string Title { get; set; }
  [JsonPropertyName("spendLimitReached")]
  public bool SpendLimitReached { get; set; }
  [JsonPropertyName("content")]
  public ConversationTurn Content { get; set; }
}

public class SummaryResponse
{
  public string Title { get; set; }
  public decimal Cost { get; set; }
}
