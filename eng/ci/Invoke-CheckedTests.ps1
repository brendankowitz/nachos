[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Portable', 'Sql', 'Schema', 'Infra')] [string] $Slice,
    # One of the parallel parts of the Sql or Schema slice (TestParts.ps1); empty runs the whole slice.
    [string] $Part,
    # With -Part: where to append the step outputs the final job checks.
    [string] $OutputFile
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'TestResults.ps1')

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$portableProjects = @(
    'Nachos.Abstractions.Tests', 'Nachos.Api.Tests', 'Nachos.Architecture.Tests',
    'Nachos.Client.Tests', 'Nachos.Core.Tests', 'Nachos.DataLayer.InMemory.Tests',
    'Nachos.DataLayer.SqlServer.Tests',
    'Nachos.Cli.Tests', 'Nachos.AppHost.Tests', 'Nachos.DocsGen.Tests', 'Nachos.Worker.Tests',
    'Nachos.Evals.Tests'
)
# A test project lives at test/<name>/<name>.csproj unless this map places it elsewhere.
$projectPaths = @{ 'Nachos.Evals.Tests' = 'test/evals/Nachos.Evals.Tests/Nachos.Evals.Tests.csproj' }
function Get-TestProjectPath {
    param([string] $Project)
    if ($projectPaths.ContainsKey($Project)) { return $projectPaths[$Project] }
    return "test/$Project/$Project.csproj"
}
[xml] $solution = Get-Content (Join-Path $root 'Nachos.slnx') -Raw
$declaredTests = @($solution.SelectNodes('//Project/@Path') | Where-Object {
    $_.Value.StartsWith('test/') -and $_.Value.EndsWith('.csproj') -and
    $_.Value -ne 'test/Nachos.Testing/Nachos.Testing.csproj' -and
    $_.Value -ne 'test/Nachos.Benchmarks/Nachos.Benchmarks.csproj' -and
    $_.Value -ne 'test/evals/Nachos.Evals/Nachos.Evals.csproj'
} | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Value) })
# Nachos.Testing and the hand-run console apps Nachos.Benchmarks and Nachos.Evals
# explicitly declare IsTestProject=false. Every other test project must have a lane; adding a
# project requires updating this routing.
if (Compare-Object ($portableProjects + 'Nachos.Infra.Tests' | Sort-Object) ($declaredTests | Sort-Object)) {
    throw 'Solution test projects changed: update the complete CI lane mapping.'
}
$filters = @{}
. (Join-Path $PSScriptRoot 'TestParts.ps1')
if ($Part -and -not $CiTestSlices.ContainsKey($Slice)) { throw "Slice $Slice has no parts." }
$env:NACHOS_DOCSGEN_TEST_ROOT = $root
switch ($Slice) {
    Portable {
        $projects = $portableProjects
        # These mixed projects declare no Category traits. Their complete, unfiltered
        # projects also run in Sql; a failing/new Docker test is never excluded there.
        $sqlPortable = @(
            'DacpacCatalogTests', 'DatabaseOptionsTests', 'DeployReportClassifierTests',
            'DeployScriptAnalysisTests', 'NoEfMigrationsTests', 'SchemaDeployerGuardTests',
            'SchemaGateTests', 'SqlFilterCompilerTests'
        )
        $filters['Nachos.DataLayer.SqlServer.Tests'] = ($sqlPortable | ForEach-Object {
            "FullyQualifiedName~Nachos.DataLayer.SqlServer.Tests.$_."
        }) -join '|'
        $filters['Nachos.Cli.Tests'] = 'FullyQualifiedName!~.GrantCommandTests.&FullyQualifiedName!~.SchemaCommandTests.&FullyQualifiedName!~.ServerErrorDisclosureTests.&FullyQualifiedName!~.EmbeddingCommandTests.&FullyQualifiedName!~.McpSqlServerTests.'
        $filters['Nachos.AppHost.Tests'] = 'FullyQualifiedName!~.AppHostSmokeTests.&FullyQualifiedName!~.AppHostDreamSmokeTests.'
    }
    Sql { $projects = @('Nachos.DataLayer.SqlServer.Tests', 'Nachos.Cli.Tests', 'Nachos.AppHost.Tests') }
    Schema {
        $projects = @('Nachos.DataLayer.SqlServer.Tests', 'Nachos.Cli.Tests')
        foreach ($project in $projects) {
            $filters[$project] = Get-CiTestFilter @{ Base = $CiTestSlices.Schema.Base[$project]; Match = @(); Not = @() }
        }
    }
    Infra { $projects = @('Nachos.Infra.Tests') }
}
$sliceProjects = $projects
$selections = @{}
if ($Part) {
    if (-not $CiTestSlices[$Slice].Parts.Contains($Part)) { throw "Slice $Slice has no part '$Part'." }
    $projects = @($CiTestSlices[$Slice].Parts[$Part] | ForEach-Object { $_.Project })
    foreach ($project in $projects) {
        $selections[$project] = Get-CiTestSelection $Slice $Part $project
        $filters[$project] = Get-CiTestFilter $selections[$project]
        if (-not $filters[$project]) { $filters.Remove($project) }
    }
}

