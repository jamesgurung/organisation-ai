using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OrgAI.Tests.Infrastructure;

internal sealed class ToolResponse(JsonArray output)
{
  public const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+kA1MAAAAASUVORK5CYII=";
  public JsonObject ChatRequest { get; private set; }
  public JsonObject ImageRequest { get; private set; }
  public JsonObject InputTokenDetails { get; init; } = new() { ["cached_tokens"] = 0 };
  private readonly StringBuilder _events = new();
  private int _sequence;

  public void StreamItem(int index, params JsonObject[] updates)
  {
    var item = output[index];
    var added = item.DeepClone();
    added["status"] = "in_progress";
    added.AsObject().Remove("result");
    if (added["summary"] is not null) added["summary"] = new JsonArray();
    Append(new() { ["type"] = "response.output_item.added", ["output_index"] = index, ["item"] = added });
    foreach (var update in updates)
    {
      update["output_index"] = index;
      update["item_id"] ??= item["id"].DeepClone();
      Append(update);
    }
    Append(new() { ["type"] = "response.output_item.done", ["output_index"] = index, ["item"] = item.DeepClone() });
  }

  private void Append(JsonObject update)
  {
    update["sequence_number"] = ++_sequence;
    _events.Append($"event: {update["type"]}\ndata: {update.ToJsonString()}\n\n");
  }

  public HttpResponseMessage Reply(JsonObject body, bool image)
  {
    if (image)
    {
      ImageRequest = body;
      return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
      {
        created = 1735689600, data = new[] { new { b64_json = Png } },
        usage = new { input_tokens = 12, output_tokens = 5, total_tokens = 17,
          input_tokens_details = new { text_tokens = 10, image_tokens = 2 } }
      }) };
    }

    ChatRequest = body;
    var completion = JsonSerializer.Serialize(new
    {
      type = "response.completed", sequence_number = ++_sequence,
      response = new
      {
        id = "resp_tools", @object = "response", created_at = 1735689600,
        model = body["model"].GetValue<string>(), status = "completed", output,
        usage = new { input_tokens = 10, output_tokens = 2, total_tokens = 12,
          input_tokens_details = InputTokenDetails, output_tokens_details = new { reasoning_tokens = 0 } }
      }
    });
    return new(HttpStatusCode.OK)
    {
      Content = new StringContent($"{_events}event: response.completed\ndata: {completion}\n\n", Encoding.UTF8, "text/event-stream")
    };
  }
}
