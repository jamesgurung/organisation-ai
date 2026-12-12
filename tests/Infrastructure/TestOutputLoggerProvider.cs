using Microsoft.Extensions.Logging;

namespace OrgAI.Tests.Infrastructure;

internal sealed class TestOutputLoggerProvider(Func<ITestOutputHelper> output) : ILoggerProvider
{
  internal static void Configure(ILoggingBuilder logging, Func<ITestOutputHelper> output)
  {
    logging.ClearProviders().AddProvider(new TestOutputLoggerProvider(output)).SetMinimumLevel(LogLevel.Warning)
      .AddFilter("Microsoft", LogLevel.Error).AddFilter("System", LogLevel.Error);
  }

  public ILogger CreateLogger(string categoryName) => new TestOutputLogger(categoryName, output);
  public void Dispose() { }

  private sealed class TestOutputLogger(string category, Func<ITestOutputHelper> currentOutput) : ILogger
  {
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
      Func<TState, Exception, string> formatter)
    {
      if (!IsEnabled(logLevel)) return;
      var output = currentOutput();
      if (output is null) return;
      var message = $"{logLevel}: {category}[{eventId.Id}] {formatter(state, exception)}";
      output.WriteLine(exception is null ? message : $"{message}{Environment.NewLine}{exception}");
    }
  }
}
