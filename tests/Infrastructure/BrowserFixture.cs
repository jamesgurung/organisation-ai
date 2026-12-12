using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;

namespace OrgAI.Tests.Infrastructure;

public abstract class BrowserTest(BrowserFixture browser, string email) : ApplicationTest(browser)
{
  protected IPage Page { get; private set; }
  protected IBrowserContext Context { get; private set; }

  protected override async ValueTask SetUpAsync()
  {
    Context = await ((BrowserFixture)Host).CreateContextAsync(email);
    Page = await Context.NewPageAsync();
  }

  protected override async ValueTask TearDownAsync()
  {
    if (Context is not null) await Context.CloseAsync();
    ((BrowserFixture)Host).VerifyBrowserRequests();
  }
}

public sealed class BrowserFixture : AppFactory
{
  private IPlaywright playwright;
  private IBrowser browser;
  private X509Certificate2 certificate;
  private string unexpectedBrowserRequest;

  internal void VerifyBrowserRequests() => Assert.Null(Interlocked.Exchange(ref unexpectedBrowserRequest, null));

  protected override string Website => IPAddress.Loopback.ToString();
  // Exercise startup without the optional file search endpoint on the second host.
  protected override string ProjectEndpoint => null;

  public BrowserFixture()
  {
    UseKestrel(options =>
    {
      using var key = RSA.Create(2048);
      var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
      var names = new SubjectAlternativeNameBuilder();
      names.AddIpAddress(IPAddress.Loopback);
      request.CertificateExtensions.Add(names.Build());
      var now = DateTimeOffset.UtcNow;
      using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
      certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
      options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
    });
  }

  public async Task<IBrowserContext> CreateContextAsync(string email)
  {
    playwright ??= await Playwright.CreateAsync();
    // Redirects can bypass request routing. Keep non-loopback traffic on a dead proxy.
    browser ??= await playwright.Chromium.LaunchAsync(new() { Proxy = new() { Server = "http://127.0.0.1:1", Bypass = "127.0.0.1" } });
    var origin = ClientOptions.BaseAddress;
    var context = await browser.NewContextAsync(new()
    {
      BaseURL = origin.AbsoluteUri,
      IgnoreHTTPSErrors = true,
      ServiceWorkers = ServiceWorkerPolicy.Block,
      ReducedMotion = ReducedMotion.Reduce,
      TimezoneId = "UTC",
      Locale = "en-GB"
    });
    try
    {
      await context.RouteAsync(url => !origin.IsBaseOf(new Uri(url)), async route =>
      {
        Interlocked.CompareExchange(ref unexpectedBrowserRequest, route.Request.Url, null);
        await route.AbortAsync();
      });
      var socketBase = new UriBuilder(origin) { Scheme = "wss" }.Uri;
      await context.RouteWebSocketAsync(url => !socketBase.IsBaseOf(new Uri(url)), async socket =>
      {
        Interlocked.CompareExchange(ref unexpectedBrowserRequest, socket.Url, null);
        await socket.CloseAsync();
      });
      await context.RouteAsync("https://fonts.googleapis.com/css2?*", route =>
        route.FulfillAsync(new() { ContentType = "text/css", Body = "" }));
      await context.Clock.SetFixedTimeAsync(new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc));
      var session = SessionCookie(email);
      await context.AddCookiesAsync([new Microsoft.Playwright.Cookie
      {
        Name = session.Name, Value = session.Value, Url = origin.AbsoluteUri,
        HttpOnly = session.HttpOnly, Secure = session.Secure, SameSite = SameSiteAttribute.Lax
      }]);
      return context;
    }
    catch
    {
      await context.DisposeAsync();
      throw;
    }
  }

  public override async ValueTask DisposeAsync()
  {
    try
    {
      if (browser is not null) await browser.CloseAsync();
    }
    finally
    {
      playwright?.Dispose();
      try { await base.DisposeAsync(); }
      finally { certificate?.Dispose(); }
    }
  }
}
