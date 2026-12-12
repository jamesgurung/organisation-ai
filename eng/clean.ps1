#Requires -Version 7.0
param()

$ErrorActionPreference = 'Stop'
if ($args.Count) { throw 'Run eng/clean.ps1 without arguments.' }

function Assert-UnlinkedPath([string]$path) {
  while ($path) {
    if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) {
      throw "Refusing to clean through a link or junction at $path"
    }
    $path = [IO.Path]::GetDirectoryName($path)
  }
}

$eng = [IO.DirectoryInfo]::new($PSScriptRoot)
$root = $eng.Parent
if ($eng.Name -cne 'eng' -or !$root -or !$root.Parent) {
  throw 'Expected the script in the repository eng directory.'
}
Assert-UnlinkedPath $PSCommandPath
$marker = Join-Path $root.FullName 'Directory.Build.props'
if (![IO.File]::Exists($marker)) { throw "Expected a file at $marker" }
Assert-UnlinkedPath $marker

# Look up each path component separately so even dangling links are rejected.
function Get-CheckedChild([IO.DirectoryInfo]$parent, [string]$name, [switch]$File) {
  Assert-UnlinkedPath $parent.FullName
  $matchesFound = $parent.GetFileSystemInfos($name)
  if (!$matchesFound.Length) { return }
  if ($matchesFound.Length -ne 1) { throw "Ambiguous entry $name in $($parent.FullName)" }
  $child = $matchesFound[0]
  Assert-UnlinkedPath $child.FullName
  if ($File) {
    if ($child -isnot [IO.FileInfo]) { throw "Expected a file at $($child.FullName)" }
  }
  elseif ($child -isnot [IO.DirectoryInfo]) { throw "Expected a directory at $($child.FullName)" }
  return $child
}

# Keep the lock outside all cleanup targets so its path stays stable across runs.
[void](Get-CheckedChild $root '.eng.lock' -File)
try { $cleanLock = [IO.File]::Open((Join-Path $root.FullName '.eng.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch [IO.IOException] {
  if (($_.Exception.HResult -band 0xffff) -notin 32, 11, 35) { throw }
  throw 'Cannot clean while eng/test.ps1 or another eng/clean.ps1 is running.'
}

try {
  $targets = @(
    Get-CheckedChild $root 'artifacts'
    $src = Get-CheckedChild $root 'src'
    if ($src) {
      $webRoot = Get-CheckedChild $src 'wwwroot'
      if ($webRoot) {
        Get-CheckedChild $webRoot 'lib'
        # Only exact, anchored directory rules in src/.gitignore opt in generated JS and CSS.
        $ignore = Get-CheckedChild $src '.gitignore' -File
        if ($ignore) {
          $rules = [IO.File]::ReadAllLines($ignore.FullName)
          foreach ($name in 'js', 'css') {
            if ($rules -ccontains "/wwwroot/$name/") { Get-CheckedChild $webRoot $name }
          }
        }
      }
    }
  )

  # Check every tree before deleting anything. Stack order puts children first.
  $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
  $entries = [Collections.Generic.Stack[IO.FileSystemInfo]]::new()
  foreach ($target in $targets) { $pending.Push($target) }
  while ($pending.Count) {
    $directory = $pending.Pop()
    Assert-UnlinkedPath $directory.FullName
    foreach ($entry in $directory.EnumerateFileSystemInfos()) {
      if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing to clean a link or junction at $($entry.FullName)"
      }
      $entries.Push($entry)
      if ($entry -is [IO.DirectoryInfo]) { $pending.Push($entry) }
    }
  }

  if (!$entries.Count) {
    Write-Host 'No generated files to clean.'
    return
  }

  # Recheck each path and delete non-recursively so new contents are never swept up.
  while ($entries.Count) {
    $entry = $entries.Pop()
    Assert-UnlinkedPath $entry.FullName
    $entry.Delete()
  }
  foreach ($target in $targets) {
    Assert-UnlinkedPath $target.FullName
    if ($target.GetFileSystemInfos().Length) { throw "New files appeared during cleanup of $($target.FullName)" }
    Write-Host "Cleaned $($target.FullName)"
  }
}
finally { $cleanLock.Dispose() }
