namespace OrgAI.Tests.Unit.Configuration;

[Trait("Category", "Unit")]
[Trait("Feature", "Configuration")]
public class FoundryEndpointTests
{
  [Theory]
  [InlineData("https://sample.cognitiveservices.azure.com/", "https://sample.openai.azure.com/")]
  [InlineData("https://SAMPLE.COGNITIVESERVICES.AZURE.COM/api?version=1", "https://sample.openai.azure.com/")]
  [InlineData("https://sample.openai.azure.com/openai/v1/", "https://sample.openai.azure.com/")]
  [InlineData("https://custom.example.test:8443/openai/?version=1", "https://custom.example.test:8443/")]
  public void GetFoundryOpenAIEndpoint_ConfiguredEndpoint_ReturnsOpenAIRoot(string endpoint, string expected) =>
    Assert.Equal(new Uri(expected), Api.GetFoundryOpenAIEndpoint(endpoint));
}
