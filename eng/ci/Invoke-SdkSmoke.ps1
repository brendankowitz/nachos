$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'TestResults.ps1')
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$log = Join-Path $root 'artifacts/ci/sdk-smoke.log'
if (Test-Path $log) { throw 'Refusing stale SDK results.' }
$conformance = Join-Path $root 'test/conformance'
# A new, unique, empty temporary file the suites append their SDK-CALL / SCOPED-DENIAL records to; the launcher passes
# it through untouched. It is deleted, and NACHOS_SDK_RESULTS restored, however the run ends.
$callRecords = Join-Path ([IO.Path]::GetTempPath()) "nachos-sdk-calls.$([guid]::NewGuid().ToString('N')).jsonl"
New-Item -ItemType File -Path $callRecords | Out-Null
$hadResults = Test-Path Env:NACHOS_SDK_RESULTS
$previousResults = $env:NACHOS_SDK_RESULTS
$verified = $false
try {
    $env:NACHOS_SDK_RESULTS = $callRecords

    # Salsa owns the launcher, suites and locks. No open-server fallback or xfail
    # admission is supplied here.
    & bash (Join-Path $root 'eng/conformance/start-nachos-for-conformance.sh') --run --require-auth 2>&1 |
        Tee-Object -FilePath $log
    $nativeExit = $LASTEXITCODE
    if ($nativeExit -ne 0) { throw "Authenticated SDK launcher failed with exit $nativeExit. See the captured launcher output above." }
    $output = Get-Content $log -Raw
    Assert-CiSdkResult $output
    Assert-CiSdkCallRecord -Path $callRecords -Expected (Join-Path $conformance 'sdk-expected-calls.json') `
        -Exceptions (Join-Path $conformance 'sdk-exceptions.json') `
        -Scenarios (Join-Path $conformance 'sdk-expected-scenarios.json')
    if (Select-String -Path (Join-Path $conformance 'python/test_smoke.py') -Pattern '@pytest\.mark\.xfail' -Quiet) {
        throw 'Salsa must remove the empty-list xfail after the API fix; CI cannot admit it.'
    }
    $verified = $true
}
finally {
    # The per-call summary the PR records. On any failure the records are still kept (echoed and appended to the log)
    # as evidence, labelled unverified: they never stand for a passing gate.
    $label = if ($verified) { 'SDK call records' } else { 'SDK call records (UNVERIFIED: the SDK smoke failed; not a pass)' }
    $recorded = @(if (Test-Path -LiteralPath $callRecords) { Get-Content -LiteralPath $callRecords })
    if ($recorded.Count -gt 0) {
        Write-Host "== $label =="
        $recorded | ForEach-Object { Write-Host $_ }
        if (Test-Path $log) { Add-Content -LiteralPath $log -Value (@("== $label ==") + $recorded) }
    }
    Remove-Item -LiteralPath $callRecords -Force -ErrorAction SilentlyContinue
    if ($hadResults) { $env:NACHOS_SDK_RESULTS = $previousResults }
    else { Remove-Item Env:NACHOS_SDK_RESULTS -ErrorAction SilentlyContinue }
}
