using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace OrgAI.Tests.Infrastructure;

[CollectionDefinition]
public sealed class ApplicationStateCollection : ICollectionFixture<AppFactory>, ICollectionFixture<BrowserFixture>
{
}

public partial class AppFactory : WebApplicationFactory<Organisation>
{
  public const string Member = "member@test.invalid";
  public const string Reviewer = "reviewer@test.invalid";
  public const string Group = "staff";
  public const string PresetId = "chat";
  public const string SyncKey = "sync-test-key";
  public static WebApplicationFactoryClientOptions HttpOptions => new() { BaseAddress = new("https://orgai.test/"), AllowAutoRedirect = false };
  private readonly SessionClock clock = new();
  internal FoundryScript Foundry { get; private set; }
  private ITestOutputHelper Output { get; set; }
  protected virtual string Website => HttpOptions.BaseAddress.Host;
  protected virtual string ProjectEndpoint => new Uri(FoundryHandler.Endpoint, "project").AbsoluteUri;

  internal async ValueTask BeginCaseAsync()
  {
    clock.Now = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);
    Foundry = new FoundryScript();
    Output = TestContext.Current.TestOutputHelper;
    BlobStore.Shared.SetConfig("users.csv", $"email,group\n{Member},{Group}\n{Reviewer},{Group}");
    BlobStore.Shared.SetConfig($"{Group}.json", $$"""
      {"allowUploads":true,"showPresetDetails":true,"introMessage":"Choose a tool.","userMaxWeeklySpend":10,
       "reviewers":["{{Reviewer}}"],"presets":[{"id":"{{PresetId}}","title":"Chat","category":"General",
       "introduction":"Ask a question.","instructions":"Answer the question.","model":"test-model","reasoningEffort":"low"}]}
      """);
    BlobStore.Shared.SetConfig("models.json", """[{"name":"test-model"},{"name":"gpt-4o-mini-transcribe"}]""");
    StartServer();
    var configuration = Services.GetRequiredService<IConfiguration>();
    Organisation.Instance = configuration.Get<Organisation>();
    OpenAIConfig.Instance = configuration.Get<OpenAIConfig>();
    await BlobService.LoadConfigAsync();
  }

  internal void EndCase()
  {
    var script = Foundry;
    Output = null;
    Foundry = null;
    clock.Now = default;
    TableStorage.Reset();
    script?.Verify();
  }

  public void Advance(TimeSpan elapsed) => clock.Now += elapsed;

  protected Cookie SessionCookie(string email, string version = AuthConfig.AuthVersion, bool includeIssuedUtc = true)
  {
    const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, email)], scheme);
    if (version is not null) identity.AddClaim(new Claim(ClaimTypes.Version, version));
    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), new AuthenticationProperties
    {
      IssuedUtc = includeIssuedUtc ? clock.Now : null, ExpiresUtc = clock.Now + options.ExpireTimeSpan
    }, scheme);
    return new Cookie(options.Cookie.Name, options.TicketDataFormat.Protect(ticket), "/") { Secure = true, HttpOnly = true };
  }

  public async Task<HttpClient> ClientAsync(string email, bool antiforgery = true, string version = AuthConfig.AuthVersion, bool includeIssuedUtc = true)
  {
    var cookies = new CookieContainer();
    cookies.Add(HttpOptions.BaseAddress, SessionCookie(email, version, includeIssuedUtc));
    var client = CreateDefaultClient(HttpOptions.BaseAddress, new CookieContainerHandler(cookies));
    try
    {
      if (antiforgery)
      {
        var home = await client.GetStringAsync("/", TestContext.Current.CancellationToken);
        var token = AntiforgeryTokenRegex.Match(home);
        Assert.True(token.Success, "The home page must issue an antiforgery request token.");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", token.Groups[1].Value);
      }
      return client;
    }
    catch
    {
      client.Dispose();
      throw;
    }
  }

  protected override IHost CreateHost(IHostBuilder builder)
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (root is not null && !File.Exists(Path.Combine(root.FullName, "OrgAI.slnx")))
      root = root.Parent;
    if (root is null) throw new DirectoryNotFoundException("Run from the OrgAI checkout.");
    builder.UseEnvironment("Testing").UseContentRoot(Path.Combine(root.FullName, "tests", "Infrastructure"));
    builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string>
    {
      [WebHostDefaults.WebRootKey] = Path.Combine(root.FullName, "src", "wwwroot")
    }));
    return base.CreateHost(builder);
  }

  protected override void ConfigureWebApplicationBuilder(IHostApplicationBuilder builder)
  {
    builder.Configuration.Sources.Clear();
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
    {
      ["TEST_CONTENTROOT_ORGAI"] = builder.Environment.ContentRootPath,
      ["OrganisationName"] = "Test Organisation",
      ["AppWebsite"] = Website,
      ["SyncApiKey"] = SyncKey,
      ["MicrosoftTenantId"] = "test-tenant",
      ["MicrosoftClientId"] = "test-client",
      ["MicrosoftClientSecret"] = "test-secret",
      ["DataProtectionBlobUri"] = "https://storage.example.test/config/keys?sv=2024-11-04&sr=b&sp=rw&sig=synthetic",
      ["AIFoundryEndpoint"] = FoundryHandler.Endpoint.ToString(),
      ["AIFoundryProjectEndpoint"] = ProjectEndpoint,
      ["AIFoundryApiKey"] = "test-api-key",
      ["TitleSummarisationModel"] = "test-model",
      ["webOptimizer:enableDiskCache"] = "false"
    });
  }

  protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
  {
    services.AddLogging(logging => TestOutputLoggerProvider.Configure(logging, () => Output));
    services.Configure<TestServerOptions>(options => options.PreserveExecutionContext = true);
    services.AddSingleton<BlobServiceClient>(BlobStore.Shared);
    services.AddSingleton<TableServiceClient>(TableStorage.Client);
    services.AddDataProtection().UseEphemeralDataProtectionProvider();
    services.PostConfigure<KeyManagementOptions>(options => options.XmlRepository = new MemoryKeyRepository());
    services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options => options.TimeProvider = clock);
    services.Configure<OpenIdConnectOptions>("Microsoft", options =>
    {
      options.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://identity.test.invalid/authorize" };
      options.BackchannelHttpHandler = new FoundryHandler(() => Foundry);
    });
    services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new FoundryHandler(() => Foundry)));
    services.AddSingleton<PipelineTransport>(sp =>
      new HttpClientPipelineTransport(sp.GetRequiredService<IHttpClientFactory>().CreateClient("OpenAI")));
  });

  private sealed class MemoryKeyRepository : IXmlRepository
  {
    private readonly ConcurrentBag<XElement> keys = [];
    public IReadOnlyCollection<XElement> GetAllElements() => [.. keys];
    public void StoreElement(XElement element, string friendlyName) => keys.Add(element);
  }

  private sealed class SessionClock : TimeProvider
  {
    public DateTimeOffset Now { get; set; }
    public override DateTimeOffset GetUtcNow() => Now;
  }

  [GeneratedRegex("const antiforgeryToken = '([^']+)';")]
  private static partial Regex AntiforgeryTokenRegex { get; }
}
