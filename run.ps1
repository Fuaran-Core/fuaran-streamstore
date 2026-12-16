#Requires -Version 7.0
<#
.SYNOPSIS
    Check the Fuaran.StreamStore repository: tools, the publication boundary, formatting, build, the five packages and
    the suites on .NET, the shared suite under Fable, and the proof leg.

.DESCRIPTION
    Drop into this directory and run one command: `pwsh ./run.ps1`. Needs PowerShell 7, git, the .NET SDK that
    global.json pins, and Node 22 or later (for the Fable stage). Stages, in order; the first failure stops the run and
    exits non-zero, naming the stage:

      1. tools     dotnet tool restore (Fantomas, Fable).
      2. boundary  the publication-boundary sweep: every tracked file, and every untracked file git does not ignore,
                   read line by line against the rules in tests/Fuaran.StreamStore.Tests/publication-boundary.json.
                   Each rule must first match its own example, so no rule can be edited into silence.
      3. format    fantomas --check over src/ and tests/.
      4. build     dotnet build Fuaran.StreamStore.slnx.
      5. tests     the five packages packed to artifacts/pack/, then three Expecto suites. The main suite: the shared
                   cases (replies, the store and its capabilities, the binding, the law kit over the memory store, a
                   store that holds and a store that declares it survives a restart, and each broken store failing the
                   law named against it), and the package cases, which read the nupkgs just packed (their dependency
                   sets, their fable/ sources) and the store's public shape. The SQLite suite (.NET only): the law kit
                   over the SQLite store, on one handle and on two handles over one file, the store's own cases, and
                   child processes of the suite racing one head and killed mid-act. Its database files go under
                   artifacts/sqlite-tests/ and are removed when it ends. The file store's suite (.NET only): the law
                   kit over the file store, on one handle, on two handles in one process and with every handle in a
                   child process; the file's form against the committed fixtures; the store's own cases; and child
                   processes holding, releasing, racing for and killed holding a stream. Its directories go under
                   artifacts/files-tests/ and are removed when it ends.
      6. fable     the shared cases under Fable: tests/Fuaran.StreamStore.Tests/Node transpiled with the repository's
                   `fable` tool (it compiles the three Fable-clean libraries from their sources, by project reference)
                   and run under Node. The SQLite and file stores are .NET only and are not reached. The differential
                   against the proved model and the law kit over it are among the shared cases.
      7. proofs    the proof leg, pwsh ./proofs/check.ps1: the pinned kit checks the model of the store from a cold
                   cache, holds the committed extraction byte for byte, builds the generated oracle project, runs the
                   Fable oracle under Node, and runs the .NET host's Proofs.Oracle, Proofs.Laws and Proofs.Ladder
                   families. It downloads the kit and the prover it pins on first use, each verified against its
                   sha256. One run of the model by default; -ProofRuns 3 -Strict is the recorded form. A contributor
                   without the prover, or offline, passes -SkipProofs: every other stage still runs, and the run names
                   the proof stage as SKIPPED, on its own line and again at the end.

    Every stage seeds $global:LASTEXITCODE before it runs, so a stage that is skipped, or that runs no native command,
    cannot inherit another stage's verdict. A skipped stage reports SKIPPED, never PASS.

.PARAMETER SkipFormat
    Skip stage 3 while iterating.

.PARAMETER SkipBuild
    Skip stage 4. Stage 5 then builds what it needs itself.

.PARAMETER SkipTests
    Skip stage 5.

.PARAMETER SkipFable
    Skip stage 6.

.PARAMETER SkipProofs
    Skip stage 7. CI runs the leg as a job of its own, on Linux, and passes it to the other jobs.

.PARAMETER ProofRuns
    How many cold runs of the model stage 7 makes (default 1).

.PARAMETER Strict
    Make an incomplete declaration in proofs/modules.json red in stage 7.

.PARAMETER KitAsset
    A local copy of the pinned kit asset for stage 7 to use instead of downloading it; it is held to the same sha256.
