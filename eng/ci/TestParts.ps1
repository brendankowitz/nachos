# How the Docker-backed CI slices are split into parallel parts. Dot-sourced by Invoke-CheckedTests.ps1 and the gate.
#
# A part takes, per project, the tests whose fully qualified name contains one of its Match patterns and that no earlier
# part of that project took. The last part of each project has no pattern, so it takes everything left: a new test class
# cannot fall out. Base is the slice's own selection (none = the whole project).

$sqlTests = 'Nachos.DataLayer.SqlServer.Tests'
$CiTestSlices = @{
    Sql = @{
        Base = @{}
        Parts = [ordered]@{
            deployer = @(@{ Project = $sqlTests; Match = @('.SchemaDeployerTests.') })
            schema = @(@{ Project = $sqlTests; Match = @('Schema', 'FullText') })
            rest = @(@{ Project = $sqlTests; Match = @() })
            tools = @(@{ Project = 'Nachos.Cli.Tests'; Match = @() }, @{ Project = 'Nachos.AppHost.Tests'; Match = @() })
        }
    }
    Schema = @{
        Base = @{
            $sqlTests = @('.DacpacCatalogTests.', '.DatabaseOptionsTests.', '.SchemaDeployerTests.', '.SqlSchemaTransitionTests.')
            'Nachos.Cli.Tests' = @('.SchemaCommandTests.')
        }
        Parts = [ordered]@{
            deployer = @(@{ Project = $sqlTests; Match = @('.SchemaDeployerTests.') })
            rest = @(@{ Project = $sqlTests; Match = @() }, @{ Project = 'Nachos.Cli.Tests'; Match = @() })
        }
    }
}

# The selection of one project in one part: what the part's filter is built from and what its run is checked against.
function Get-CiTestSelection {
    param([string] $Slice, [string] $Part, [string] $Project)
    $definition = $CiTestSlices[$Slice]
    if (-not $definition.Parts.Contains($Part)) { throw "Slice $Slice has no part '$Part'." }
    $earlier = @()
    foreach ($name in $definition.Parts.Keys) {
        $entry = @($definition.Parts[$name] | Where-Object { $_.Project -eq $Project })
        if ($name -eq $Part) {
            if (-not $entry) { throw "Part $Part of slice $Slice does not run $Project." }
            $base = if ($definition.Base.ContainsKey($Project)) { @($definition.Base[$Project]) } else { @() }
            return @{ Base = $base; Match = @($entry[0].Match); Not = $earlier }
        }
        if ($entry) { $earlier += @($entry[0].Match) }
    }
}

# vstest's '~' is a case-insensitive "contains" on the fully qualified name; Test-CiTestSelection mirrors it.
function Get-CiTestFilter {
    param([hashtable] $Selection)
    $clauses = @()
    foreach ($any in @($Selection.Base), @($Selection.Match)) {
        if ($any.Count) { $clauses += '(' + (($any | ForEach-Object { "FullyQualifiedName~$_" }) -join '|') + ')' }
    }
    $clauses += @($Selection.Not | ForEach-Object { "FullyQualifiedName!~$_" })
    return $clauses -join '&'
}

function Test-CiTestSelection {
    param([hashtable] $Selection, [string] $Name)
    $contains = { param($pattern) $Name.Contains($pattern, [StringComparison]::OrdinalIgnoreCase) }
    foreach ($any in @($Selection.Base), @($Selection.Match)) {
        if ($any.Count -and -not ($any | Where-Object { & $contains $_ })) { return $false }
    }
    return -not ($Selection.Not | Where-Object { & $contains $_ })
}

# The selected methods of some display names. The selection applies to the method name, as vstest's filter does: a theory's
# arguments are part of its display name and may contain a pattern. Theory rows are counted as one method: discovery does not list the rows of data it cannot serialize.
function Get-CiSelectedTestMethods {
    param([hashtable] $Selection, [string[]] $DisplayNames)
    $all = Get-CiTestMethods $DisplayNames
    $selected = Get-CiTestMethods @($all | Where-Object { Test-CiTestSelection $Selection $_ })
    return ,$selected
}

function Get-CiTestMethods {
    param([string[]] $DisplayNames)
    $methods = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $DisplayNames) { [void] $methods.Add(($name -replace '\(.*$', '').Trim()) }
    return ,$methods
}

function Assert-CiPartRan {
    param([hashtable] $Selection, [string[]] $Listed, [string[]] $Ran, [string] $Context)
    $expected = Get-CiSelectedTestMethods $Selection $Listed
    $actual = Get-CiTestMethods $Ran
    if ($expected.Count -eq 0) { throw "$Context selects no listed test." }
    $missing = @($expected | Where-Object { -not $actual.Contains($_) })
    $extra = @($actual | Where-Object { -not $expected.Contains($_) })
    if ($missing -or $extra) {
        throw "$Context ran $($actual.Count) test methods but its selection lists $($expected.Count). Missing: $($missing -join ', '). Unexpected: $($extra -join ', ')."
    }
    return $expected.Count
}

# The final job's check, over GitHub's 'needs' context of the matrix job.
function Assert-CiPartsGate {
    param([string] $Slice, $Job)
    if ($Job.result -cne 'success') { throw "The $Slice parts did not all succeed: $($Job.result)." }
    $outputs = @{}
    foreach ($property in $Job.outputs.PSObject.Properties) { $outputs[$property.Name] = $property.Value }
    $listed = [int] $outputs['listed']
    if ($listed -le 0) { throw "No part reported the number of listed $Slice tests." }
    $sum = 0
    foreach ($part in $CiTestSlices[$Slice].Parts.Keys) {
        $ran = [int] $outputs["ran_$part"]
        if ($ran -le 0) { throw "Part $part of slice $Slice reported no tests." }
        Write-Host "$Slice part $part ran $ran test methods."
        $sum += $ran
    }
    if ($sum -ne $listed) { throw "$Slice lists $listed test methods but the parts ran $sum." }
    Write-Host "$Slice : all $listed listed test methods ran exactly once."
}
