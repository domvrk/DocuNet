<#
.SYNOPSIS
    Builds the solution once, then runs all test projects in parallel against that build.

.DESCRIPTION
    The one command to verify a change locally. DocuNet.slnx is built a single time (warnings are errors), and the
    Core, Imaging and Pdf test projects then run side by side with --no-build, so nothing is compiled twice.

    The output of each test project is shown in one piece when it finishes, followed by a summary. Every project runs
    to completion even if another one fails.

    Works with Windows PowerShell 5.1 and with PowerShell 7+ on Windows, Linux and macOS.

    Exit code: 0 if everything passed, otherwise 1.

.PARAMETER Configuration
    The configuration to build and test: Release (default, as in CI) or Debug.

.PARAMETER SkipTiming
    Leaves out the tests marked [Trait("Category", "Timing")], which depend on wall-clock time or garbage collection
    and can fail on a busy machine. CI still runs them.

.PARAMETER SkipPerformance
    Leaves out the tests marked [Trait("Category", "Performance")] (a 100 MB conversion), as CI does.

.PARAMETER IncludeAot
    Also publishes tools/AotSmokeTest with Native AOT for this machine and runs it. This compiles the libraries again
    for the native target and needs the platform's native toolchain (e.g. the Visual Studio C++ tools, or clang).

.EXAMPLE
    ./tools/verify.ps1 -SkipPerformance

    Runs the same tests as CI.

.EXAMPLE
    ./tools/verify.ps1 -SkipPerformance -SkipTiming

    The most reliable choice while other builds or agents are using the machine.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/verify.ps1 -SkipPerformance -IncludeAot

    Runs the tests and the Native AOT smoke test from any shell on Windows.
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string] $Configuration = 'Release',

    [switch] $SkipTiming,

    [switch] $SkipPerformance,

    [switch] $IncludeAot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$testProjects = 'DocuNet.Core.Tests', 'DocuNet.Imaging.Tests', 'DocuNet.Pdf.Tests'
$results = New-Object System.Collections.Generic.List[object]
$runs = @()
$originalPath = $env:PATH
$total = [System.Diagnostics.Stopwatch]::StartNew()

function Add-Result([string] $Step, [int] $ExitCode, [TimeSpan] $Elapsed) {
    $status = if ($ExitCode -eq 0) { 'Passed' } else { "FAILED (exit code $ExitCode)" }
    $results.Add([pscustomobject]@{ Step = $Step; ExitCode = $ExitCode; Status = $status; Seconds = $Elapsed.TotalSeconds })
}

# Prints the summary and returns the exit code of the script.
function Write-Summary {
    Write-Host "`n=== Summary ($Configuration, $($total.Elapsed.TotalSeconds.ToString('F1')) s) ==="
    foreach ($result in $results) {
        $color = if ($result.ExitCode -eq 0) { 'Green' } else { 'Red' }
        Write-Host ('{0,-24} {1,7:F1} s  {2}' -f $result.Step, $result.Seconds, $result.Status) -ForegroundColor $color
    }

    if (@($results | Where-Object { $_.ExitCode -ne 0 }).Count -gt 0) { return 1 }
    return 0
}

$logDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "docunet-verify-$([Guid]::NewGuid().ToString('N'))"

# All paths below are relative to the repository root, so that none needs quoting.
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    # ---- Build, once
    Write-Host "=== Build ($Configuration) ==="
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    & dotnet build DocuNet.slnx -c $Configuration --nologo | Out-Host
    Add-Result 'Build' $LASTEXITCODE $clock.Elapsed
    if ($LASTEXITCODE -ne 0) {
        exit (Write-Summary)
    }

    # ---- Tests, in parallel
    $filters = @()
    if ($SkipTiming) { $filters += 'Category!=Timing' }
    if ($SkipPerformance) { $filters += 'Category!=Performance' }

    New-Item -ItemType Directory -Path $logDirectory | Out-Null
    Write-Host "`n=== Test: $($testProjects -join ', ') ==="
    $workingDirectory = [WildcardPattern]::Escape($PWD.ProviderPath) # Start-Process would expand [ ] in the path
    foreach ($project in $testProjects) {
        $arguments = @('test', "tests/$project/$project.csproj", '-c', $Configuration, '--no-build', '--nologo')
        if ($filters.Count -gt 0) { $arguments += @('--filter', ($filters -join '&')) }

        $log = Join-Path $logDirectory "$project.log"
        $processClock = [System.Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process dotnet -ArgumentList $arguments -WorkingDirectory $workingDirectory -NoNewWindow -PassThru `
            -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        $null = $process.Handle # Windows PowerShell loses the exit code unless the handle is opened while running
        $runs += [pscustomobject]@{ Project = $project; Process = $process; Clock = $processClock; Log = $log; Reported = $false }
    }

    while ($pending = @($runs | Where-Object { -not $_.Reported })) {
        foreach ($run in $pending) {
            if (-not $run.Process.WaitForExit(100)) { continue }

            $run.Process.WaitForExit()
            $elapsed = $run.Clock.Elapsed # not Process.StartTime, which throws on Linux once the process has exited
            $run.Reported = $true
            Write-Host "`n--- $($run.Project) ---"
            Get-Content -LiteralPath $run.Log, "$($run.Log).err" -Encoding UTF8 | Out-Host
            Add-Result $run.Project $run.Process.ExitCode $elapsed
        }
    }

    # ---- Native AOT smoke test
    if ($IncludeAot) {
        Write-Host "`n=== Native AOT smoke test ==="
        # On Windows the AOT targets locate the linker with vswhere.exe, which is only on the PATH of a developer prompt.
        if (${env:ProgramFiles(x86)}) {
            $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer'
            if (Test-Path -LiteralPath $installer) { $env:PATH += [System.IO.Path]::PathSeparator + $installer }
        }

        $clock.Restart()
        & dotnet publish tools/AotSmokeTest/AotSmokeTest.csproj -c $Configuration --use-current-runtime -o tools/AotSmokeTest/bin/aot --nologo | Out-Host
        if ($LASTEXITCODE -eq 0) {
            $suffix = if ([System.IO.Path]::DirectorySeparatorChar -eq '\') { '.exe' } else { '' }
            & "./tools/AotSmokeTest/bin/aot/AotSmokeTest$suffix" | Out-Host
        }

        Add-Result 'Native AOT smoke test' $LASTEXITCODE $clock.Elapsed
    }

    exit (Write-Summary)
}
finally {
    $env:PATH = $originalPath

    # After Ctrl+C, do not leave test runs behind.
    foreach ($run in $runs) {
        if (-not $run.Process.HasExited) { $run.Process.Kill(); $run.Process.WaitForExit() }
    }

    if (Test-Path -LiteralPath $logDirectory) { Remove-Item -LiteralPath $logDirectory -Recurse -Force -ErrorAction SilentlyContinue }
    Pop-Location
}
