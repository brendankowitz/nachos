$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$summaryWasPresent = Test-Path Env:GITHUB_STEP_SUMMARY
$previousSummary = $env:GITHUB_STEP_SUMMARY
try {
Remove-Item Env:GITHUB_STEP_SUMMARY -ErrorAction SilentlyContinue
. (Join-Path $PSScriptRoot 'TestResults.ps1')
$directory = Join-Path $PSScriptRoot "../../artifacts/ci/helper-tests/$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$path = Join-Path $directory 'fixture.trx'
$count = 0
function Check {
    param([string] $Name, [scriptblock] $Body, [bool] $ShouldFail = $false)
    $failed = $false
    try { & $Body } catch { $failed = $true }
    if ($failed -ne $ShouldFail) { throw "CI helper regression: $Name (expected failure=$ShouldFail, actual=$failed)." }
    Write-Host "PASS $Name"
    $script:count++
}
# Like Check with ShouldFail, but the failure must be the intended one: its message must match $Pattern (a regex).
function CheckFails {
    param([string] $Name, [string] $Pattern, [scriptblock] $Body)
    $message = $null
    try { & $Body } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "CI helper regression: $Name (expected failure, but it passed)." }
    if ($message -cnotmatch $Pattern) { throw "CI helper regression: $Name (failed with '$message', expected /$Pattern/)." }
    Write-Host "PASS $Name"
    $script:count++
}
function Write-Fixture {
    param([string] $Results, [string] $Counters)
    Set-Content $path "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>$Results</Results><ResultSummary><Counters $Counters /></ResultSummary></TestRun>"
}
try {
    Check 'missing TRX fails even when dotnet exits zero' {
        Assert-CiTestResult -Path $path -Suite fixture -NativeExitCode 0
    } $true
    Write-Fixture '' 'total="0" executed="0" passed="0" failed="0"'
    Check 'zero tests fails' { Assert-CiTestResult $path fixture 0 } $true
    Write-Fixture '<UnitTestResult testName="ok" outcome="Passed" />' 'total="1" executed="1" passed="1" failed="0"'
    Check 'actual passing result succeeds' { Assert-CiTestResult $path fixture 0 }
    Check 'raw runner failure remains failure' { Assert-CiTestResult $path fixture 3 } $true
    Write-Fixture '<UnitTestResult testName="bad" outcome="Failed" />' 'total="1" executed="1" passed="0" failed="1"'
    Check 'failed result cannot be masked by zero exit' { Assert-CiTestResult $path fixture 0 } $true
    Write-Fixture '<UnitTestResult testName="ok" outcome="Passed" />' 'total="2" executed="1" passed="1" failed="0"'
    Check 'incomplete results fail' { Assert-CiTestResult $path fixture 0 } $true
    Write-Fixture '<UnitTestResult testName="ok" outcome="Passed" /><UnitTestResult testName="hidden" outcome="NotExecuted"><Output><ErrorInfo><Message>unexpected</Message></ErrorInfo></Output></UnitTestResult>' 'total="2" executed="1" passed="1" failed="0"'
    Check 'unexpected skip fails' { Assert-CiTestResult $path fixture 0 } $true
    $reason = 'Needs a POSIX /usr/bin:/bin environment; covered in Linux CI.'
    Write-Fixture "<UnitTestResult testName='ok' outcome='Passed' /><UnitTestResult testName='platform' outcome='NotExecuted'><Output><ErrorInfo><Message>$reason</Message></ErrorInfo></Output></UnitTestResult>" 'total="2" executed="1" passed="1" failed="0"'
    if ($IsWindows) { Check 'documented platform skip remains explicit' { Assert-CiTestResult $path 'Nachos.Infra.Tests' 0 } }
    Check 'platform skip cannot exempt a different suite' { Assert-CiTestResult $path 'Nachos.Api.Tests' 0 } $true
    $sdkOutput = "============================== 13 passed in 1.23s ==============================`nℹ tests 12`nℹ pass 12`nℹ fail 0`nℹ skipped 0`nℹ todo 0"
    Check 'both SDK language counts are required' { Assert-CiSdkResult $sdkOutput }
    Check 'empty SDK output fails' { Assert-CiSdkResult '' } $true
    Check 'SDK zero-test success fails' { Assert-CiSdkResult ($sdkOutput.Replace('tests 12', 'tests 0')) } $true
    Check 'SDK scoped skip fails' { Assert-CiSdkResult ($sdkOutput.Replace('skipped 0', 'skipped 1')) } $true
    Check 'SDK disabled-auth fallback fails' { Assert-CiSdkResult ($sdkOutput + "`nauth: disabled") } $true
    Check 'SDK xfail success fails' { Assert-CiSdkResult ($sdkOutput.Replace('13 passed', '12 passed, 1 xfailed')) } $true
    Check 'SDK count mismatch fails' { Assert-CiSdkResult ($sdkOutput.Replace('pass 12', 'pass 11')) } $true
    Check 'a Python total below its minimum fails' { Assert-CiSdkResult ($sdkOutput.Replace('13 passed', '12 passed')) } $true
    $callTuples = @(@('python', 'chat'), @('python', 'chat_stream'), @('typescript', 'chat'), @('typescript', 'chat_evidence'))
    $expectedPath = Join-Path $directory 'expected.json'
    $exceptionsPath = Join-Path $directory 'exceptions.json'
    $callsPath = Join-Path $directory 'calls.jsonl'
    function Write-Json([string] $Target, $Value) { Set-Content -LiteralPath $Target -Value (ConvertTo-Json -InputObject @($Value) -Depth 5 -Compress) }
    function New-CallLines {
        $lines = foreach ($t in $callTuples) {
            "{`"record`":`"SDK-CALL`",`"sdk`":`"$($t[0])`",`"call`":`"$($t[1])`",`"status`":`"passed`",`"sdk_result`":`"ok`",`"raw_result`":null}"
        }
        $lines += '{"record":"SCOPED-DENIAL","sdk":"python","status":"passed"}', '{"record":"SCOPED-DENIAL","sdk":"typescript","status":"passed"}'
        $lines += '{"record":"SMOKE","sdk":"python","scenario":"test_one"}', '{"record":"SMOKE","sdk":"typescript","scenario":"one"}'
        $lines
    }
    function Assert-Calls([string[]] $Lines, $Exceptions = @()) {
        Set-Content -LiteralPath $callsPath -Value $Lines
        Write-Json $exceptionsPath $Exceptions
        Assert-CiSdkCallRecord -Path $callsPath -Expected $expectedPath -Exceptions $exceptionsPath -Scenarios $scenariosPath
    }
    $scenariosPath = Join-Path $directory 'scenarios.json'
    Write-Json $scenariosPath @(@{ sdk = 'python'; scenario = 'test_one' }, @{ sdk = 'typescript'; scenario = 'one' })
    Write-Json $expectedPath @($callTuples | ForEach-Object { @{ sdk = $_[0]; call = $_[1] } })
    $valid = @(New-CallLines)
    $excepted = '{"record":"SDK-CALL","sdk":"python","call":"chat","status":"excepted","sdk_result":"boom","raw_result":"passed"}'
    $exceptionFor = { param($s, $c) @{ sdk = $s; call = $c; owner = 'o'; reason = 'r'; date = '2026-01-01' } }
    Check 'a complete valid SDK call record file passes' { Assert-Calls $valid }
    Check 'a stale-exception record passes' { Assert-Calls (@($valid[0].Replace('"passed"', '"passed (stale exception)"')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a removed Python smoke scenario fails by name' 'Missing SMOKE record: python/test_one\.' {
        Assert-Calls @($valid | Where-Object { $_ -notmatch '"SMOKE","sdk":"python"' })
    }
    CheckFails 'a removed TypeScript smoke scenario fails by name' 'Missing SMOKE record: typescript/one\.' {
        Assert-Calls @($valid | Where-Object { $_ -notmatch '"SMOKE","sdk":"typescript"' })
    }
    CheckFails 'a smoke scenario the manifest does not list fails' 'unexpected scenario: python/test_two\.' {
        Assert-Calls ($valid + '{"record":"SMOKE","sdk":"python","scenario":"test_two"}')
    }
    CheckFails 'an empty SDK call record file fails' 'Missing SDK-CALL record' { Assert-Calls @() }
    CheckFails 'a missing expected SDK call record fails' 'Missing SDK-CALL record: python/chat\.' { Assert-Calls ($valid | Select-Object -Skip 1) }
    CheckFails 'a duplicate SDK call record fails' 'Duplicate SDK-CALL record: python/chat' { Assert-Calls ($valid + $valid[0]) }
    CheckFails 'a record for an unexpected tuple fails' 'unexpected call: python/chat_other' {
        Assert-Calls ($valid + $valid[0].Replace('"chat"', '"chat_other"'))
    }
    Check 'an excepted record with a listed tuple and passing raw result passes' {
        Assert-Calls (@($excepted) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'python' 'chat')
    }
    CheckFails 'an excepted record without a passing raw result fails' 'no passing raw-HTTP' {
        Assert-Calls (@($excepted.Replace('"raw_result":"passed"', '"raw_result":"HTTP 500"')) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'python' 'chat')
    }
    CheckFails 'an excepted record with null raw result fails' 'no passing raw-HTTP' {
        Assert-Calls (@($excepted.Replace('"raw_result":"passed"', '"raw_result":null')) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'python' 'chat')
    }
    CheckFails 'an excepted record with no exceptions listed fails' 'not listed in the exceptions file' { Assert-Calls (@($excepted) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'an exception listed only for the other SDK fails' 'not listed in the exceptions file' {
        Assert-Calls (@($excepted) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'typescript' 'chat')
    }
    CheckFails 'an exception listed only for another call fails' 'not listed in the exceptions file' {
        Assert-Calls (@($excepted) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'python' 'chat_stream')
    }
    CheckFails 'a missing scoped-denial record fails' 'Missing SCOPED-DENIAL record: typescript' { Assert-Calls ($valid | Select-Object -First 5) }
    CheckFails 'a duplicate scoped-denial record fails' 'Duplicate SCOPED-DENIAL' { Assert-Calls ($valid + $valid[5]) }
    CheckFails 'a scoped-denial record that did not pass fails' 'did not pass' { Assert-Calls (@($valid[0..4]) + $valid[5].Replace('"passed"', '"failed"')) }
    CheckFails 'an unparseable record line fails' 'not valid JSON' { Assert-Calls ($valid + 'not json') }
    CheckFails 'an unknown record kind fails' 'Unknown SDK record kind' { Assert-Calls ($valid + '{"record":"OTHER"}') }
    function Assert-CallsRaw([string[]] $Lines, [string] $ExpectedText, [string] $ExceptionsText) {
        Set-Content -LiteralPath $callsPath -Value $Lines
        Set-Content -LiteralPath $expectedPath -Value $ExpectedText
        Set-Content -LiteralPath $exceptionsPath -Value $ExceptionsText
        try { Assert-CiSdkCallRecord -Path $callsPath -Expected $expectedPath -Exceptions $exceptionsPath -Scenarios $scenariosPath }
        finally { Write-Json $expectedPath @($callTuples | ForEach-Object { @{ sdk = $_[0]; call = $_[1] } }) }
    }
    $expectedText = ConvertTo-Json -InputObject @($callTuples | ForEach-Object { @{ sdk = $_[0]; call = $_[1] } }) -Compress
    $exceptionText = '{"sdk":"python","call":"chat","owner":"o","reason":"r","date":"2026-01-01"}'
    Check 'raw manifests with an empty exceptions array pass' { Assert-CallsRaw $valid $expectedText '[]' }
    CheckFails 'a case-aliased record kind fails' 'Unknown SDK record kind' { Assert-Calls (@($valid[0].Replace('SDK-CALL', 'sdk-call')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a case-aliased sdk fails' 'unexpected call: Python/chat' { Assert-Calls (@($valid[0].Replace('"python"', '"Python"')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a case-aliased call fails' 'unexpected call: python/Chat' { Assert-Calls (@($valid[0].Replace('"chat"', '"Chat"')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a case-aliased status fails' "has status 'Passed'" { Assert-Calls (@($valid[0].Replace('"passed"', '"Passed"')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a case-aliased property name fails' "has no 'status'" { Assert-Calls (@($valid[0].Replace('"status"', '"Status"')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'an array-valued status fails' "'status' is not a string" { Assert-Calls (@($valid[0].Replace('"status":"passed"', '"status":["passed"]')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'an array-valued sdk fails' "'sdk' is not a string" { Assert-Calls (@($valid[0].Replace('"sdk":"python"', '"sdk":["python"]')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a numeric call fails' "'call' is not a string" { Assert-Calls (@($valid[0].Replace('"call":"chat"', '"call":1')) + $valid[1..($valid.Count - 1)]) }
    CheckFails 'an array-valued raw_result on an excepted record fails' "'raw_result' is not a string" {
        Assert-Calls (@($excepted.Replace('"raw_result":"passed"', '"raw_result":["passed"]')) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'python' 'chat')
    }
    CheckFails 'a case-aliased raw_result on an excepted record fails' 'no passing raw-HTTP' {
        Assert-Calls (@($excepted.Replace('"raw_result":"passed"', '"raw_result":"Passed"')) + $valid[1..($valid.Count - 1)]) @(& $exceptionFor 'python' 'chat')
    }
    CheckFails 'a record with a repeated property name fails' "repeats property 'status'" {
        Assert-Calls (@($valid[0].Replace('"status":"passed"', '"status":"failed","status":"passed"')) + $valid[1..($valid.Count - 1)])
    }
    CheckFails 'a scoped-denial with an array-valued status fails' "'status' is not a string" {
        Assert-Calls (@($valid[0..3]) + '{"record":"SCOPED-DENIAL","sdk":"python","status":["passed"]}' + $valid[5])
    }
    CheckFails 'a scoped-denial with a case-aliased sdk fails' 'unknown SDK: Python' {
        Assert-Calls (@($valid[0..3]) + '{"record":"SCOPED-DENIAL","sdk":"Python","status":"passed"}' + $valid[5])
    }
    CheckFails 'a blank line between records fails' 'blank line' { Assert-Calls (@($valid[0], '') + $valid[1..($valid.Count - 1)]) }
    CheckFails 'a whitespace-only line fails' 'blank line' { Assert-Calls ($valid + '   ') }
    CheckFails 'a trailing blank line fails' 'blank line' { Assert-Calls ($valid + '') }
    CheckFails 'a non-object line fails' 'is not a JSON object' { Assert-Calls ($valid + '[1]') }
    CheckFails 'a record line with trailing text fails' 'not valid JSON' { Assert-Calls (@($valid[0] + ' x') + $valid[1..($valid.Count - 1)]) }
    CheckFails 'an object expected manifest fails' 'expected-calls file is not a JSON array' { Assert-CallsRaw $valid '{"sdk":"python","call":"chat"}' '[]' }
    CheckFails 'a scalar expected manifest fails' 'expected-calls file is not a JSON array' { Assert-CallsRaw $valid '"chat"' '[]' }
    CheckFails 'an empty expected manifest fails' 'expected-calls file is empty' { Assert-CallsRaw $valid '[]' '[]' }
    CheckFails 'an empty expected manifest cannot be rescued by the two denials alone' 'expected-calls file is empty' {
        Assert-CallsRaw $valid[4..5] '[]' '[]'
    }
    CheckFails 'an unparseable expected manifest fails' 'expected-calls file is not valid JSON' { Assert-CallsRaw $valid '[{' '[]' }
    CheckFails 'a duplicate expected tuple fails' 'expected-calls file repeats the tuple python/chat' {
        Assert-CallsRaw $valid ($expectedText.TrimEnd(']') + ',{"sdk":"python","call":"chat"}]') '[]'
    }
    CheckFails 'an unknown expected call fails' "unknown call 'nope'" { Assert-CallsRaw $valid ($expectedText.TrimEnd(']') + ',{"sdk":"python","call":"nope"}]') '[]' }
    CheckFails 'a case-aliased expected sdk fails' "unknown sdk 'Python'" { Assert-CallsRaw $valid ($expectedText.Replace('"python"', '"Python"')) '[]' }
    CheckFails 'an expected tuple with an array-valued call fails' "'call' is not a string" { Assert-CallsRaw $valid '[{"sdk":"python","call":["chat"]}]' '[]' }
    CheckFails 'an object exceptions manifest fails' 'exceptions file is not a JSON array' { Assert-CallsRaw $valid $expectedText $exceptionText }
    CheckFails 'a scalar exceptions manifest fails' 'exceptions file is not a JSON array' { Assert-CallsRaw $valid $expectedText 'null' }
    Check 'a well-formed exceptions entry passes' { Assert-CallsRaw $valid $expectedText "[$exceptionText]" }
    CheckFails 'a duplicate exceptions tuple fails' 'exceptions file repeats the tuple python/chat' { Assert-CallsRaw $valid $expectedText "[$exceptionText,$exceptionText]" }
    CheckFails 'an exceptions entry missing a field fails' "has no 'date'" {
        Assert-CallsRaw $valid $expectedText '[{"sdk":"python","call":"chat","owner":"o","reason":"r"}]'
    }
    CheckFails 'an exceptions entry with an unknown call fails' "unknown call 'nope'" {
        Assert-CallsRaw $valid $expectedText ('[' + $exceptionText.Replace('"chat"', '"nope"') + ']')
    }
    CheckFails 'an exceptions entry with a case-aliased sdk fails' "unknown sdk 'PYTHON'" {
        Assert-CallsRaw $valid $expectedText ('[' + $exceptionText.Replace('"python"', '"PYTHON"') + ']')
    }
    CheckFails 'an exceptions entry with a non-string owner fails' "'owner' is not a string" {
        Assert-CallsRaw $valid $expectedText ('[' + $exceptionText.Replace('"owner":"o"', '"owner":["o"]') + ']')
    }
    CheckFails 'an exceptions entry with a malformed date fails' 'malformed date' {
        Assert-CallsRaw $valid $expectedText ('[' + $exceptionText.Replace('2026-01-01', 'soon') + ']')
    }
    CheckFails 'a case-aliased exceptions tuple cannot except a call' "unknown call 'Chat'" {
        Assert-CallsRaw (@($excepted) + $valid[1..($valid.Count - 1)]) $expectedText ('[' + $exceptionText.Replace('"chat"', '"Chat"') + ']')
    }
    # Invoke-SdkSmoke.ps1 cannot run here (bash, SDK installs, a live host), so its wiring is pinned on the parsed script
    # (comments ignored): it must still hand the suites NACHOS_SDK_RESULTS and gate on Assert-CiSdkCallRecord over it.
    Check 'Invoke-SdkSmoke.ps1 still sets NACHOS_SDK_RESULTS and calls Assert-CiSdkCallRecord' {
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'Invoke-SdkSmoke.ps1'), [ref]$null, [ref]$null)
        $sets = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and
            $n.Left.Extent.Text -eq '$env:NACHOS_SDK_RESULTS' -and $n.Right.Extent.Text -eq '$callRecords' }, $true)
        $gates = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and
            $n.GetCommandName() -eq 'Assert-CiSdkCallRecord' -and $n.Extent.Text -match '-Path\s+\$callRecords\b' }, $true)
        if ($sets.Count -eq 0) { throw 'It no longer sets $env:NACHOS_SDK_RESULTS to the call-record file.' }
        if ($gates.Count -eq 0) { throw 'It no longer calls Assert-CiSdkCallRecord on the call-record file.' }
    }
    $env:Nachos__SqlServer__ConnectionString = 'injected-test-value'
    $env:ConnectionStrings__nachos = 'injected-test-value'
    $env:AZURE_CLIENT_SECRET = 'injected-test-value'
    $env:NACHOS_CONFORMANCE_SECRET = 'injected-test-value'
    $env:UNRELATED_AMBIENT_CONFIGURATION = 'injected-test-value'
    Check 'child boundary removes ambient configuration and keeps tool discovery' {
        . (Join-Path $PSScriptRoot 'Enter-CiEnvironment.ps1')
        foreach ($name in @('Nachos__SqlServer__ConnectionString', 'ConnectionStrings__nachos', 'AZURE_CLIENT_SECRET', 'NACHOS_CONFORMANCE_SECRET', 'UNRELATED_AMBIENT_CONFIGURATION')) {
            if (Test-Path "Env:$name") { throw "Ambient $name survived." }
        }
        if (-not (Get-Command dotnet -CommandType Application)) { throw 'Lost dotnet tool discovery.' }
        if ($env:TEMP -notlike '*artifacts*ci*work') { throw 'Child scratch is not repository-local.' }
    }
    $pythonRoot = [IO.Path]::GetFullPath((Join-Path $directory 'selected-python'))
    $pythonBin = Join-Path $pythonRoot 'bin'
    $pythonLib = Join-Path $pythonRoot 'lib'
    New-Item -ItemType Directory -Path $pythonBin, $pythonLib -Force | Out-Null
    $selectedPython = Join-Path $pythonBin 'python'
    # Path-only fixtures: no fake interpreter is executed or claimed as runtime proof.
    New-Item -ItemType File -Path $selectedPython | Out-Null
    Check 'unselected loader paths and Python startup hooks are discarded' {
        $env:LD_LIBRARY_PATH = "$pythonLib$([IO.Path]::PathSeparator)untrusted-loader"
        $env:LD_PRELOAD = 'untrusted-library'
        $env:PYTHONPATH = 'untrusted-module'
        $env:PYTHONHOME = 'untrusted-home'
        $env:PYTHONSTARTUP = 'untrusted-startup'
        . (Join-Path $PSScriptRoot 'Enter-CiEnvironment.ps1')
        foreach ($name in @('LD_LIBRARY_PATH', 'LD_PRELOAD', 'PYTHONPATH', 'PYTHONHOME', 'PYTHONSTARTUP')) {
            if (Test-Path "Env:$name") { throw "Unselected $name survived." }
        }
    }
    Check 'selected interpreter resolves only its sibling library directory (path guard)' {
        . (Join-Path $PSScriptRoot 'PythonRuntime.ps1')
        if ((Get-CiPythonLibraryDirectory $selectedPython) -ne $pythonLib) {
            throw 'Selected library directory was lost or replaced.'
        }
    }
    . (Join-Path $PSScriptRoot 'PythonRuntime.ps1')
    Check 'relative interpreter paths fail (path guard)' {
        Get-CiPythonLibraryDirectory 'selected-python/bin/python'
    } $true
    Check 'missing selected interpreter fails (path guard)' {
        Get-CiPythonLibraryDirectory (Join-Path $pythonBin 'python3.13')
    } $true
    Check 'missing action output fails instead of silently disabling the context' {
        . (Join-Path $PSScriptRoot 'Enter-CiEnvironment.ps1') -PythonExecutable ''
    } $true
    Check 'an unrelated executable is not a Python runtime (path guard)' {
        $other = Join-Path $pythonBin 'unrelated'
        New-Item -ItemType File -Path $other | Out-Null
        Get-CiPythonLibraryDirectory $other
    } $true
    Check 'missing selected library directory fails (path guard)' {
        Remove-Item -LiteralPath $pythonLib
        try { Get-CiPythonLibraryDirectory $selectedPython }
        finally { New-Item -ItemType Directory -Path $pythonLib | Out-Null }
    } $true
    Check 'explicit Python context excludes ambient loaders across repeated clears (environment guard)' {
        foreach ($attempt in 1..2) {
            $env:LD_LIBRARY_PATH = 'untrusted-loader'
            $env:PYTHONPATH = 'untrusted-module'
            . (Join-Path $PSScriptRoot 'Enter-CiEnvironment.ps1') -PythonExecutable $selectedPython
            if ($IsLinux) {
                if ($env:LD_LIBRARY_PATH -ne $pythonLib) { throw 'Selected Linux library path was not reconstructed.' }
            }
            elseif (Test-Path Env:LD_LIBRARY_PATH) { throw 'Windows must not acquire a Linux loader path.' }
            if (Test-Path Env:PYTHONPATH) { throw 'An ambient Python module path survived.' }
        }
    }
    if ($IsWindows) {
        Check 'Windows path guards cannot stand in for Linux runtime execution' {
            Test-CiPythonRuntime $selectedPython
        } $true
    }
    Write-Host "CI helper checks: $count passed."
}
finally { Remove-Item -LiteralPath $directory -Recurse -Force }
}
finally {
    if ($summaryWasPresent) { $env:GITHUB_STEP_SUMMARY = $previousSummary }
    else { Remove-Item Env:GITHUB_STEP_SUMMARY -ErrorAction SilentlyContinue }
}