# Every test discovery finds, unfiltered (--list-tests ignores --filter).
function Get-ListedTests {
    param([string] $Project)
    $output = @(& dotnet test (Join-Path $root "test/$Project/$Project.csproj") -c Release --no-build --no-restore --list-tests)
    if ($LASTEXITCODE -ne 0) { throw "Listing the tests of $Project failed." }
    $names = @($output | Where-Object { $_ -match '^    \S' } | ForEach-Object { $_.Trim() })
    if (-not $names) { throw "$Project lists no tests." }
    return $names
}

$failedSuites = 0
$ran = 0
foreach ($project in $projects) {
    try {
        $projectPath = Join-Path $root (Get-TestProjectPath $project)
        $results = Join-Path $root "artifacts/ci/tests/$Slice/$project"
        if (Test-Path $results) { throw "Refusing stale test results: $results" }
        New-Item -ItemType Directory -Path $results | Out-Null
        $arguments = @(
            'test', $projectPath, '-c', 'Release', '--no-build', '--no-restore',
            '--logger', 'trx;LogFileName=results.trx', '--logger', 'console;verbosity=normal',
            '--results-directory', $results
        )
        if ($filters.ContainsKey($project)) { $arguments += @('--filter', $filters[$project]) }
        Write-Host "TEST $project / $Slice / filter=$(if ($filters.ContainsKey($project)) { $filters[$project] } else { '<all>' })"
        & dotnet @arguments
        $nativeExit = $LASTEXITCODE
        Assert-CiTestResult -Path (Join-Path $results 'results.trx') -Suite $project -NativeExitCode $nativeExit
        if ($Part) {
            [xml] $trx = Get-Content -LiteralPath (Join-Path $results 'results.trx') -Raw
            $names = @($trx.SelectNodes('//*[local-name()="UnitTestResult"]') | ForEach-Object { $_.testName })
            $ran += Assert-CiPartRan $selections[$project] (Get-ListedTests $project) $names "$project in part $Part"
        }
    }
    catch {
        # Run every selected suite, but make any failure fail this step and job.
        [Console]::Error.WriteLine($_.Exception.Message)
        $failedSuites++
    }
}
if ($failedSuites) { throw "$failedSuites suite(s) failed in $Slice." }
if ($Part) {
    $listed = 0
    foreach ($project in $sliceProjects) {
        $base = if ($CiTestSlices[$Slice].Base.ContainsKey($project)) { @($CiTestSlices[$Slice].Base[$project]) } else { @() }
        $selection = @{ Base = $base; Match = @(); Not = @() }
        $listed += (Get-CiSelectedTestMethods $selection (Get-ListedTests $project)).Count
    }
    Write-Host "Part $Part of $Slice ran $ran of $listed listed test methods."
    if ($OutputFile) { Add-Content -LiteralPath $OutputFile -Value "listed=$listed", "ran_$Part=$ran" }
}
