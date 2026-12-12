using System.Net;
using Azure;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Microsoft.AspNetCore.WebUtilities;

namespace OrgAI.Tests.Integration.History;

[Trait("Category", "Integration")]
[Trait("Feature", "History")]
[Trait("Infrastructure", "InProcess")]
public class ConversationStorageTests
{
  public ConversationStorageTests() => Infrastructure.TableStorage.Isolate();

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task GetConversationsAsync_MixedRows_ReturnsOwnedActiveRowsNewestFirst(bool basicDataOnly)
  {
    await TableService.UpsertConversationAsync(new("alice", "older", "First", 1.25m));
    await TableService.UpsertConversationAsync(new("bob", "foreign", "Other user", 2m));
    await TableService.UpsertConversationAsync(new("alice", "deleted", "Hidden", 3m) { IsDeleted = true });
    await TableService.UpsertConversationAsync(new("alice", "newer", "Second", 4.25m));

    var rows = await TableService.GetConversationsAsync("alice", basicDataOnly);

    Assert.Equal(["newer", "older"], rows.Select(c => c.RowKey));
    Assert.Equal(["Second", "First"], rows.Select(c => c.Title));
    Assert.Equal(basicDataOnly ? null : "4.25", rows[0].Cost);
  }

  [Fact]
  public async Task GetConversationsAsync_PagedSdkQuery_EscapesOwnerAndRequestsAllActiveRows()
  {
    // The in-memory store compiles predicates locally. Exercise real SDK translation and continuation here.
    using var pages = new ConversationPages();
    using var transport = new HttpClientTransport(pages);
    var table = new TableClient(new Uri("https://tables.test.invalid"), "conversations",
      new TableSharedKeyCredential("fixture", Convert.ToBase64String(new byte[32])),
      new TableClientOptions { Transport = transport, Retry = { MaxRetries = 0 } });
    Infrastructure.TableStorage.Conversations.Isolate(table);

    var rows = await TableService.GetConversationsAsync("O'Connor", basicDataOnly: true);

    Assert.Equal(["newer", "older"], rows.Select(row => row.RowKey));
    Assert.Equal(2, pages.Requests.Count);
    Assert.All(pages.Requests, uri =>
    {
      var query = QueryHelpers.ParseQuery(uri.Query);
      Assert.Equal("PartitionKey eq 'O''Connor' and not (IsDeleted eq true)", query["$filter"].ToString());
      Assert.Equal("RowKey,Title,Timestamp", query["$select"].ToString());
    });
    Assert.DoesNotContain("NextPartitionKey", pages.Requests[0].Query);
    Assert.Equal("next", QueryHelpers.ParseQuery(pages.Requests[1].Query)["NextPartitionKey"].ToString());
  }

  private sealed class ConversationPages : HttpMessageHandler
  {
    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Requests.Add(request.RequestUri);
      Assert.Equal(HttpMethod.Get, request.Method);
      Assert.InRange(Requests.Count, 1, 2);
      var first = Requests.Count == 1;
      var response = new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = JsonContent.Create(new { value = new[] { new
        {
          RowKey = first ? "older" : "newer", Title = "Conversation", Timestamp = first ? "2025-01-01T12:00:00Z" : "2025-01-02T12:00:00Z"
        } } }, options: System.Text.Json.JsonSerializerOptions.Default)
      };
      if (first) response.Headers.Add("x-ms-continuation-NextPartitionKey", "next");
      return Task.FromResult(response);
    }
  }

  [Fact]
  public async Task UpdateConversationAsync_StaleETag_PreservesWinningEdit()
  {
    await TableService.UpsertConversationAsync(new("alice", "draft", "Original", 1m));
    var winner = await TableService.GetConversationAsync("alice", "draft");
    var stale = await TableService.GetConversationAsync("alice", "draft");
    winner.Title = "Newer title";
    await TableService.UpdateConversationAsync(winner);

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => TableService.UpdateConversationAsync(stale));

    Assert.Equal(412, error.Status);
    Assert.Equal("Newer title", (await TableService.GetConversationAsync("alice", "draft")).Title);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task GetConversationAsync_MissingOrDeletedRow_ReportsNotFound(bool deleted)
  {
    if (deleted)
      await TableService.UpsertConversationAsync(new("alice", "draft", "Hidden", 0m) { IsDeleted = true });

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TableService.GetConversationAsync("alice", "draft"));

    Assert.Equal("Conversation not found", error.Message);
  }

  [Theory]
  [InlineData(null, "id", "userEmail")]
  [InlineData("", "id", "userEmail")]
  [InlineData("alice", null, "conversationId")]
  [InlineData("alice", "", "conversationId")]
  public async Task ConversationExistsAsync_NullOrEmptyKey_RejectsInvalidParameter(string user, string id, string parameter)
  {
    var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => TableService.ConversationExistsAsync(user, id));

    Assert.Equal(parameter, error.ParamName);
  }

  [Fact]
  public async Task DeleteConversationAsync_SharedRowKey_DeletesOnlyOwnersRow()
  {
    await TableService.UpsertConversationAsync(new("alice", "shared", "My conversation", 0m));
    await TableService.UpsertConversationAsync(new("bob", "shared", "Another conversation", 0m));

    await TableService.DeleteConversationAsync("alice", "shared");

    Assert.False(await TableService.ConversationExistsAsync("alice", "shared"));
    Assert.True(await TableService.ConversationExistsAsync("bob", "shared"));
  }
}
