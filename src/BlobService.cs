using System.Net.Mail;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace OrgAI;

public static class BlobService
{
  private static BlobContainerClient _conversationsClient;
  private static BlobContainerClient _configClient;
  private static readonly SemaphoreSlim _configLock = new(1, 1);
  private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

  public static void Configure(string connectionString) => Configure(new BlobServiceClient(connectionString));

  public static void Configure(BlobServiceClient blobClient)
  {
    ArgumentNullException.ThrowIfNull(blobClient);
    _conversationsClient = blobClient.GetBlobContainerClient("conversations");
    _configClient = blobClient.GetBlobContainerClient("config");
  }

  public static async Task CreateOrUpdateConversationAsync(string conversationId, Conversation conversation)
  {
    ArgumentNullException.ThrowIfNull(conversationId);
    ArgumentNullException.ThrowIfNull(conversation);
    var contents = JsonSerializer.Serialize(conversation);
    var blob = _conversationsClient.GetBlobClient(conversationId);
    await blob.UploadAsync(new BinaryData(contents), overwrite: true);
  }

  public static async Task<Conversation> GetConversationAsync(string conversationId) => (await GetConversationSnapshotAsync(conversationId)).Conversation;

  public static async Task<ConversationSnapshot> GetConversationSnapshotAsync(string conversationId)
  {
    ArgumentNullException.ThrowIfNull(conversationId);
    var blob = _conversationsClient.GetBlobClient(conversationId);
    try
    {
      var response = await blob.DownloadContentAsync();
      var json = response.Value.Content.ToString();
      return new(JsonSerializer.Deserialize<Conversation>(json), response.Value.Details.ETag, response.Value.Content);
    }
    catch (RequestFailedException ex) when (ex.Status == 404)
    {
      throw new InvalidOperationException("Conversation not found", ex);
    }
  }

