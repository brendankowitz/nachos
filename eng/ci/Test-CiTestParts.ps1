# Offline guards for the split: no Docker and no build.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'TestParts.ps1')
$script:checks = 0
function Assert-That { param([bool] $Condition, [string] $Message) if (-not $Condition) { throw $Message }; $script:checks++ }
function Assert-Fails { param([scriptblock] $Action, [string] $Message) $failed = $false; try { & $Action | Out-Null } catch { $failed = $true }; Assert-That $failed $Message }

# Names that hit each pattern, none, and several: every one a slice selects belongs to exactly one part.
$names = @(
    'N.SchemaDeployerTests.A', 'N.SchemaDeployerGuardTests.B', 'N.Schema.M2SchemaTests.C', 'N.FullTextIndexTests.D',
    'N.ANewClassOutsideEveryPatternTests.E', 'N.DacpacCatalogTests.F', 'N.SchemaCommandTests.G', 'N.schemadeployertests.h'
)
foreach ($slice in $CiTestSlices.Keys) {
    $definition = $CiTestSlices[$slice]
    $projects = @($definition.Parts.Values | ForEach-Object { $_ } | ForEach-Object { $_.Project } | Sort-Object -Unique)
    foreach ($project in $projects) {
        $owners = @($definition.Parts.Keys | Where-Object { @($definition.Parts[$_] | Where-Object { $_.Project -eq $project }) })
        $last = @($definition.Parts[$owners[-1]] | Where-Object { $_.Project -eq $project })[0]
        Assert-That ($last.Match.Count -eq 0) "$slice/$project has no catch-all last part."
        foreach ($owner in $owners[0..($owners.Count - 1)] | Select-Object -SkipLast 1) {
            Assert-That (@($definition.Parts[$owner] | Where-Object { $_.Project -eq $project })[0].Match.Count -gt 0) "$slice/$project has two catch-all parts."
        }
        $base = if ($definition.Base.ContainsKey($project)) { @($definition.Base[$project]) } else { @() }
        foreach ($name in $names) {
            $expected = [int] (Test-CiTestSelection @{ Base = $base; Match = @(); Not = @() } $name)
            $takers = @($owners | Where-Object { Test-CiTestSelection (Get-CiTestSelection $slice $_ $project) $name })
            Assert-That ($takers.Count -eq $expected) "$slice/$project $name is in $($takers.Count) parts."
        }
    }
}

$rest = Get-CiTestSelection Sql rest 'Nachos.DataLayer.SqlServer.Tests'
Assert-That ((Get-CiTestFilter $rest) -ceq 'FullyQualifiedName!~.SchemaDeployerTests.&FullyQualifiedName!~Schema&FullyQualifiedName!~FullText') 'The rest filter changed.'
$listed = @('N.ATests.One', 'N.ATests.Rows(value: 1)', 'N.ATests.Rows(value: 2)', 'N.SchemaTests.Other')
Assert-That ((Assert-CiPartRan $rest $listed @('N.ATests.One', 'N.ATests.Rows(value: ".")') 'ok') -eq 2) 'A complete part was not accepted.'
$argument = @('N.ATests.Script(sql: "MERGE [SchemaVersion]")')
Assert-That ((Assert-CiPartRan $rest $argument $argument 'argument') -eq 1) 'A pattern inside a theory argument changed the selection.'
Assert-Fails { Assert-CiPartRan $rest $listed @('N.ATests.One') 'short' } 'A test that did not run was accepted.'
Assert-Fails { Assert-CiPartRan $rest $listed @('N.ATests.One', 'N.ATests.Rows', 'N.SchemaTests.Other') 'wide' } 'A filter that ran another part''s test was accepted.'
Assert-Fails { Assert-CiPartRan $rest @('N.SchemaTests.Other') @() 'empty' } 'A part with no tests was accepted.'

function New-Job {
    param([string] $Result = 'success', [hashtable] $Outputs)
    return [pscustomobject] @{ result = $Result; outputs = [pscustomobject] $Outputs }
}
$good = @{ listed = '10'; ran_deployer = '1'; ran_schema = '2'; ran_rest = '3'; ran_tools = '4' }
Assert-CiPartsGate Sql (New-Job -Outputs $good); $script:checks++
foreach ($result in 'failure', 'cancelled', 'skipped') { Assert-Fails { Assert-CiPartsGate Sql (New-Job $result $good) } "A $result part was accepted." }
foreach ($change in @{ ran_rest = '2' }, @{ ran_rest = '0' }, @{ ran_tools = '' }, @{ listed = '' }, @{ listed = '11' }) {
    $outputs = $good.Clone()
    foreach ($key in $change.Keys) { $outputs[$key] = $change[$key] }
    Assert-Fails { Assert-CiPartsGate Sql (New-Job -Outputs $outputs) } "Bad outputs were accepted: $($change.Keys)."
}
Write-Host "Test part checks: $script:checks passed."
