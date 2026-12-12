namespace OrgAI.Tests.Infrastructure;

// One xUnit instance per case. The application still stores its directory and configuration
// in process-wide properties, so only this collection may use them.
[Collection<ApplicationStateCollection>]
public abstract class ApplicationTest(AppFactory host = null) : IAsyncLifetime
{
  private readonly Organisation organisation = Organisation.Instance;
  private readonly OpenAIConfig models = OpenAIConfig.Instance;
  private readonly GroupDirectory directory = UserGroup.Current;
  private bool disposed;

  protected AppFactory Host { get; } = host;
  protected BlobStore Blobs { get; } = BlobStore.Shared;

  public async ValueTask InitializeAsync()
  {
    try
    {
      if (Host is not null) await Host.BeginCaseAsync();
      await SetUpAsync();
    }
    catch
    {
      await DisposeAsync();
      throw;
    }
  }

  protected virtual ValueTask SetUpAsync() => ValueTask.CompletedTask;
  protected virtual ValueTask TearDownAsync() => ValueTask.CompletedTask;

  public async ValueTask DisposeAsync()
  {
    if (disposed) return;
    disposed = true;
    try
    {
      try { await TearDownAsync(); }
      finally { Host?.EndCase(); }
    }
    finally
    {
      Organisation.Instance = organisation;
      OpenAIConfig.Instance = models;
      UserGroup.Current = directory;
      Blobs.Reset();
      GC.SuppressFinalize(this);
    }
  }
}