#>
[CmdletBinding()]
param(
    [switch] $SkipFormat,
    [switch] $SkipBuild,
    [switch] $SkipTests,
    [switch] $SkipFable,
    [switch] $SkipProofs,
    [ValidateRange(1, 9)]
    [int] $ProofRuns = 1,
    [switch] $Strict,
    [string] $KitAsset
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Write-Stage([string] $Name) { Write-Host "`n=== $Name ===" -ForegroundColor Cyan }
$skipped = [System.Collections.Generic.List[string]]::new()
function Write-Skip([string] $Name, [string] $Why) {
    $skipped.Add($Name)
    Write-Host "`n=== ${Name}: SKIPPED ($Why) ===" -ForegroundColor Yellow
}

function Stop-OnFailure([string] $Name) {
    if ($global:LASTEXITCODE -ne 0) {
        Write-Host "FAIL - $Name (exit $global:LASTEXITCODE)" -ForegroundColor Red
        exit $global:LASTEXITCODE
    }
    Write-Host "PASS - $Name" -ForegroundColor Green
}

$packages = @(
    "Fuaran.StreamStore",
    "Fuaran.StreamStore.Bound",
    "Fuaran.StreamStore.Files",
    "Fuaran.StreamStore.Sqlite",
    "Fuaran.StreamStore.Testing"
)

# 1. tools
Write-Stage "tools"
$global:LASTEXITCODE = 0
dotnet tool restore
Stop-OnFailure "tools"

# 2. boundary
Write-Stage "boundary"
$global:LASTEXITCODE = 0
$rulesPath = "tests/Fuaran.StreamStore.Tests/publication-boundary.json"
$rules = @((Get-Content -Raw -LiteralPath $rulesPath | ConvertFrom-Json).rules)
if ($rules.Count -eq 0) {
    Write-Host "the rule file $rulesPath holds no rule: a sweep of nothing would pass" -ForegroundColor Red
    $global:LASTEXITCODE = 1
}
$compiled = @(
    foreach ($rule in $rules) {
        $regex = [regex]::new($rule.pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if (-not $regex.IsMatch($rule.example)) {
            Write-Host "rule '$($rule.id)' does not match its own example: '$($rule.example)'" -ForegroundColor Red
            $global:LASTEXITCODE = 1
        }
        [pscustomobject]@{ Id = $rule.id; Regex = $regex; Say = $rule.say }
    }
)
$files = @(git -c core.quotepath=off ls-files --cached --others --exclude-standard)
if ($LASTEXITCODE -ne 0) { Stop-OnFailure "boundary (git ls-files)" }
$swept = 0
$hits = 0
foreach ($file in $files) {
    if ($file -eq $rulesPath -or -not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path $PSScriptRoot $file))
    if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { continue }
    $swept++
    $lines = [System.Text.Encoding]::UTF8.GetString($bytes) -split "`r`n|`n|`r"
    for ($i = 0; $i -lt $lines.Count; $i++) {
        foreach ($rule in $compiled) {
            if ($rule.Regex.IsMatch($lines[$i])) {
                Write-Host "${file}:$($i + 1): [$($rule.Id)] $($rule.Say)" -ForegroundColor Red
                $hits++
            }
        }
    }
}
Write-Host "swept $swept file(s) against $($compiled.Count) rule(s): $hits finding(s)"
if ($hits -gt 0) { $global:LASTEXITCODE = 1 }
Stop-OnFailure "boundary"

# 3. format
if ($SkipFormat) {
    Write-Skip "format" "-SkipFormat"
}
else {
    Write-Stage "format"
    $global:LASTEXITCODE = 0
    dotnet fantomas --check src tests
    Stop-OnFailure "format"
}

# 4. build
if ($SkipBuild) {
    Write-Skip "build" "-SkipBuild"
}
else {
    Write-Stage "build"
    $global:LASTEXITCODE = 0
    dotnet build Fuaran.StreamStore.slnx --nologo -c Debug
    Stop-OnFailure "build"
}

# 5. tests
if ($SkipTests) {
    Write-Skip "tests" "-SkipTests"
}
else {
    Write-Stage "tests"
    $packOut = Join-Path "artifacts" "pack"
    if (Test-Path -LiteralPath $packOut) { Remove-Item -LiteralPath $packOut -Recurse -Force }
    foreach ($package in $packages) {
        $global:LASTEXITCODE = 0
        $project = Join-Path "src" $package "$package.fsproj"
        if ($SkipBuild) {
            dotnet pack $project -c Debug -o $packOut --nologo
        }
        else {
            dotnet pack $project -c Debug -o $packOut --nologo --no-build
        }
        Stop-OnFailure "tests (pack src/$package)"
    }

    foreach ($suite in @("Fuaran.StreamStore.Tests", "Fuaran.StreamStore.Sqlite.Tests", "Fuaran.StreamStore.Files.Tests")) {
        $global:LASTEXITCODE = 0
        if ($SkipBuild) {
            dotnet run --project (Join-Path "tests" $suite) -c Debug -- --summary
        }
        else {
            dotnet run --project (Join-Path "tests" $suite) -c Debug --no-build -- --summary
        }
        Stop-OnFailure "tests ($suite)"
    }
}

# 6. fable
if ($SkipFable) {
    Write-Skip "fable" "-SkipFable"
}
else {
    Write-Stage "fable"
    $nodeProject = Join-Path "tests" "Fuaran.StreamStore.Tests" "Node"
    $nodeOut = Join-Path $nodeProject "output"
    $global:LASTEXITCODE = 0
    dotnet fable (Join-Path $nodeProject "Fuaran.StreamStore.Tests.Node.fsproj") -o $nodeOut --noCache
    Stop-OnFailure "fable (transpile tests/Fuaran.StreamStore.Tests/Node)"

    $global:LASTEXITCODE = 0
    $node = Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $node) {
        Write-Host "the Node runner needs node, and there is no node on PATH" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $nodeOut "Main.js")
    }
    Stop-OnFailure "fable (the shared cases under Node)"
}

# 7. proofs
if ($SkipProofs) {
    Write-Skip "proofs" "-SkipProofs"
}
else {
    Write-Stage "proofs"
    $legArgs = @("-Runs", $ProofRuns)
    if ($Strict) { $legArgs += "-Strict" }
    if ($KitAsset) { $legArgs += @("-KitAsset", $KitAsset) }
    $global:LASTEXITCODE = 0
    pwsh -NoProfile -File (Join-Path "proofs" "check.ps1") @legArgs
    Stop-OnFailure "proofs"
}

if ($skipped.Count -gt 0) {
    Write-Host "`nEvery stage that ran passed. SKIPPED, and not checked by this run: $($skipped -join ', ')." -ForegroundColor Yellow
}
else {
    Write-Host "`nEvery stage passed." -ForegroundColor Green
}
