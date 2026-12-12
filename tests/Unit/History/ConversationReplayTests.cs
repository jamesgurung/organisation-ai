using System.Text.Json;
using OpenAI.Responses;

namespace OrgAI.Tests.Unit.History;

[Trait("Category", "Unit")]
[Trait("Feature", "History")]
public class ConversationReplayTests
{
  [Fact]
  public void AsResponseItems_EmptyConversation_ReturnsNoItems() => Assert.Empty(new Conversation().AsResponseItems());

  [Fact]
  public void AsResponseItems_LegacyTextOnlyHistory_PreservesTurnsInOrder()
  {
    var history = JsonSerializer.Deserialize<Conversation>("""
      {"turns":[{"role":"user","text":"Where next?"},{"role":"assistant","text":"The library."}]}
      """);

    Assert.Collection(history.AsResponseItems(),
      item =>
      {
        var message = Assert.IsType<MessageResponseItem>(item, exactMatch: false);
        Assert.Equal(MessageRole.User, message.Role);
        Assert.Equal("Where next?", Assert.Single(message.Content).Text);
      },
      item =>
      {
        var message = Assert.IsType<MessageResponseItem>(item, exactMatch: false);
        Assert.Equal(MessageRole.Assistant, message.Role);
        Assert.Equal("The library.", Assert.Single(message.Content).Text);
      });
  }

  [Fact]
  public void AsResponseItems_UserAttachments_PreservesMediaAndFilenameBeforePrompt()
  {
    var turn = new ConversationTurn
    {
      Role = "user",
      Text = "Compare the figure and notes.",
      Images = [new() { Type = "image/png", Content = "AQI=" }],
      Files = [new() { Type = "text/plain", Filename = "notes.txt", Content = "YWJj" }]
    };
    var history = new Conversation { Turns = [turn] };

    var message = Assert.IsType<MessageResponseItem>(Assert.Single(history.AsResponseItems()), exactMatch: false);
    Assert.Collection(message.Content,
      image =>
      {
        Assert.Equal(ResponseContentPartKind.InputImage, image.Kind);
        Assert.Equal("data:image/png;base64,AQI=", image.InputImageUri);
      },
      file =>
      {
        Assert.Equal(ResponseContentPartKind.InputFile, file.Kind);
        Assert.Equal("text/plain", file.InputFileBytesMediaType);
        Assert.Equal("notes.txt", file.InputFilename);
        Assert.Equal("abc", file.InputFileBytes.ToString());
      },
      text =>
      {
        Assert.Equal(ResponseContentPartKind.InputText, text.Kind);
        Assert.Equal(turn.Text, text.Text);
      });
  }

  [Fact]
  public void AsResponseItems_AssistantReasoningAndImage_ReplaysReasoningThenTextAndImage()
  {
    var turn = new ConversationTurn
    {
      Role = "assistant",
      Text = "Here is the figure.",
      Images = [new() { Type = "image/jpeg", Content = "AQI=" }],
      EncryptedReasoningContent = ["first", "second"]
    };
    var history = new Conversation { Turns = [turn] };

    Assert.Collection(history.AsResponseItems(),
      item => Assert.Equal("first", Assert.IsType<ReasoningResponseItem>(item).EncryptedContent),
      item => Assert.Equal("second", Assert.IsType<ReasoningResponseItem>(item).EncryptedContent),
      item =>
      {
        var message = Assert.IsType<MessageResponseItem>(item, exactMatch: false);
        Assert.Equal(MessageRole.Assistant, message.Role);
        Assert.Collection(message.Content,
          text =>
          {
            Assert.Equal(ResponseContentPartKind.OutputText, text.Kind);
            Assert.Equal(turn.Text, text.Text);
          },
          image => Assert.Equal("data:image/jpeg;base64,AQI=", image.InputImageUri));
      });
  }

  [Theory]
  [InlineData("Guide", "notes.pdf", "https://guide.test/", "Guide: https://guide.test/")]
  [InlineData(" ", "notes.pdf", "https://guide.test/", "notes.pdf: https://guide.test/")]
  [InlineData(null, null, "https://guide.test/", "https://guide.test/")]
  [InlineData("https://guide.test/", null, "https://guide.test/", "https://guide.test/")]
  [InlineData(null, "notes.pdf", null, "notes.pdf")]
  [InlineData(" ", null, null, null)]
  public void AsResponseItems_RepeatedSource_IncludesOneReadableCitation(string title, string filename, string uri, string citation)
  {
    var source = new ConversationActivitySource { Title = title, Filename = filename, Uri = uri };
    var history = new Conversation
    {
      Turns = [new()
      {
        Role = "assistant",
        Text = "Answer",
        Activities = [new() { Sources = [source] }, new(), new() { Sources = [source] }]
      }]
    };

    var message = Assert.IsType<MessageResponseItem>(Assert.Single(history.AsResponseItems()), exactMatch: false);
    var expected = citation is null ? "Answer" : $"Answer\n\nSources associated with this response:\n- {citation}";
    Assert.Equal(expected, Assert.Single(message.Content).Text);
  }

  [Theory]
  [InlineData("moderator")]
  [InlineData("")]
  [InlineData(null)]
  public void AsResponseItems_UnknownRole_RejectsTurn(string role)
  {
    var history = new Conversation { Turns = [new() { Role = role, Text = "Hello" }] };

    var error = Assert.Throws<InvalidOperationException>(() => history.AsResponseItems());
    Assert.Equal($"Unknown role: {role}.", error.Message);
  }

  [Fact]
  public void AsResponseItems_InvalidFileEncoding_RejectsAttachment()
  {
    var history = new Conversation
    {
      Turns = [new()
      {
        Role = "user", Text = "Read this",
        Files = [new() { Content = "invalid base64", Filename = "notes.txt", Type = "text/plain" }]
      }]
    };

    Assert.Throws<FormatException>(() => history.AsResponseItems());
  }
}
