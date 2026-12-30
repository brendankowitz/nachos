function Assert-CiTestResult {
    param(
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $Suite,
        [Parameter(Mandatory)] [int] $NativeExitCode
    )
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Suite produced no fresh TRX (dotnet exit $NativeExitCode)."
    }

    [xml] $trx = Get-Content -LiteralPath $Path -Raw
    $counters = $trx.SelectSingleNode('//*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
    if (-not $counters) { throw "$Suite TRX has no counters." }
    $results = @($trx.SelectNodes('//*[local-name()="UnitTestResult"]'))
    $passed = @($results | Where-Object outcome -eq 'Passed').Count
    $failed = @($results | Where-Object outcome -eq 'Failed').Count
    $skipped = @($results | Where-Object outcome -eq 'NotExecuted')
    $summary = "$Suite : total=$($counters.total), executed=$($counters.executed), passed=$passed, failed=$failed, skipped=$($skipped.Count), dotnet-exit=$NativeExitCode"
    Write-Host $summary
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "- $summary" }
    if ([int] $counters.total -ne $results.Count -or [int] $counters.passed -ne $passed -or
        [int] $counters.failed -ne $failed -or [int] $counters.executed -ne ($passed + $failed) -or
        ($passed + $failed) -eq 0 -or ($passed + $failed + $skipped.Count) -ne $results.Count) {
        throw "$Suite has zero executed tests, inconsistent counters, or an unexpected outcome."
    }
    foreach ($skip in $skipped) {
        $message = $skip.SelectSingleNode('./*[local-name()="Output"]/*[local-name()="ErrorInfo"]/*[local-name()="Message"]')
        $reason = if ($message) { $message.InnerText.Trim() } else { '' }
        Write-Host "NOT EXECUTED: $($skip.testName): $reason"
        $allowed = $Suite -eq 'Nachos.Infra.Tests' -and $IsWindows -and
            $reason -eq 'Needs a POSIX /usr/bin:/bin environment; covered in Linux CI.'
        if (-not $allowed) { throw "$Suite contains an unapproved skip: $($skip.testName): $reason" }
    }
    if ($NativeExitCode -ne 0 -or $failed -ne 0) { throw "$Suite failed (dotnet exit $NativeExitCode; failed=$failed)." }
}

