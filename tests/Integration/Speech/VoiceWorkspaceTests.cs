using System.Text.Json;
using OrgAI.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace OrgAI.Tests.Integration.Speech;

[Trait("Category", "Integration")]
[Trait("Feature", "Speech")]
[Trait("Infrastructure", "Browser")]
public class VoiceWorkspaceTests(BrowserFixture browser) : BrowserTest(browser, AppFactory.Member)
{
  [Fact]
  public async Task CompleteVoiceTurn_DuplicateCompletion_DisplaysAndRecordsOneTranscript()
  {
    Host.Foundry.Expect(FoundryCall.Title);
    var group = UserGroup.ConfigByGroupName[AppFactory.Group];
    group.StopCommands = [];
    var preset = group.PresetDictionary[AppFactory.PresetId];
    preset.Voice = "alloy";
    preset.Introduction = null;
    group.PresetJson = JsonSerializer.Serialize(group.Presets);
    var records = 0;
    Page.Request += (_, request) =>
    {
      if (request.Method == "POST" && new Uri(request.Url).AbsolutePath == "/api/record")
        Interlocked.Increment(ref records);
    };
    await Page.GotoAsync($"/?template={AppFactory.PresetId}");
    await Expect(Page.Locator("#speak")).ToBeVisibleAsync();
    await Page.EvaluateAsync("""
      async () => {
        await handleRealtimeSpeechEvent({ type: 'input_audio_buffer.speech_started' });
        await handleRealtimeSpeechEvent({ type: 'conversation.item.input_audio_transcription.completed', transcript: 'Hello there' });
        await handleRealtimeSpeechEvent({ type: 'output_audio_buffer.started' });
        await handleRealtimeSpeechEvent({ type: 'response.output_audio_transcript.done', output_index: 0, transcript: 'Good morning' });
        const completion = { type: 'response.done', response: { status: 'completed' } };
        await handleRealtimeSpeechEvent(completion);
        await handleRealtimeSpeechEvent(completion);
        await handleRealtimeSpeechEvent({ type: 'output_audio_buffer.stopped' });
      }
      """);

    await Expect(Page.Locator(".user-message .message-text")).ToHaveTextAsync("Hello there");
    await Expect(Page.Locator(".assistant-message .message-text")).ToHaveTextAsync("Good morning");
    Assert.Equal(1, records);
    var entity = Assert.Single(await TableService.GetConversationsAsync(AppFactory.Member, true));
    var saved = await BlobService.GetConversationAsync(entity.RowKey);
    Assert.Equal(["Hello there", "Good morning"], saved.Turns.Select(turn => turn.Text));
    Assert.Equal($"?conversation={entity.RowKey}", new Uri(Page.Url).Query);
  }
}
