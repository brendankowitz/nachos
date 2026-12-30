# The final job of a split slice: NEEDS_JSON is GitHub's toJSON(needs), holding exactly the matrix job of the parts.
param([Parameter(Mandatory)] [ValidateSet('Sql', 'Schema')] [string] $Slice)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'TestParts.ps1')
$jobs = @(($env:NEEDS_JSON | ConvertFrom-Json).PSObject.Properties)
if ($jobs.Count -ne 1) { throw "Expected the parts job and nothing else in needs, found $($jobs.Count)." }
Assert-CiPartsGate $Slice $jobs[0].Value