# The SDK call gate compares JSON through System.Text.Json and ordinal (case-sensitive) operators only: PowerShell's
# -eq/-in/-match and its hashtables are case-insensitive and coerce types, so a record such as "Passed" or
# ["passed"] must never reach them. Every value is type-checked before it is compared.
function ConvertFrom-CiStrictJson {
    param([AllowEmptyString()] [string] $Text, [Parameter(Mandatory)] [string] $What)
    $options = [System.Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 64
    try { $document = [System.Text.Json.JsonDocument]::Parse($Text, $options) }
    catch { throw "$What is not valid JSON: $($_.Exception.Message)" }
    try { $document.RootElement.Clone() } finally { $document.Dispose() }
}

# The object's properties by exact name; a non-object or a repeated name throws.
function ConvertTo-CiJsonFields {
    param([Parameter(Mandatory)] $Element, [Parameter(Mandatory)] [string] $What)
    if ($Element.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { throw "$What is not a JSON object." }
    $fields = [hashtable]::new([StringComparer]::Ordinal)
    foreach ($property in $Element.EnumerateObject()) {
        if ($fields.ContainsKey($property.Name)) { throw "$What repeats property '$($property.Name)'." }
        $fields[$property.Name] = $property.Value
    }
    $fields
}

function Get-CiJsonString {
    param([Parameter(Mandatory)] $Fields, [Parameter(Mandatory)] [string] $Name, [Parameter(Mandatory)] [string] $What, [switch] $AllowNull)
    if (-not $Fields.ContainsKey($Name)) { throw "$What has no '$Name'." }
    $value = $Fields[$Name]
    if ($value.ValueKind -eq [System.Text.Json.JsonValueKind]::String) { return $value.GetString() }
    if ($AllowNull -and $value.ValueKind -eq [System.Text.Json.JsonValueKind]::Null) { return $null }
    throw "$What property '$Name' is not a string."
}

# A manifest is a JSON array of objects with exactly the $Required string properties; sdk and call come from the fixed
# vocabulary and a (sdk, call) tuple appears once. Returns the tuples keyed "sdk/call" (ordinal).
function Read-CiSdkManifest {
    param(
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $What,
        [Parameter(Mandatory)] [string[]] $Required,
        [switch] $AllowEmpty
    )
    $sdks = 'python', 'typescript'
    $calls = 'chat', 'chat_stream', 'chat_structured', 'chat_evidence', 'chat_stream_evidence'
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "$What is missing." }
    $root = ConvertFrom-CiStrictJson ([IO.File]::ReadAllText($Path)) $What
    if ($root.ValueKind -ne [System.Text.Json.JsonValueKind]::Array) { throw "$What is not a JSON array." }
    $tuples = [hashtable]::new([StringComparer]::Ordinal)
    foreach ($item in $root.EnumerateArray()) {
        $fields = ConvertTo-CiJsonFields $item "$What entry"
        $values = @{}
        foreach ($name in $Required) { $values[$name] = Get-CiJsonString $fields $name "$What entry" }
        if ($fields.Count -ne $Required.Count) { throw "$What entry has properties other than $($Required -join ', ')." }
        if ($sdks -cnotcontains $values['sdk']) { throw "$What names an unknown sdk '$($values['sdk'])'." }
        $named = if ($values.ContainsKey('scenario')) { 'scenario' } else { 'call' }
        if ($named -ceq 'call' -and $calls -cnotcontains $values['call']) { throw "$What names an unknown call '$($values['call'])'." }
        foreach ($name in $Required) {
            if ([string]::IsNullOrWhiteSpace($values[$name])) { throw "$What entry has an empty '$name'." }
        }
        if ($values.ContainsKey('date') -and $values['date'] -cnotmatch '^\d{4}-\d{2}-\d{2}$') { throw "$What entry has a malformed date." }
        $key = "$($values['sdk'])/$($values[$named])"
        if ($tuples.ContainsKey($key)) { throw "$What repeats the tuple $key." }
        $tuples[$key] = $values
    }
    if ($tuples.Count -eq 0 -and -not $AllowEmpty) { throw "$What is empty." }
    $tuples
}

function Assert-CiSdkCallRecord {
    param(
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $Expected,
        [Parameter(Mandatory)] [string] $Exceptions,
        [Parameter(Mandatory)] [string] $Scenarios
    )
    $expectedScenarios = Read-CiSdkManifest $Scenarios 'The expected-scenarios file' @('sdk', 'scenario')
    $scenarioRecords = [hashtable]::new([StringComparer]::Ordinal)
    $expectedKeys = Read-CiSdkManifest $Expected 'The expected-calls file' @('sdk', 'call')
    $listed = Read-CiSdkManifest $Exceptions 'The exceptions file' @('sdk', 'call', 'owner', 'reason', 'date') -AllowEmpty
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw 'SDK call records file is missing.' }

    $text = [IO.File]::ReadAllText($Path)
    $lines = if ($text.Length -eq 0) { @() } else { @($text -split "`r?`n") }
    if ($text.EndsWith("`n")) { $lines = @($lines | Select-Object -SkipLast 1) }
    $calls = [hashtable]::new([StringComparer]::Ordinal)
    $denials = [hashtable]::new([StringComparer]::Ordinal)
    foreach ($line in $lines) {
        if ([string]::IsNullOrWhiteSpace($line)) { throw 'SDK call records contain a blank line.' }
        $fields = ConvertTo-CiJsonFields (ConvertFrom-CiStrictJson $line 'An SDK call record line') "SDK call record line '$line'"
        $kind = Get-CiJsonString $fields 'record' 'An SDK record'
        if ($kind -ceq 'SDK-CALL') {
            $sdk = Get-CiJsonString $fields 'sdk' 'An SDK-CALL record'
            $call = Get-CiJsonString $fields 'call' 'An SDK-CALL record'
            $status = Get-CiJsonString $fields 'status' 'An SDK-CALL record'
            $raw = Get-CiJsonString $fields 'raw_result' 'An SDK-CALL record' -AllowNull
            $key = "$sdk/$call"
            if (-not $expectedKeys.ContainsKey($key)) { throw "SDK-CALL record names an unexpected call: $key." }
            if ($calls.ContainsKey($key)) { throw "Duplicate SDK-CALL record: $key." }
            $calls[$key] = @{ Status = $status; Raw = $raw }
        }
        elseif ($kind -ceq 'SCOPED-DENIAL') {
            $sdk = Get-CiJsonString $fields 'sdk' 'A SCOPED-DENIAL record'
            $status = Get-CiJsonString $fields 'status' 'A SCOPED-DENIAL record'
            if ('python', 'typescript' -cnotcontains $sdk) { throw "SCOPED-DENIAL record names an unknown SDK: $sdk." }
            if ($denials.ContainsKey($sdk)) { throw "Duplicate SCOPED-DENIAL record: $sdk." }
            if ($status -cne 'passed') { throw "SCOPED-DENIAL for $sdk did not pass: $status." }
            $denials[$sdk] = $true
        }
        elseif ($kind -ceq 'SMOKE') {
            $key = "$(Get-CiJsonString $fields 'sdk' 'A SMOKE record')/$(Get-CiJsonString $fields 'scenario' 'A SMOKE record')"
            if (-not $expectedScenarios.ContainsKey($key)) { throw "SMOKE record names an unexpected scenario: $key." }
            if ($scenarioRecords.ContainsKey($key)) { throw "Duplicate SMOKE record: $key." }
            $scenarioRecords[$key] = $true
        }
        else { throw "Unknown SDK record kind '$kind'." }
    }
    foreach ($key in $expectedKeys.Keys) {
        if (-not $calls.ContainsKey($key)) { throw "Missing SDK-CALL record: $key." }
        $record = $calls[$key]
        if ($record.Status -ceq 'passed' -or $record.Status -ceq 'passed (stale exception)') { continue }
        if ($record.Status -cne 'excepted') { throw "SDK call $key has status '$($record.Status)'." }
        if ($record.Raw -cne 'passed') { throw "Excepted SDK call $key has no passing raw-HTTP result." }
        if (-not $listed.ContainsKey($key)) { throw "Excepted SDK call $key is not listed in the exceptions file." }
    }
    foreach ($sdk in 'python', 'typescript') {
        if (-not $denials.ContainsKey($sdk)) { throw "Missing SCOPED-DENIAL record: $sdk." }
    }
    foreach ($key in $expectedScenarios.Keys) {
        if (-not $scenarioRecords.ContainsKey($key)) { throw "Missing SMOKE record: $key." }
    }
    Write-Host "SDK call records: $($calls.Count) calls, $($denials.Count) scoped denials, $($scenarioRecords.Count) smoke scenarios."
}

