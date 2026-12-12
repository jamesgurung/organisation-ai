using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OrgAI.Tests.Infrastructure;

internal enum FoundryCall { Title, Chat, Session, Image, FileSearch }

internal sealed class FoundryScript
{
  private readonly HashSet<FoundryCall> pending = [];
  private readonly List<string> errors = [];
  public JsonNode LastSession { get; private set; }
  public string LastSessionApiKey { get; private set; }
  public ToolResponse Tools { get; set; }
  public Func<FoundryCall, Task> BeforeReplyAsync { get; set; }

  public void Expect(params FoundryCall[] calls) => pending.UnionWith(calls);

  public void Verify()
  {
    lock (pending)
    {
      Assert.Empty(errors);
      Assert.Empty(pending);
    }
  }

  public async Task<HttpResponseMessage> ReplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
  {
    var uri = request.RequestUri;
    try
    {
      if (request.Method != HttpMethod.Post || uri.GetLeftPart(UriPartial.Authority) != FoundryHandler.Endpoint.GetLeftPart(UriPartial.Authority))
        throw new InvalidOperationException("Expected a POST to the synthetic Foundry endpoint.");
      var body = await request.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
      var streaming = body["stream"]?.GetValue<bool>() == true;
      var call = uri.AbsolutePath switch
      {
        "/openai/v1/realtime/client_secrets" => FoundryCall.Session,
        "/openai/v1/images/generations" => FoundryCall.Image,
        "/project/openai/v1/responses" when streaming => FoundryCall.FileSearch,
        "/openai/v1/responses" => streaming ? FoundryCall.Chat : FoundryCall.Title,
        _ => throw new InvalidOperationException("Unknown Foundry operation.")
      };
      lock (pending)
      {
        if (!pending.Remove(call))
          throw new InvalidOperationException($"Unexpected {call} operation.");
      }
      if (BeforeReplyAsync is not null) await BeforeReplyAsync(call);
      if (call == FoundryCall.Session)
        return Session(request, body);
      if (Tools is not null) return Tools.Reply(body, call == FoundryCall.Image);
      return Response(body, streaming);
    }
    catch (Exception error)
    {
      // The API can turn a provider exception into a successful streamed HTTP response.
      lock (pending) errors.Add($"{request.Method} {uri.AbsolutePath}: {error.Message}");
      throw;
    }
  }

  private HttpResponseMessage Session(HttpRequestMessage request, JsonObject body)
  {
    LastSession = body["session"];
    LastSessionApiKey = request.Headers.GetValues("api-key").Single();
    if (LastSession["instructions"]?.GetValue<string>() == "Null token")
      return new(HttpStatusCode.OK) { Content = new StringContent("null", Encoding.UTF8, "application/json") };
    if (LastSession["instructions"]?.GetValue<string>() == "Busy upstream")
      return new(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { error = "overloaded" }) };
    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { value = "ephemeral-token" }) };
  }

  private static HttpResponseMessage Response(JsonObject body, bool streaming)
  {
    var input = body["input"].ToJsonString();
    var failed = input.Contains("Upstream error", StringComparison.Ordinal);
    var filtered = input.Contains("Filtered prompt", StringComparison.Ordinal);
    var incompleteStream = input.Contains("Interrupted stream", StringComparison.Ordinal);
    var status = failed || input.Contains("Unspecified failure", StringComparison.Ordinal) ? "failed" : filtered ? "incomplete" : "completed";
    var response = new
    {
      id = "resp_test",
      @object = "response",
      created_at = 1735689600,
      model = body["model"].GetValue<string>(),
      status,
      error = failed ? new { code = "server_error", message = "Foundry unavailable" } : null,
      output = new[] { new { type = "message", id = "msg_test", status = "completed", role = "assistant",
        content = new[] { new { type = "output_text", text = streaming ? "Test answer" : "Test title", annotations = Array.Empty<object>() } } } },
      usage = new { input_tokens = 100, output_tokens = 20, total_tokens = 120,
        input_tokens_details = new { cached_tokens = 10, cache_write_tokens = 5 }, output_tokens_details = new { reasoning_tokens = 0 } }
    };

    if (!streaming)
      return new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };

    var delta = JsonSerializer.Serialize(new { type = "response.output_text.delta", sequence_number = 1,
      item_id = "msg_test", output_index = 0, content_index = 0, delta = "Test answer" });
    var events = $"event: response.output_text.delta\ndata: {delta}\n\n";
    if (!incompleteStream)
    {
      var completion = JsonSerializer.Serialize(new { type = $"response.{status}", sequence_number = 2, response });
      events += $"event: response.{status}\ndata: {completion}\n\n";
    }
    return new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
  }
}

internal sealed class FoundryHandler(Func<FoundryScript> current) : HttpMessageHandler
{
  public static Uri Endpoint { get; } = new("https://foundry.test.invalid/");

  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
    current().ReplyAsync(request, cancellationToken);
}
