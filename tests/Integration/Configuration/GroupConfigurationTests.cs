using System.Text.Json;
using Azure;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Configuration;

[Trait("Category", "Integration")]
[Trait("Feature", "Configuration")]
[Trait("Infrastructure", "InProcess")]
public class GroupConfigurationTests : ApplicationTest
{
  protected override ValueTask SetUpAsync()
  {
    Blobs.SetConfig("users.csv", "Email,UserGroup\r\n Teacher@Example.test , STAFF \r\n Learner@example.test ,Students\r\n");
    Blobs.SetConfig("models.json", """[{"name":"model-one","costPer1MInputTokens":1.25}]""");
    Blobs.SetConfig("staff.json", """{"presets":[],"reviewers":["reviewer@example.test"]}""");
    Blobs.SetConfig("students.json", """{"presets":[],"reviewers":["Reviewer@Example.test"]}""");
    return ValueTask.CompletedTask;
  }

  [Fact]
  public async Task LoadConfig_MixedCaseMembership_NormalisesUsersAndCombinesReviewerGroups()
  {
    await BlobService.LoadConfigAsync();

    Assert.Equal("staff", UserGroup.GroupNameByUserEmail["teacher@example.test"]);
    Assert.Equal("students", UserGroup.GroupNameByUserEmail["learner@example.test"]);
    Assert.Equal(["staff", "students"], UserGroup.GroupNamesByReviewerEmail["REVIEWER@EXAMPLE.TEST"].Order());
    Assert.Equal(1.25m, UserGroup.Current.Models["model-one"].CostPer1MInputTokens);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task LoadConfig_PresetDetailVisibility_ControlsClientFieldsAndPreservesServerInstructions(bool showDetails)
  {
    var group = new UserGroup
    {
      ShowPresetDetails = showDetails,
      Reviewers = [],
      StopCommands = [new() { Token = "STOP", Message = "Custom stop" }],
      Presets = [new()
      {
        Id = "tutor", Title = "Tutor", Category = "Study", Introduction = "Welcome", MaxTurns = 3, Voice = "alloy",
        Instructions = "Private instructions", Model = "model-one", ReasoningEffort = "low",
        Temperature = 0.5m, ImageModel = "image-model", VectorStore = "vector-id", WebSearch = true
      }]
    };
    Blobs.SetConfig("students.json", JsonSerializer.Serialize(group));

    await BlobService.LoadConfigAsync();

    var loaded = UserGroup.ConfigByGroupName["students"];
    var preset = loaded.PresetDictionary["tutor"];
    Assert.Equal("Private instructions", preset.Instructions);
    Assert.Equal("model-one", preset.Model);
    Assert.Collection(loaded.StopCommands,
      first => Assert.Equal("STOP", first.Token),
      second => Assert.Equal(Api.FlagToken, second.Token));
    using var json = JsonDocument.Parse(loaded.PresetJson);
    var visible = Assert.Single(json.RootElement.EnumerateArray());
    Assert.Equal("tutor", visible.GetProperty("id").GetString());
    Assert.Equal("Tutor", visible.GetProperty("title").GetString());
    Assert.Equal("Study", visible.GetProperty("category").GetString());
    Assert.Equal("Welcome", visible.GetProperty("introduction").GetString());
    Assert.Equal(3, visible.GetProperty("maxTurns").GetInt32());
    Assert.Equal("alloy", visible.GetProperty("voice").GetString());
    foreach (var name in new[] { "instructions", "model", "imageModel", "reasoningEffort", "temperature", "vectorStore", "webSearch" })
      Assert.Equal(showDetails, visible.TryGetProperty(name, out _));
  }

  [Fact]
  public async Task LoadConfig_NoCustomStopCommands_InstallsDefaultFlagMessage()
  {
    await BlobService.LoadConfigAsync();

    var stop = Assert.Single(UserGroup.ConfigByGroupName["staff"].StopCommands);
    Assert.Equal(Api.FlagToken, stop.Token);
    Assert.Contains("flagged for review", stop.Message);
  }

  [Fact]
  public async Task LoadConfig_StoredRosterWithExtraColumns_LoadsExistingMembership()
  {
    Blobs.SetConfig("users.csv", "Email,UserGroup,Notes\nteacher@example.test,staff,legacy");

    await BlobService.LoadConfigAsync();

    Assert.Equal("staff", UserGroup.GroupNameByUserEmail["teacher@example.test"]);
  }

  [Fact]
  public async Task LoadConfig_StoredHeaderOnlyRoster_LoadsWithoutMembershipOrReviewerAccess()
  {
    Blobs.SetConfig("users.csv", "Email,UserGroup\n");

    await BlobService.LoadConfigAsync();

    Assert.Empty(UserGroup.GroupNameByUserEmail);
    Assert.Empty(UserGroup.ConfigByGroupName);
    Assert.Empty(UserGroup.GroupNamesByReviewerEmail);
  }

  [Fact]
  public async Task UpdateUsers_StorageUnavailable_DoesNotActivateNewPermissions()
  {
    await BlobService.LoadConfigAsync();
    Blobs.SetConfig("staff.json", """{"presets":[],"reviewers":["new@example.test"]}""");
    Blobs.FailNextUserUpload();

    await Assert.ThrowsAsync<RequestFailedException>(() => BlobService.UpdateUsersAsync("Email,UserGroup\nnew@example.test,staff"));

    Assert.Equal(["learner@example.test", "teacher@example.test"], UserGroup.GroupNameByUserEmail.Keys.Order());
    Assert.Equal(["staff", "students"], UserGroup.GroupNamesByReviewerEmail["reviewer@example.test"].Order());
    Assert.Empty(UserGroup.GroupNamesByReviewerEmail["new@example.test"]);
  }

  [Fact]
  public async Task UpdateUsers_InvalidGroupJson_PreservesStoredRosterAndActivePermissions()
  {
    await BlobService.LoadConfigAsync();
    var users = Blobs.GetBlobContainerClient("config").GetBlobClient("users.csv");
    var previous = (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value;
    Blobs.SetConfig("broken.json", "{");

    await Assert.ThrowsAsync<JsonException>(() => BlobService.UpdateUsersAsync("Email,UserGroup\nnew@example.test,broken"));

    Assert.Equal(previous.Details.ETag, (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value.Details.ETag);
    Assert.Equal(["learner@example.test", "teacher@example.test"], UserGroup.GroupNameByUserEmail.Keys.Order());
    Assert.Equal(["staff", "students"], UserGroup.GroupNamesByReviewerEmail["reviewer@example.test"].Order());
  }

  [Fact]
  public async Task LoadConfig_MissingGroupFile_IdentifiesUnconfiguredGroup()
  {
    Blobs.SetConfig("users.csv", "Email,UserGroup\nuser@example.test,absent");

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BlobService.LoadConfigAsync());

    Assert.Contains("'absent'", error.Message);
    Assert.Equal(404, Assert.IsType<RequestFailedException>(error.InnerException).Status);
  }

  [Fact]
  public async Task LoadConfig_FailedRefresh_KeepsLastWorkingMembershipAndGroups()
  {
    await BlobService.LoadConfigAsync();
    Blobs.SetConfig("users.csv", "Email,UserGroup\nnew@example.test,staff\nother@example.test,absent");

    await Assert.ThrowsAsync<InvalidOperationException>(() => BlobService.LoadConfigAsync());

    Assert.Equal(["learner@example.test", "teacher@example.test"], UserGroup.GroupNameByUserEmail.Keys.Order());
    Assert.Equal(["staff", "students"], UserGroup.ConfigByGroupName.Keys.Order());
    Assert.Equal(["staff", "students"], UserGroup.GroupNamesByReviewerEmail["reviewer@example.test"].Order());
  }
}