function Assert-CiSdkResult {
    param([AllowEmptyString()] [string] $Output)
    $python = [regex]::Matches($Output, '(?m)^=+\s+(\d+) passed(?:, [^\r\n]*warnings?)? in [^\r\n]+=+\s*$')
    $typescript = [regex]::Matches($Output, '(?m)^.* tests (\d+)\r?$')
    $passed = [regex]::Matches($Output, '(?m)^.* pass (\d+)\r?$')
    # These aggregate minima also count the harness-level tests (no host), so they prove no scenario, chat call or
    # scoped-key case ran; Assert-CiSdkCallRecord gates those by named SMOKE, SDK-CALL and SCOPED-DENIAL records.
    if ($python.Count -ne 1 -or [int] $python[0].Groups[1].Value -lt 13 -or
        $typescript.Count -ne 1 -or [int] $typescript[0].Groups[1].Value -lt 12 -or
        $passed.Count -ne 1 -or $passed[0].Groups[1].Value -ne $typescript[0].Groups[1].Value) {
        throw 'Both complete SDK suites must report actual passing test counts (Python >=13; TypeScript >=12).'
    }
    foreach ($counter in @('fail', 'skipped', 'todo')) {
        $values = [regex]::Matches($Output, "(?m)^.* $counter (\d+)\r?$")
        if ($values.Count -ne 1 -or [int] $values[0].Groups[1].Value -ne 0) {
            throw "SDK $counter count is missing or nonzero."
        }
    }
    if ($Output -match '(?i)\b\d+ (skipped|xfailed|xpassed|deselected)\b|auth: disabled') {
        throw 'SDK smoke contains a skip, xfail, or disabled authentication.'
    }
    Write-Host "Authenticated SDK smoke: Python=$($python[0].Groups[1].Value), TypeScript=$($typescript[0].Groups[1].Value); no skipped/xfail scenarios."
}