  public static async Task UpdateConversationAsync(string conversationId, Conversation conversation, ConversationSnapshot expectedSnapshot, Func<Task> updateMetadataAsync)
  {
    ArgumentNullException.ThrowIfNull(conversationId);
    ArgumentNullException.ThrowIfNull(conversation);
    ArgumentNullException.ThrowIfNull(expectedSnapshot);
    ArgumentNullException.ThrowIfNull(updateMetadataAsync);
    var contents = new BinaryData(JsonSerializer.Serialize(conversation));
    var blob = _conversationsClient.GetBlobClient(conversationId);
    var lease = blob.GetBlobLeaseClient();
    var leaseAcquired = false;
    try
    {
      await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: CancellationToken.None);
      leaseAcquired = true;
      var properties = await blob.GetPropertiesAsync(new BlobRequestConditions { LeaseId = lease.LeaseId }, CancellationToken.None);
      if (properties.Value.ETag != expectedSnapshot.ETag)
        throw new RequestFailedException(412, "The conversation was updated elsewhere.");

      var upload = await blob.UploadAsync(contents, new BlobUploadOptions
      {
        Conditions = new BlobRequestConditions { IfMatch = expectedSnapshot.ETag, LeaseId = lease.LeaseId }
      }, CancellationToken.None);
      try
      {
        await updateMetadataAsync();
      }
      catch (Exception metadataException)
      {
        try
        {
          await blob.UploadAsync(expectedSnapshot.Content, new BlobUploadOptions
          {
            Conditions = new BlobRequestConditions { IfMatch = upload.Value.ETag, LeaseId = lease.LeaseId }
          }, CancellationToken.None);
        }
        catch (Exception rollbackException)
        {
          throw new AggregateException("Failed to update conversation metadata and restore the previous conversation.", metadataException, rollbackException);
        }
        throw;
      }
    }
    finally
    {
      if (leaseAcquired)
      {
        try
        {
          await lease.ReleaseAsync(cancellationToken: CancellationToken.None);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
        }
      }
    }
  }

  public static async Task DeleteConversationAsync(string conversationId)
  {
    ArgumentNullException.ThrowIfNull(conversationId);
    var blob = _conversationsClient.GetBlobClient(conversationId);
    await blob.DeleteIfExistsAsync();
  }

  public static Task LoadConfigAsync() => RefreshConfigAsync(null);

  public static Task UpdateUsersAsync(string csvContent)
  {
    ArgumentNullException.ThrowIfNull(csvContent);
    return RefreshConfigAsync(csvContent);
  }

  private static async Task RefreshConfigAsync(string newUsers)
  {
    // Keep concurrent refreshes and imports in the same order in storage and in memory.
    await _configLock.WaitAsync();
    try
    {
      var blob = _configClient.GetBlobClient("users.csv");
      var csv = newUsers ?? (await blob.DownloadContentAsync()).Value.Content.ToString();
      var memberships = ReadMemberships(csv, isUpdate: newUsers is not null);
      var directory = await ReadDirectoryAsync(memberships);

      if (newUsers is not null)
        await blob.UploadAsync(new BinaryData(newUsers), overwrite: true);

      UserGroup.Current = directory;
    }
    finally
    {
      _configLock.Release();
    }
  }

  private static Dictionary<string, string> ReadMemberships(string csv, bool isUpdate)
  {
    var lines = csv.Trim().Split('\n');
    if (isUpdate)
    {
      var header = lines[0].ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries);
      if (header is not ["email", "usergroup" or "group"])
        throw new InvalidDataException("Expected an Email,UserGroup or Email,Group header.");
      if (lines.Length == 1)
        throw new InvalidDataException("CSV data must include at least one user.");
    }

    var memberships = new Dictionary<string, string>();
    for (var i = 1; i < lines.Length; i++)
    {
      var fields = lines[i].ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries);
      // Existing files may contain extra columns that older versions ignored.
      if (fields.Length < 2 || (isUpdate && (fields.Length > 2 || fields[1].Length == 0)))
        throw new InvalidDataException($"CSV row {i + 1} must contain an email and a user group.");
      var email = fields[0];
      if (isUpdate && (!TableService.IsValidRowKey(email) || !MailAddress.TryCreate(email, out var address) || address.Address != email))
        throw new InvalidDataException($"CSV row {i + 1} contains an invalid email.");
      if (!memberships.TryAdd(email, fields[1]))
        throw new InvalidDataException($"CSV row {i + 1} contains a duplicate email.");
    }
    return memberships;
  }

  private static async Task<GroupDirectory> ReadDirectoryAsync(Dictionary<string, string> memberships)
  {
    var groups = new Dictionary<string, UserGroup>();
    foreach (var userGroupName in memberships.Values.Distinct())
    {
      var blob = _configClient.GetBlobClient($"{userGroupName}.json");
      try
      {
        var response = await blob.DownloadContentAsync();
        var json = response.Value.Content.ToString();
        var userGroup = JsonSerializer.Deserialize<UserGroup>(json);
        userGroup.PresetDictionary = userGroup.Presets.ToDictionary(p => p.Id, p => p);
        if (userGroup.ShowPresetDetails)
        {
          userGroup.PresetJson = JsonSerializer.Serialize(userGroup.Presets);
        }
        else
        {
          var redactedPresets = userGroup.Presets
            .Select(preset => new Preset
            {
              Id = preset.Id,
              Title = preset.Title,
              Category = preset.Category,
              Introduction = preset.Introduction,
              MaxTurns = preset.MaxTurns,
              Voice = preset.Voice
            })
            .ToList();
          userGroup.PresetJson = JsonSerializer.Serialize(redactedPresets);
        }
        userGroup.StopCommands ??= [];
        userGroup.StopCommands.Add(new StopCommand
        {
          Token = Api.FlagToken,
          Message = "# This conversation has been flagged for review.\n\n" +
            "Our system detected content that may violate our usage policies. Please ensure that all conversations remain respectful and appropriate, avoiding sensitive topics."
        });

        groups[userGroupName] = userGroup;
      }
      catch (RequestFailedException ex) when (ex.Status == 404)
      {
        throw new InvalidOperationException($"User group '{userGroupName}' not found", ex);
      }
    }
    var reviewers = groups
      .SelectMany(g => g.Value.Reviewers, (g, r) => new { ReviewerEmail = r, GroupName = g.Key })
      .ToLookup(o => o.ReviewerEmail, o => o.GroupName, StringComparer.OrdinalIgnoreCase);

    var modelsData = await _configClient.GetBlobClient("models.json").DownloadContentAsync();
    var models = JsonSerializer.Deserialize<List<OpenAIModelConfig>>(modelsData.Value.Content.ToString(), _jsonOptions)
      .ToDictionary(m => m.Name);
    return new GroupDirectory(memberships, groups, reviewers, models);
  }
}

public record ConversationSnapshot(Conversation Conversation, ETag ETag, BinaryData Content);
