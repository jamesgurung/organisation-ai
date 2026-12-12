using Microsoft.AspNetCore.Builder;

namespace OrgAI.Tests.Unit.Authentication;

[Trait("Category", "Unit")]
[Trait("Feature", "Authentication")]
public class AuthConfigTests
{
  [Theory]
  [InlineData("MicrosoftTenantId", null)]
  [InlineData("MicrosoftClientId", "")]
  [InlineData("MicrosoftClientSecret", "   ")]
  public void ConfigureAuth_MissingMicrosoftSetting_FailsAtStartup(string key, string value)
  {
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
    builder.Configuration["MicrosoftTenantId"] = "test-tenant";
    builder.Configuration["MicrosoftClientId"] = "test-client";
    builder.Configuration["MicrosoftClientSecret"] = "test-secret";
    builder.Configuration[key] = value;

    var error = Assert.Throws<InvalidOperationException>(() => builder.ConfigureAuth());

    Assert.Equal($"{key} is not configured.", error.Message);
  }
}
