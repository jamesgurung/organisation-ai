using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrgAI.Tests.Infrastructure;

namespace OrgAI.Tests.Integration.Hosting;

[Trait("Category", "Integration")]
[Trait("Feature", "Hosting")]
public sealed class LoggingTests(AppFactory host) : ApplicationTest(host)
{
  [Theory]
  [InlineData(1)]
  [InlineData(2)]
  public async Task SharedHost_LogsOnlyDiagnosticsForCurrentTest(int caseId)
  {
    var output = TestContext.Current.TestOutputHelper;
    Assert.IsType<TestOutputLoggerProvider>(Assert.Single(Host.Services.GetServices<ILoggerProvider>()));
    Assert.True(Host.Services.GetRequiredService<IOptions<TestServerOptions>>().Value.PreserveExecutionContext);
    var factory = Host.Services.GetRequiredService<ILoggerFactory>();
    var application = factory.CreateLogger("Application");
    var framework = factory.CreateLogger("Microsoft.Probe");
    var exception = new InvalidOperationException("Synthetic failure");

    application.LogInformation("Routine application event");
    framework.LogWarning("Routine framework warning");
    application.LogWarning(new EventId(42), "Warning for case {CaseId}", caseId);
    framework.LogError(exception, "Framework error");

    Assert.Contains($"Warning: Application[42] Warning for case {caseId}", output.Output);
    Assert.Contains("Error: Microsoft.Probe[0] Framework error", output.Output);
    Assert.Contains(exception.ToString(), output.Output);
    Assert.DoesNotContain("Routine", output.Output);
  }
}
