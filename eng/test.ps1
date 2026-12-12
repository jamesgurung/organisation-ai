#Requires -Version 7.0
[CmdletBinding()]
param(
  [switch]$Fast,
  [ValidatePattern('^[\w.-]+$')][string]$Feature,
  [switch]$WithDeps,
  [switch]$SqlServer,
  [switch]$Coverage
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

# The OS releases the lock even if a run is interrupted.
function Open-TestLock([string]$path, [switch]$Shared) {
  try {
    if ($Shared) { return [IO.File]::Open($path, 'OpenOrCreate', 'Read', 'Read') }
    [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None')
  }
  catch [IO.IOException] {
    # Sharing violation on Windows or EAGAIN on Unix.
    if (($_.Exception.HResult -band 0xffff) -notin 32, 11, 35) { throw }
  }
}

$root = Split-Path $PSScriptRoot
$results = Join-Path $root "artifacts/b-$([guid]::NewGuid().ToString('N'))/results"
$runLock = $null
$lease = $null
Push-Location -LiteralPath $root
try {
  $database = Get-ChildItem -Path 'database/*.sqlproj' -ErrorAction Ignore
  if ($SqlServer -and ($Fast -or !$IsWindows -or !$database)) {
    throw '-SqlServer requires Windows LocalDB, a database project and a full or feature run.'
  }

  # Share the repository lock with other test runs. Cleanup requires exclusive access.
  foreach ($entry in [IO.DirectoryInfo]::new($root).GetFileSystemInfos('.eng.lock')) {
    if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
      throw "Refusing to lock through a link or junction at $($entry.FullName)"
    }
  }
  $runLock = Open-TestLock (Join-Path $root '.eng.lock') -Shared
  if (!$runLock) { throw 'Cannot run tests while eng/clean.ps1 is running.' }

  # Reuse the first idle build directory. Only reports are unique per run.
  [void][IO.Directory]::CreateDirectory($results)
  $name = if ($SqlServer) { 'test-sql' } else { 'test' }
  for ($slot = 1; !$lease; $slot++) {
    $artifacts = Join-Path $root "artifacts/$name-$slot"
    $lease = Open-TestLock "$artifacts.lock"
  }
  $sdk = @('-c', 'Release', '--artifacts-path', $artifacts)
  if ($SqlServer) { $sdk += '-p:SqlServerTests=true' }

  if ($database -and !$Fast) {
    dotnet build $database.FullName @sdk
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
  }

  # Web builds write shared files under src/wwwroot. Lock only this part of the run.
  $playwright = $null
  if (Test-Path 'src/libman.json') {
    while (!($buildLock = Open-TestLock "$root/artifacts/web-assets.lock")) {
      Start-Sleep -Milliseconds 100
    }
    try {
      $target = dotnet build tests @sdk -target:Build -getProperty:TargetPath
      if ($LASTEXITCODE) { exit $LASTEXITCODE }
    }
    finally { $buildLock.Dispose() }
    # Use exactly this build's module, even if a previous checkout left other assemblies.
    $module = Get-Item -LiteralPath $target
    $sdk = @('--root-directory', $module.DirectoryName, '--test-modules', $module.Name)
    if (!$Fast) { $playwright = Get-Item "$($module.DirectoryName)/playwright.ps1" -ErrorAction Ignore }
  }

  if ($playwright -and $Feature) {
    # Ask the built tests whether this feature needs Chromium, even on an offline machine.
    $browser = "/[(Feature=$Feature)&(Infrastructure=Browser)]"
    $listed = dotnet test @sdk --list-tests text --filter-query $browser --results-directory $results
    if ($LASTEXITCODE -eq 8) { $playwright = $null }
    elseif ($LASTEXITCODE) { $listed; exit $LASTEXITCODE }
  }
  if ($playwright) {
    $install = @('install', '--only-shell', 'chromium')
    if ($WithDeps) { $install += '--with-deps' }
    pwsh -NoProfile -File $playwright.FullName @install
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
  }

  $options = @('--results-directory', $results, '--report-trx', '--timeout', '10m')
  $query = if ($Fast) { '(Category=Unit)|(Infrastructure=InProcess)' }
  if ($Feature) {
    $query = if ($Fast) { "(Feature=$Feature)&($query)" } else { "Feature=$Feature" }
  }
  if ($query) { $options += '--filter-query', "/[$query]" }
  if ($Coverage) {
    $options += '--coverage', '--coverage-output-format', 'cobertura', '--coverage-settings', "$root/tests/coverage.config"
  }

  Write-Host "Test results in $results"
  dotnet test @sdk @options
  $testExit = $LASTEXITCODE
  try {
    & "$PSScriptRoot/summarise.ps1" -ResultsDirectory $results -Coverage:$Coverage
  }
  catch {
    if (!$testExit) { throw }
    Write-Warning $_.Exception.Message
  }
  exit $testExit
}
finally {
  if ($lease) { $lease.Dispose() }
  if ($runLock) { $runLock.Dispose() }
  Pop-Location
}
