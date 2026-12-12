using System.Text.Json.Serialization;

namespace OrgAI;

internal sealed record GroupDirectory(
  Dictionary<string, string> Memberships,
  Dictionary<string, UserGroup> Groups,
  ILookup<string, string> Reviewers,
  Dictionary<string, OpenAIModelConfig> Models)
{
  public bool TryGetUserGroup(string email, out string name, out UserGroup group)
  {
    group = null;
    return Memberships.TryGetValue(email, out name) && Groups.TryGetValue(name, out group);
  }

  public bool IsReviewer(string email, string group = null) =>
    Memberships.ContainsKey(email) && (group is null ? Reviewers.Contains(email) : Reviewers[email].Contains(group));
}

public class UserGroup
{
  private static volatile GroupDirectory _current;
  internal static GroupDirectory Current { get => _current; set => _current = value; }
  public static Dictionary<string, UserGroup> ConfigByGroupName => Current.Groups;
  public static Dictionary<string, string> GroupNameByUserEmail => Current.Memberships;
  public static ILookup<string, string> GroupNamesByReviewerEmail => Current.Reviewers;

  [JsonPropertyName("showPresetDetails")]
  public bool ShowPresetDetails { get; set; }
  [JsonPropertyName("allowUploads")]
  public bool AllowUploads { get; set; }
  [JsonPropertyName("introMessage")]
  public string IntroMessage { get; set; }
  [JsonPropertyName("stopCommands")]
  public IList<StopCommand> StopCommands { get; set; }
  [JsonPropertyName("presets")]
  public IList<Preset> Presets { get; set; }
  [JsonPropertyName("userMaxWeeklySpend")]
  public decimal UserMaxWeeklySpend { get; init; }
  [JsonPropertyName("reviewers")]
  public IList<string> Reviewers { get; set; }
  [JsonIgnore]
  public Dictionary<string, Preset> PresetDictionary { get; set; }
  [JsonIgnore]
  public string PresetJson { get; set; }
}

public class StopCommand
{
  [JsonPropertyName("token")]
  public string Token { get; set; }
  [JsonPropertyName("message")]
  public string Message { get; set; }
}

public class Preset
{
  [JsonPropertyName("id")]
  public string Id { get; set; }
  [JsonPropertyName("title")]
  public string Title { get; set; }
  [JsonPropertyName("category")]
  public string Category { get; set; }
  [JsonPropertyName("introduction")]
  public string Introduction { get; set; }
  [JsonPropertyName("instructions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string Instructions { get; set; }
  [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string Model { get; set; }
  [JsonPropertyName("imageModel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string ImageModel { get; set; }
  [JsonPropertyName("maxTurns"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? MaxTurns { get; set; }
  [JsonPropertyName("temperature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public decimal? Temperature { get; set; }
  [JsonPropertyName("reasoningEffort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string ReasoningEffort { get; set; }
  [JsonPropertyName("voice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string Voice { get; set; }
  [JsonPropertyName("webSearch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool WebSearch { get; set; }
  [JsonPropertyName("vectorStore"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string VectorStore { get; set; }
}
