using System.Globalization;
using System.Text.Json;

namespace OrgAI.Tests.Unit.History;

[Trait("Category", "Unit")]
[Trait("Feature", "History")]
public class ConversationSummaryTests
{
  [Fact]
  public void Serialize_ConversationListEntry_ExposesOnlyIdAndTitle()
  {
    var entity = new ConversationEntity("reader@example.test", "trip", "Trip planning", 3.25m)
    {
      IsDeleted = true, ETag = new("version-1"), Timestamp = DateTimeOffset.UnixEpoch
    };

    var entry = JsonSerializer.SerializeToElement(entity);

    Assert.Equal("trip", entry.GetProperty("id").GetString());
    Assert.Equal("Trip planning", entry.GetProperty("title").GetString());
    Assert.Equal(2, entry.EnumerateObject().Count());
  }

  [Theory]
  [InlineData("fr-FR")]
  [InlineData("en-GB")]
  public void CreateConversation_FractionalSpend_PersistsInvariantDecimal(string culture)
  {
    var previous = CultureInfo.CurrentCulture;
    try
    {
      CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

      var entity = new ConversationEntity("reader@example.test", "trip", "Trip planning", 0.000125m);

      Assert.Equal("0.000125", entity.Cost);
    }
    finally
    {
      CultureInfo.CurrentCulture = previous;
    }
  }
}
