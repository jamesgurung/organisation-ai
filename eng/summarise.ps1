param(
  [Parameter(Mandatory)] [string] $ResultsDirectory,
  [switch] $Coverage
)

$ErrorActionPreference = 'Stop'

function Read-Report([string] $Filter) {
  $files = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter $Filter -File)
  if ($files.Count -ne 1) {
    throw "Expected one $Filter report in $ResultsDirectory, found $($files.Count)."
  }
  [xml] (Get-Content -LiteralPath $files[0].FullName -Raw)
}

$run = (Read-Report '*.trx').TestRun
$counts = $run.ResultSummary.Counters
if (!$counts -or !$run.Times.start -or !$run.Times.finish) {
  throw "Missing TRX counters or run times in $ResultsDirectory."
}
$duration = [datetimeoffset] $run.Times.finish - [datetimeoffset] $run.Times.start
$summary = '{0} passed, {1} failed, {2} skipped in {3:F2} s.' -f (
  $counts.passed, $counts.failed, $counts.notExecuted, $duration.TotalSeconds
)

try {
  if ($Coverage) {
    $assembly = (Get-Item "$PSScriptRoot/../src/*.csproj").BaseName
    $report = (Read-Report '*.cobertura.xml').coverage
    $packages = @($report.packages.package)
    $valid = [int] $report.'lines-valid'
    $covered = [int] $report.'lines-covered'
    if ($packages.Count -ne 1 -or $packages[0].name -cne $assembly -or
        $valid -le 0 -or $covered -le 0 -or $covered -gt $valid -or
        !$report.SelectSingleNode('packages/package/classes/class[@filename!=""]/lines/line')) {
      throw "Expected non-empty Cobertura source coverage for $assembly in $ResultsDirectory."
    }
    $summary += ' Source line coverage {0:F2}% ({1}/{2}).' -f (100 * $covered / $valid), $covered, $valid
  }
}
finally {
  Write-Host $summary
  if ($env:GITHUB_STEP_SUMMARY) {
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $summary
  }
}
