using System.Net;
using System.Text;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Configuration;

[Trait("Category", "Integration")]
[Trait("Feature", "Configuration")]
public class UserSyncTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData("/")]
  [InlineData("/usage")]
  public async Task OpenPage_ReviewerRemovedSinceSignIn_EndsSessionAndRedirectsToLogin(string path)
  {
    using var client = await Host.ClientAsync(AppFactory.Reviewer, antiforgery: false);
    await BlobService.UpdateUsersAsync($"Email,Group\n{AppFactory.Member},staff");

    using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("/auth/login", response.Headers.Location.AbsolutePath);
    Assert.StartsWith(".AspNetCore.Cookies=;", Assert.Single(response.Headers.GetValues("Set-Cookie")));
  }

  [Theory]
  [InlineData("POST", "/api/chat")]
  [InlineData("GET", "/api/token?presetId=chat")]
  [InlineData("POST", "/api/record")]
  [InlineData("DELETE", "/api/conversations/saved")]
  [InlineData("GET", "/api/conversations/staff/saved")]
  [InlineData("POST", "/api/conversations/staff/saved/resolve")]
  [InlineData("GET", "/api/refresh")]
  public async Task CallGroupApi_ReviewerRemovedSinceSignIn_RequiresAuthentication(string method, string path)
  {
    using var client = await Host.ClientAsync(AppFactory.Reviewer);
    await BlobService.UpdateUsersAsync($"Email,Group\n{AppFactory.Member},staff");
    using var request = new HttpRequestMessage(new HttpMethod(method), path);
    if (path == "/api/chat")
      request.Content = new MultipartFormDataContent { { new StringContent("Hello"), "prompt" } };
    if (path == "/api/record")
      request.Content = JsonContent.Create(new { presetId = AppFactory.PresetId });

    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("wrong-key")]
  public async Task SyncUsers_InvalidKey_RejectsUpdate(string suppliedKey)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    if (suppliedKey is not null)
      client.DefaultRequestHeaders.Add("X-Api-Key", suppliedKey);
    using var body = new StringContent("Email,UserGroup\nnew@test.invalid,staff", Encoding.UTF8, "text/csv");

    using var response = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.Contains(AppFactory.Member, UserGroup.GroupNameByUserEmail.Keys);
    Assert.DoesNotContain("new@test.invalid", UserGroup.GroupNameByUserEmail.Keys);
  }

  [Fact]
  public async Task SyncUsers_KeyNotConfigured_ReturnsConflict()
  {
    Organisation.Instance = new Organisation { AppWebsite = AppFactory.HttpOptions.BaseAddress.Host };
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    using var body = new StringContent("", Encoding.UTF8, "text/csv");

    using var response = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Equal("A sync API key is not configured.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  [Theory]
  [InlineData("text/plain", "Email,UserGroup", "Content type must be text/csv.")]
  [InlineData("text/csvx", "Email,UserGroup\nnew@test.invalid,staff", "Content type must be text/csv.")]
  [InlineData("text/csv", "", "CSV data cannot be empty.")]
  [InlineData("text/csv", " \r\n", "CSV data cannot be empty.")]
  public async Task SyncUsers_InvalidBody_ReturnsValidationMessage(string contentType, string csv, string expected)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    client.DefaultRequestHeaders.Add("X-Api-Key", AppFactory.SyncKey);
    using var body = new StringContent(csv, Encoding.UTF8, contentType);

    using var response = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(expected, await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
    Assert.Contains(AppFactory.Member, UserGroup.GroupNameByUserEmail.Keys);
  }

  [Fact]
  public async Task SyncUsers_MissingContentType_ReturnsBadRequest()
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    client.DefaultRequestHeaders.Add("X-Api-Key", AppFactory.SyncKey);
    using var body = new ByteArrayContent(Encoding.UTF8.GetBytes("Email,UserGroup\nnew@test.invalid,staff"));

    using var response = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Content type must be text/csv.", await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken));
  }

  [Theory]
  [InlineData("Email,UserGroup\n")]
  [InlineData("Email,Group\r\n  \r\n")]
  [InlineData("new@test.invalid,staff\nother@test.invalid,staff")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\nother@test.invalid")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\n  ,staff")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\ninvalid-address,staff")]
  [InlineData("Email,Group\nalex#smith@test.invalid,staff")]
  [InlineData("Email,Group\nalex/smith@test.invalid,staff")]
  [InlineData("Email,Group\nalex?smith@test.invalid,staff")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\nName <other@test.invalid>,staff")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\nother@test.invalid,  ")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\nother@test.invalid,staff,extra")]
  [InlineData("Email,UserGroup\nnew@test.invalid,staff\n NEW@Test.Invalid ,staff")]
  public async Task SyncUsers_InvalidRoster_PreservesStoredAndActiveConfiguration(string csv)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    client.DefaultRequestHeaders.Add("X-Api-Key", AppFactory.SyncKey);
    var users = Blobs.GetBlobContainerClient("config").GetBlobClient("users.csv");
    var previous = (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value;
    var directory = UserGroup.Current;
    var models = UserGroup.Current.Models;
    using var body = new StringContent(csv, Encoding.UTF8, "text/csv");

    using var response = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(previous.Details.ETag, (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value.Details.ETag);
    Assert.Same(directory, UserGroup.Current);
    Assert.Same(models, UserGroup.Current.Models);
    Assert.Contains(AppFactory.Member, UserGroup.GroupNameByUserEmail.Keys);
    Assert.Equal([AppFactory.Group], UserGroup.GroupNamesByReviewerEmail[AppFactory.Reviewer]);
  }

  [Fact]
  public async Task SyncUsers_MissingSecondGroup_PreservesRosterUntilSuccessfulRetry()
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    client.DefaultRequestHeaders.Add("X-Api-Key", AppFactory.SyncKey);
    const string csv = "Email,UserGroup\nnew@test.invalid,staff\nother@test.invalid,students";
    var users = Blobs.GetBlobContainerClient("config").GetBlobClient("users.csv");
    var previous = (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value;
    using var body = new StringContent(csv, Encoding.UTF8, "text/csv");

    using var rejected = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    Assert.Equal(previous.Details.ETag, (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value.Details.ETag);
    Assert.Contains(AppFactory.Member, UserGroup.GroupNameByUserEmail.Keys);
    Assert.DoesNotContain("new@test.invalid", UserGroup.GroupNameByUserEmail.Keys);
    Assert.Equal([AppFactory.Group], UserGroup.GroupNamesByReviewerEmail[AppFactory.Reviewer]);

    Blobs.SetConfig("students.json", """{"presets":[],"reviewers":["new@test.invalid"]}""");
    using var retryBody = new StringContent(csv, Encoding.UTF8, "text/csv");
    using var accepted = await client.PutAsync("/api/users", retryBody, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
    Assert.Equal(csv, (await users.DownloadContentAsync(TestContext.Current.CancellationToken)).Value.Content.ToString());
    Assert.DoesNotContain(AppFactory.Member, UserGroup.GroupNameByUserEmail.Keys);
    Assert.Equal("students", UserGroup.GroupNameByUserEmail["other@test.invalid"]);
    Assert.Equal(["students"], UserGroup.GroupNamesByReviewerEmail["new@test.invalid"]);
  }

  [Theory]
  [InlineData("Email,UserGroup")]
  [InlineData("Email,Group")]
  public async Task SyncUsers_ValidKeyAndCsv_ReplacesAndReloadsMembership(string header)
  {
    using var client = Host.CreateClient(AppFactory.HttpOptions);
    client.DefaultRequestHeaders.Add("X-Api-Key", AppFactory.SyncKey);
    using var body = new StringContent($"{header}\r\n New@Test.Invalid , Staff \r\n", Encoding.UTF8, "Text/Csv");

    using var response = await client.PutAsync("/api/users", body, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    var user = Assert.Single(UserGroup.GroupNameByUserEmail);
    Assert.Equal("new@test.invalid", user.Key);
    Assert.Equal(AppFactory.Group, user.Value);
  }
}
