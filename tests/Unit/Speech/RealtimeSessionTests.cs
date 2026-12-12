using System.Text.Json;

namespace OrgAI.Tests.Unit.Speech;

[Trait("Category", "Unit")]
[Trait("Feature", "Speech")]
public class RealtimeSessionTests
{
  [Fact]
  public void Serialize_DefaultSession_RequestsEnglishTranscriptionAndSemanticTurnDetection()
  {
    var request = new RealtimeSessionRequest();

    var session = JsonSerializer.SerializeToElement(request).GetProperty("session");
    var input = session.GetProperty("audio").GetProperty("input");
    var transcription = input.GetProperty("transcription");

    Assert.Equal("realtime", session.GetProperty("type").GetString());
    Assert.Equal("far_field", input.GetProperty("noise_reduction").GetProperty("type").GetString());
    Assert.Equal("en", transcription.GetProperty("language").GetString());
    Assert.Equal("gpt-4o-mini-transcribe", transcription.GetProperty("model").GetString());
    Assert.Equal("semantic_vad", input.GetProperty("turn_detection").GetProperty("type").GetString());
    Assert.False(session.TryGetProperty("instructions", out _));
    Assert.False(session.TryGetProperty("reasoning", out _));
    Assert.False(session.GetProperty("audio").GetProperty("output").TryGetProperty("voice", out _));
  }
}
