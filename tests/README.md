# Tests

Run [eng/test.ps1](../eng/test.ps1) from the repository root in PowerShell 7 with the .NET 11 SDK selected by [global.json](../global.json). The script builds incrementally in Release and runs xUnit v3 on Microsoft.Testing.Platform. See the [validation policy](../AGENTS.md#validation) for when to run the full suite.

```powershell
pwsh -File eng/test.ps1                        # Full suite
pwsh -File eng/test.ps1 -Fast                  # Unit tests and integrations tagged InProcess
pwsh -File eng/test.ps1 -Feature 'Name'        # Replace Name with the class's Feature trait
pwsh -File eng/test.ps1 -Fast -Feature 'Name'  # Only fast cases for this feature
pwsh -File eng/test.ps1 -Coverage              # Full suite with Cobertura coverage
```

Use the exact feature name. An empty selection fails with exit code 8. Add `-Coverage` to any selection. Concurrent runs use separate build directories. Each run saves TRX results and any coverage report in `artifacts/b-<token>/results/`.

## Writing tests

- Put tests beside related cases in `Unit/<Feature>` or `Integration/<Feature>`. Match the namespace and give each class a `Category` trait (`Unit` or `Integration`) and a `Feature` trait. Keep shared fixtures in [Infrastructure](Infrastructure/) and synthetic sample files in `Fixtures/`.
- Use the smallest fixture that exercises the behaviour. Test rules directly. Exercise real application services with synthetic data. Use small fakes for behaviour and real SDKs with offline transports for protocol checks. Verify required calls and record unexpected requests so a caught exception cannot hide a failure.
- Share expensive hosts through xUnit fixtures when safe. Give each case its own data, fake clock, client session and provider scripts. Dispose resources and restore process-wide state even on failure. Serialise only the cases that share it.
- Give independent scenarios separate `[Theory]` rows with identifiable values. Use `[InlineData]` for simple cases and typed `TheoryData<...>` for richer inputs. Reserve `Assert.AllAsync` for collection assertions or closely related checks where repeating setup materially slows the suite.
- Name tests `Operation_Condition_ExpectedBehavior`. Separate Arrange, Act and Assert. Use xUnit assertions for observable results, including persisted changes. Keep regression cases active after a fix.
- Pass `TestContext.Current.CancellationToken` to async calls that accept it. Fix xUnit analyzer warnings at their source.

## Repository-specific guidance

Tag Playwright cases with `[Trait("Infrastructure", "Browser")]`. Reuse Chromium with a fresh context per case. The script installs the matching headless shell for full runs and features that include browser cases. On a fresh Linux machine, add `-WithDeps` to install system dependencies.

Run spend and pricing tests in Release because Debug sets model costs to zero.
