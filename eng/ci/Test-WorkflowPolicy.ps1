param(
    [Parameter(Mandatory)] [string] $YamlAssembly,
    [string] $SourceRoot = (Join-Path $PSScriptRoot '../..')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -Path $YamlAssembly
function Child {
    param($Node, [string] $Key)
    $keyNode = [YamlDotNet.RepresentationModel.YamlScalarNode]::new($Key)
    if (-not $Node.Children.ContainsKey($keyNode)) { throw "Missing YAML key: $Key" }
    return ,$Node.Children[$keyNode]
}
function HasKey {
    param($Node, [string] $Key)
    return $Node.Children.ContainsKey([YamlDotNet.RepresentationModel.YamlScalarNode]::new($Key))
}
function Scalar {
    param($Node, [string] $Key)
    return (Child $Node $Key).Value
}
function Assert-KeySet {
    param($Node, [string[]] $Expected, [string] $Context)
    $actual = @($Node.Children.Keys.Value | Sort-Object)
    $expectedSorted = @($Expected | Sort-Object)
    if (($actual -join ',') -cne ($expectedSorted -join ',')) {
        throw "$Context keys changed: expected $($expectedSorted -join ',') but found $($actual -join ',')."
    }
}
function GrantsCredential {
    param($Permissions)
    if ($Permissions -is [YamlDotNet.RepresentationModel.YamlScalarNode]) {
        return $Permissions.Value -in @('write-all', 'read-all-with-write')
    }
    if ($Permissions -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) {
        throw 'Permissions must be a mapping or recognized scalar.'
    }
    foreach ($entry in $Permissions.Children.GetEnumerator()) {
        $key = $entry.Key.Value
        $value = $entry.Value.Value
        if ($key -in @('id-token', 'pages')) { return $true }
        if ($value -eq 'write') { return $true }
        if ($value -in @('write-all', 'read-all-with-write')) { return $true }
    }
    return $false
}
function Assert-TopPermissions {
    param($Document, [string] $File)
    $permissions = Child $Document 'permissions'
    if (GrantsCredential $permissions) {
        throw "$File workflow permissions cannot grant write, Pages or OIDC credentials."
    }
    if ($permissions -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) {
        throw "$File workflow permissions must be exactly contents: read."
    }
    if ($permissions.Children.Count -ne 1 -or (Scalar $permissions 'contents') -ne 'read') {
        throw "$File workflow permissions must be exactly contents: read."
    }
}
function Assert-MainOnlyExpression {
    param([string] $Value, [string] $Context)
    $expected = '${{ (github.event_name == ''push'' || github.event_name == ''workflow_dispatch'') && github.ref == ''refs/heads/main'' }}'
    if ($Value -cne $expected) { throw "$Context must be main-only push/workflow_dispatch." }
}
function Assert-PagesUploadStep {
    param($Step)
    Assert-KeySet $Step @('uses', 'if', 'with') 'Upload Pages artifact step'
    Assert-MainOnlyExpression (Scalar $Step 'if') 'Upload Pages artifact step'
    $with = Child $Step 'with'
    if ($with -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) {
        throw 'Upload Pages artifact step inputs must be a mapping.'
    }
    Assert-KeySet $with @('path') 'Upload Pages artifact inputs'
    if ((Scalar $with 'path') -ne 'docs/site/dist') {
        throw 'Upload Pages artifact path must be docs/site/dist.'
    }
}
function New-Scalar {
    param([string] $Value)
    return [YamlDotNet.RepresentationModel.YamlScalarNode]::new($Value)
}
function BlockText {
    param($Node, [string] $Key)
    return (Scalar $Node $Key).Replace("`r`n", "`n").Trim()
}
function Assert-ScalarMap {
    param($Node, [hashtable] $Expected, [string] $Context)
    if ($Node -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) { throw "$Context must be a mapping." }
    Assert-KeySet $Node @($Expected.Keys) $Context
    foreach ($key in $Expected.Keys) {
        $value = Child $Node $key
        if ($value -isnot [YamlDotNet.RepresentationModel.YamlScalarNode] -or $value.Value -cne $Expected[$key]) {
            throw "$Context $key must be $($Expected[$key])."
        }
    }
}
function Assert-PinnedStep {
    param($Step, [string] $Action, [string[]] $Keys, [hashtable] $With, [string] $Context)
    Assert-KeySet $Step $Keys $Context
    $uses = Scalar $Step 'uses'
    if ($uses -cnotmatch "^$([regex]::Escape($Action))@[a-f0-9]{40}$") { throw "$Context must be SHA-pinned $Action, not $uses." }
    Assert-ScalarMap (Child $Step 'with') $With "$Context inputs"
}
function Test-StatusFunction {
    param([string] $Condition)
    # Deliberately a substring match on the normalized scalar: it also rejects a bare success(), which is the
    # default anyway, so no spelling or combination of a status function can run a step after a failure.
    $normalized = $Condition.ToLowerInvariant() -replace '\s', ''
    foreach ($function in @('always(', 'failure(', 'cancelled(', 'success(')) {
        if ($normalized.Contains($function)) { return $true }
    }
    return $false
}
$evalsRefCheckRun = @(
    'if [ "$REF" != ''refs/heads/main'' ]; then',
    '  echo ''evals-live runs only from refs/heads/main.'' >&2',
    '  exit 1',
    'fi'
) -join "`n"
# The one condition with a status function: the upload keeps what a failed, cancelled or timed-out run had already
# written. It uploads nothing when the run wrote nothing, so a refused ref or a failed login still ends the job there.
$evalsUploadCondition = '${{ always() && hashFiles(''artifacts/evals/**'') != '''' }}'
$evalsRunCommand = @(
    'corpus=()',
    'if [ "$CORPORA" != ''all'' ]; then corpus=(--corpus "$CORPORA"); fi',
    'dotnet run --project test/evals/Nachos.Evals -c Release -- --mode live --corpora-dir test/evals/corpora --levels "$LEVELS" --out artifacts/evals "${corpus[@]}"'
) -join "`n"
# The harness's last live guard (D17): live mode needs this variable set to azure-live.
$liveApprovalVariable = 'NACHOS_EVALS_LIVE_APPROVED'
# The one file the live profile, its mutations and its OIDC and approval exemptions bind to, matched
# case-sensitively so a differently cased copy gets no exemption.
$liveWorkflowFile = 'evals-live.yml'
# Only the reviewed evals-live run step may declare the live approval or carry azure-live in env (workflow, job,
# job container, service container or step). Names are
# compared case-insensitively because a Windows runner's environment is; run: text is checked so the approval
# cannot be appended to $GITHUB_ENV, and env must be a literal mapping so an expression cannot hide it.
function Assert-LiteralContainer {
    param($Node, [string] $Context)
    if ($Node -is [YamlDotNet.RepresentationModel.YamlMappingNode]) { return }
    if ($Node -is [YamlDotNet.RepresentationModel.YamlScalarNode] -and -not $Node.Value.Contains('${{')) { return }
    throw "$Context must be a literal image or mapping, so the policy can see its env."
}
function Assert-LiveApprovalReserved {
    param($Document, [string] $File)
    $reviewedEnv = $null
    if ($File -ceq $liveWorkflowFile) {
        $reviewedStep = (Child (Child (Child $Document 'jobs') 'live') 'steps').Children[4]
        $reviewedEnv = Child $reviewedStep 'env'
    }
    $scopes = [Collections.Generic.List[object]]::new()
    $scopes.Add(@{ Node = $Document; Context = 'workflow' })
    foreach ($jobEntry in (Child $Document 'jobs').Children.GetEnumerator()) {
        $job = $jobEntry.Value
        $scopes.Add(@{ Node = $job; Context = "job $($jobEntry.Key.Value)" })
        # A job container's env reaches every step run inside it; service env is reserved too, so no container
        # started for another job carries the approval. An expression can evaluate to a whole definition, env
        # included, so the container, the services map and each service must be literal; image: may still be one.
        if (HasKey $job 'container') {
            $container = Child $job 'container'
            Assert-LiteralContainer $container "$File job $($jobEntry.Key.Value) container"
            $scopes.Add(@{ Node = $container; Context = "job $($jobEntry.Key.Value) container" })
        }
        if (HasKey $job 'services') {
            $services = Child $job 'services'
            if ($services -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) {
                throw "$File job $($jobEntry.Key.Value) services must be a literal mapping, so the policy can see every container env."
            }
            foreach ($serviceEntry in $services.Children.GetEnumerator()) {
                $context = "job $($jobEntry.Key.Value) service $($serviceEntry.Key.Value)"
                Assert-LiteralContainer $serviceEntry.Value "$File $context"
                $scopes.Add(@{ Node = $serviceEntry.Value; Context = $context })
            }
        }
        if (-not (HasKey $job 'steps')) { continue }
        $steps = (Child $job 'steps').Children
        for ($index = 0; $index -lt $steps.Count; $index++) {
            $scopes.Add(@{ Node = $steps[$index]; Context = "job $($jobEntry.Key.Value) step $($index + 1)"; IsStep = $true })
        }
    }
    foreach ($scope in $scopes) {
        $node = $scope.Node
        if ($node -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) { continue }
        if ($scope.ContainsKey('IsStep') -and (HasKey $node 'run') -and
            (Scalar $node 'run').Contains($liveApprovalVariable, [StringComparison]::OrdinalIgnoreCase)) {
            throw "$File $($scope.Context) run: mentions $liveApprovalVariable; only the reviewed evals-live run step may set it."
        }
        if (-not (HasKey $node 'env')) { continue }
        $envMap = Child $node 'env'
        if ([object]::ReferenceEquals($envMap, $reviewedEnv)) { continue }
        if ($envMap -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) {
            throw "$File $($scope.Context) env must be a literal mapping, so the policy can see every variable it sets."
        }
        foreach ($entry in $envMap.Children.GetEnumerator()) {
            if ($entry.Key.Value -ieq $liveApprovalVariable) {
                throw "$File $($scope.Context) env declares $liveApprovalVariable; only the reviewed evals-live run step may set it."
            }
            if ($entry.Value -is [YamlDotNet.RepresentationModel.YamlScalarNode] -and
                $entry.Value.Value.Contains('azure-live', [StringComparison]::OrdinalIgnoreCase)) {
                throw "$File $($scope.Context) env sets azure-live; only the reviewed evals-live run step may carry the live approval."
            }
        }
    }
}
# Eleven ways to set the live approval outside the reviewed run step; each must be rejected in every workflow.
function New-LiveApprovalMutations {
    param($Workflow, $Job, $Step)
    $envMap = { param([string] $Name, [string] $Value) $map = [YamlDotNet.RepresentationModel.YamlMappingNode]::new(); $map.Add($Name, $Value); return ,$map }
    $container = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $container.Add('image', 'ubuntu:24.04')
    $container.Add('env', (& $envMap $liveApprovalVariable 'azure-live'))
    $service = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $service.Add('image', 'ubuntu:24.04')
    $service.Add('env', (& $envMap $liveApprovalVariable 'azure-live'))
    $services = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $services.Add('probe', $service)
    $expressionServices = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $expressionServices.Add('probe', '${{ fromJSON(vars.SERVICE) }}')
    return @(
        @{ Name = 'a job container env live approval'; Target = $Job; Apply = $setKey; Key = 'container'
            Value = $container; Expect = "container env declares $liveApprovalVariable" }
        @{ Name = 'a service container env live approval'; Target = $Job; Apply = $setKey; Key = 'services'
            Value = $services; Expect = "service probe env declares $liveApprovalVariable" }
        @{ Name = 'a workflow env live approval'; Target = $Workflow; Apply = $setKey; Key = 'env'
            Value = (& $envMap $liveApprovalVariable 'azure-live'); Expect = "env declares $liveApprovalVariable" }
        @{ Name = 'a job env live approval, lowercased'; Target = $Job; Apply = $setKey; Key = 'env'
            Value = (& $envMap $liveApprovalVariable.ToLowerInvariant() 'yes'); Expect = "env declares $liveApprovalVariable" }
        @{ Name = 'a step env live approval'; Target = $Step; Apply = $setKey; Key = 'env'
            Value = (& $envMap $liveApprovalVariable 'azure-live'); Expect = "env declares $liveApprovalVariable" }
        @{ Name = 'azure-live under another env name'; Target = $Step; Apply = $setKey; Key = 'env'
            Value = (& $envMap 'APPROVAL' 'azure-live'); Expect = 'env sets azure-live' }
        @{ Name = 'a live approval appended to GITHUB_ENV'; Target = $Step; Apply = $setKey; Key = 'run'
            Value = (New-Scalar "echo '$liveApprovalVariable=azure-live' >> `"`$GITHUB_ENV`""); Expect = "run: mentions $liveApprovalVariable" }
        @{ Name = 'an expression-built workflow env'; Target = $Workflow; Apply = $setKey; Key = 'env'
            Value = (New-Scalar '${{ fromJSON(vars.EXTRA_ENV) }}'); Expect = 'env must be a literal mapping' }
        @{ Name = 'an expression-built job container'; Target = $Job; Apply = $setKey; Key = 'container'
            Value = (New-Scalar '${{ fromJSON(vars.CONTAINER) }}'); Expect = 'container must be a literal image or mapping' }
        @{ Name = 'an expression-built services map'; Target = $Job; Apply = $setKey; Key = 'services'
            Value = (New-Scalar '${{ fromJSON(vars.SERVICES) }}'); Expect = 'services must be a literal mapping' }
        @{ Name = 'an expression-built service'; Target = $Job; Apply = $setKey; Key = 'services'
            Value = $expressionServices; Expect = 'service probe must be a literal image or mapping' }
    )
}
# Container shapes the reservation must still accept: literal image shorthand, and an expression under image:.
function New-LiveApprovalVariants {
    param($Job)
    $imageExpression = { $map = [YamlDotNet.RepresentationModel.YamlMappingNode]::new(); $map.Add('image', '${{ vars.PROBE_IMAGE }}'); return ,$map }
    $services = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $services.Add('probe', (& $imageExpression))
    return @(
        @{ Name = 'a literal job container image'; Target = $Job; Apply = $setKey; Key = 'container'; Value = (New-Scalar 'ubuntu:24.04') }
        @{ Name = 'a job container image expression'; Target = $Job; Apply = $setKey; Key = 'container'; Value = (& $imageExpression) }
        @{ Name = 'a service image expression'; Target = $Job; Apply = $setKey; Key = 'services'; Value = $services }
    )
}
# The reviewed profile of the owner-gated live evals (plan Task 9, D17). A failed ref check must stop every
# later step, before and after azure/login, so no OIDC token is requested for another ref and a failed run
# uploads nothing. Hazards are checked before structure so each is rejected for its own reason.
function Assert-EvalsLivePolicy {
    param($Document)
    Assert-KeySet $Document @('name', 'on', 'permissions', 'concurrency', 'jobs') 'evals-live workflow'
    $events = Child $Document 'on'
    if ($events -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) { throw 'evals-live must run on workflow_dispatch only.' }
    Assert-KeySet $events @('workflow_dispatch') 'evals-live events (workflow_dispatch only)'
    $dispatch = Child $events 'workflow_dispatch'
    Assert-KeySet $dispatch @('inputs') 'evals-live workflow_dispatch'
    $inputs = Child $dispatch 'inputs'
    Assert-KeySet $inputs @('corpora', 'levels') 'evals-live inputs'
    foreach ($input in @(@{ Name = 'corpora'; Default = 'all' }, @{ Name = 'levels'; Default = 'low' })) {
        $node = Child $inputs $input.Name
        Assert-KeySet $node @('description', 'type', 'required', 'default') "evals-live input $($input.Name)"
        if ((Scalar $node 'type') -cne 'string' -or (Scalar $node 'required') -cne 'false' -or (Scalar $node 'default') -cne $input.Default) {
            throw "evals-live input $($input.Name) must be an optional string defaulting to $($input.Default)."
        }
    }
    Assert-ScalarMap (Child $Document 'concurrency') @{ 'group' = 'evals-live'; 'cancel-in-progress' = 'false' } 'evals-live concurrency'
    $jobs = Child $Document 'jobs'
    Assert-KeySet $jobs @('live') 'evals-live jobs'
    $job = Child $jobs 'live'
    foreach ($key in @('container', 'services', 'uses')) {
        if (HasKey $job $key) { throw "evals-live job cannot set $key." }
    }
    if (-not (HasKey $job 'environment') -or (Child $job 'environment') -isnot [YamlDotNet.RepresentationModel.YamlScalarNode] -or
        (Scalar $job 'environment') -cne 'azure-live') { throw 'evals-live job environment must be exactly azure-live.' }
    Assert-KeySet $job @('name', 'runs-on', 'timeout-minutes', 'environment', 'permissions', 'steps') 'evals-live job'
    $runner = Child $job 'runs-on'
    if ($runner -isnot [YamlDotNet.RepresentationModel.YamlScalarNode] -or $runner.Value -cne 'ubuntu-24.04') {
        throw 'evals-live job must run on the reviewed ubuntu-24.04 runner.'
    }
    Assert-ScalarMap (Child $job 'permissions') @{ 'contents' = 'read'; 'id-token' = 'write' } 'evals-live job permissions'
    $steps = (Child $job 'steps').Children
    for ($index = 0; $index -lt $steps.Count; $index++) {
        $step = $steps[$index]
        if ($step -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) { throw "evals-live step $($index + 1) must be a mapping." }
        if (HasKey $step 'continue-on-error') { throw "evals-live step $($index + 1) cannot set continue-on-error." }
        if (HasKey $step 'if') {
            if ($index -eq 0) { throw 'The first evals-live step (the ref check) cannot have an if: condition.' }
            $condition = Child $step 'if'
            # By action, not position, so a reordered job still reports what is wrong with its order.
            $reviewedUpload = (HasKey $step 'uses') -and (Scalar $step 'uses') -clike 'actions/upload-artifact@*' -and $condition -is [YamlDotNet.RepresentationModel.YamlScalarNode] -and
                $condition.Value -ceq $evalsUploadCondition
            if (-not $reviewedUpload -and
                ($condition -isnot [YamlDotNet.RepresentationModel.YamlScalarNode] -or (Test-StatusFunction $condition.Value))) {
                throw "evals-live step $($index + 1) cannot run after a failure: no status function in its if: condition."
            }
        }
        if ((HasKey $step 'run') -and (Scalar $step 'run').Contains('${{')) {
            throw "evals-live step $($index + 1) run: cannot expand expressions; values reach it only through env:."
        }
    }
    if ($steps.Count -eq 0 -or (@($steps[0].Children.Keys.Value | Sort-Object) -join ',') -cne 'env,name,run' -or
        (BlockText $steps[0] 'run') -cne $evalsRefCheckRun) {
        throw 'The first evals-live step must be the main-only ref check.'
    }
    Assert-ScalarMap (Child $steps[0] 'env') @{ 'REF' = '${{ github.ref }}' } 'evals-live ref check env'
    if ($steps.Count -ne 6) {
        throw 'evals-live must have exactly the ref check, checkout, setup-dotnet, azure/login, run and upload-artifact steps, in that order.'
    }
    Assert-PinnedStep $steps[1] 'actions/checkout' @('uses', 'with') @{ 'persist-credentials' = 'false' } 'evals-live step 2'
    Assert-PinnedStep $steps[2] 'actions/setup-dotnet' @('uses', 'with') @{ 'dotnet-version' = '10.0.401' } 'evals-live step 3'
    Assert-PinnedStep $steps[3] 'azure/login' @('name', 'uses', 'with') @{
        'client-id' = '${{ vars.AZURE_CLIENT_ID }}'
        'tenant-id' = '${{ vars.AZURE_TENANT_ID }}'
        'subscription-id' = '${{ vars.AZURE_SUBSCRIPTION_ID }}'
    } 'evals-live step 4'
    $run = $steps[4]
    Assert-KeySet $run @('name', 'env', 'run') 'evals-live run step'
    Assert-ScalarMap (Child $run 'env') @{
        'CORPORA' = '${{ inputs.corpora }}'
        'LEVELS' = '${{ inputs.levels }}'
        'AzureOpenAI__Endpoint' = '${{ vars.AZURE_OPENAI_ENDPOINT }}'
        'AzureOpenAI__ChatDeployment' = '${{ vars.AZURE_OPENAI_CHAT_DEPLOYMENT }}'
        'AzureOpenAI__EmbeddingDeployment' = '${{ vars.AZURE_OPENAI_EMBEDDING_DEPLOYMENT }}'
        $liveApprovalVariable = 'azure-live'
    } 'evals-live run step env'
    $command = BlockText $run 'run'
    if (-not $command.Contains('--levels "$LEVELS"')) { throw 'The evals-live run step must pass --levels "$LEVELS".' }
    if ($command -cne $evalsRunCommand) { throw 'The evals-live run step must run exactly the reviewed command.' }
    Assert-PinnedStep $steps[5] 'actions/upload-artifact' @('name', 'if', 'uses', 'with') @{
        'name' = 'evals-live-results'
        'path' = 'artifacts/evals'
        'if-no-files-found' = 'error'
    } 'evals-live step 6'
    if ((Scalar $steps[5] 'if') -cne $evalsUploadCondition) { throw "evals-live step 6 must upload under exactly if: $evalsUploadCondition" }
}
function Assert-JobCredentials {
    param($Document, [string] $File)
    foreach ($entry in (Child $Document 'jobs').Children.GetEnumerator()) {
        $jobName = $entry.Key.Value
        $job = $entry.Value
        $isReviewedDeploy = $File -eq 'docs-site.yml' -and $jobName -eq 'deploy'
        $isReviewedLive = $File -ceq $liveWorkflowFile -and $jobName -ceq 'live'
        if ((HasKey $job 'permissions') -and (GrantsCredential (Child $job 'permissions')) -and -not ($isReviewedDeploy -or $isReviewedLive)) {
            throw "$File job $jobName cannot grant write, Pages or OIDC credentials."
        }
        if ($isReviewedDeploy -and ((HasKey $job 'uses') -or (HasKey $job 'container') -or (HasKey $job 'services'))) {
            throw 'Deploy job cannot use reusable workflows, containers or services.'
        }
        $credentialJob = (HasKey $job 'permissions') -and (GrantsCredential (Child $job 'permissions'))
        if ($credentialJob -and ((HasKey $job 'uses') -or (HasKey $job 'container') -or (HasKey $job 'services'))) {
            throw "$File job $jobName credential-bearing job cannot use reusable workflows, containers or services."
        }
    }
}
function Assert-Rejects {
    param([string] $Name, [string] $Expect, [scriptblock] $Policy)
    $message = $null
    try { & $Policy | Out-Null } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "Policy guard missed $Name." }
    if (-not $message.Contains($Expect)) { throw "Policy guard rejected $Name for another reason: $message" }
}
# Applies one mutation in place, requires the policy to reject it with the expected message (or, with -Accept,
# to pass on it), restores the mutated node's children and requires the restored document to pass again.
function Test-Mutation {
    param([hashtable] $Mutation, [scriptblock] $Policy, [switch] $Accept)
    $target = $Mutation.Target
    $isMapping = $target -is [YamlDotNet.RepresentationModel.YamlMappingNode]
    $saved = [Collections.Generic.List[object]]::new()
    foreach ($item in $target.Children.GetEnumerator()) { $saved.Add($item) }
    try {
        & $Mutation.Apply $target $Mutation
        if ($Accept) {
            try { & $Policy | Out-Null } catch { throw "Policy guard rejected accepted $($Mutation.Name): $($_.Exception.Message)" }
        }
        else { Assert-Rejects $Mutation.Name $Mutation.Expect $Policy }
    }
    finally {
        $target.Children.Clear()
        foreach ($item in $saved) {
            if ($isMapping) { $target.Children.Add($item.Key, $item.Value) } else { $target.Children.Add($item) }
        }
    }
    & $Policy | Out-Null
}
$setKey = { param($Node, $Mutation) $Node.Children[(New-Scalar $Mutation.Key)] = $Mutation.Value }
$removeKey = { param($Node, $Mutation) [void] $Node.Children.Remove((New-Scalar $Mutation.Key)) }
# An injected probe job takes an ID no real job uses, in any case, so it neither collides with nor replaces one.
function New-ProbeJobId {
    param($Document, [string] $Base)
    $existing = @((Child $Document 'jobs').Children.Keys.Value)
    $id = $Base
    for ($suffix = 2; $existing -contains $id; $suffix++) { $id = "$Base-$suffix" }
    return $id
}
function Assert-Policy {
    param($Document)
    $events = Child $Document 'on'
    if (($events.Children.Keys.Value | Sort-Object) -join ',' -ne 'pull_request,push,workflow_dispatch') {
        throw 'Workflow event set changed.'
    }
    $push = Child $events 'push'
    if ($push -isnot [YamlDotNet.RepresentationModel.YamlMappingNode]) { throw 'Push remains unrestricted.' }
    $branches = Child $push 'branches'
    if ($branches -isnot [YamlDotNet.RepresentationModel.YamlSequenceNode] -or
        $branches.Children.Count -ne 1 -or $branches.Children[0].Value -ne 'main' -or
        $push.Children.Count -ne 1) { throw 'Push must target main only.' }
    $concurrency = Child $Document 'concurrency'
    $group = (Child $concurrency 'group').Value
    $cancel = (Child $concurrency 'cancel-in-progress').Value
    if ($group -cne '${{ github.workflow }}-${{ github.event.pull_request.number || github.ref }}' -or
        $cancel -cne '${{ github.event_name == ''pull_request'' }}') { throw 'Unsupported concurrency policy expression.' }
    $name = (Child $Document 'name').Value
    $cases = @(
        @{ Event='push'; Ref='refs/heads/topic'; Pr=0; Run=$false; Cancel=$false; Group="$name-refs/heads/topic" },
        @{ Event='pull_request'; Ref='refs/pull/42/merge'; Pr=42; Run=$true; Cancel=$true; Group="$name-42" },
        @{ Event='pull_request'; Ref='refs/pull/42/head'; Pr=42; Run=$true; Cancel=$true; Group="$name-42" },
        @{ Event='pull_request'; Ref='refs/pull/43/merge'; Pr=43; Run=$true; Cancel=$true; Group="$name-43" },
        @{ Event='push'; Ref='refs/heads/main'; Pr=0; Run=$true; Cancel=$false; Group="$name-refs/heads/main" },
        @{ Event='workflow_dispatch'; Ref='refs/heads/topic'; Pr=0; Run=$true; Cancel=$false; Group="$name-refs/heads/topic" }
    )
    foreach ($case in $cases) {
        $runs = $case.Event -ne 'push' -or $case.Ref -eq "refs/heads/$($branches.Children[0].Value)"
        $key = if ($case.Pr) { [string] $case.Pr } else { $case.Ref }
        $computedGroup = $group.Replace('${{ github.workflow }}', $name).Replace('${{ github.event.pull_request.number || github.ref }}', $key)
        $computedCancel = $case.Event -eq 'pull_request'
        if ($runs -ne $case.Run -or $computedCancel -ne $case.Cancel -or $computedGroup -cne $case.Group) {
            throw "Event policy mismatch: $($case.Event) $($case.Ref)"
        }
    }
    return $cases.Count
}
# The split slices' required checks are their final jobs, so those, not the parts, must be unable to pass by accident.
function Assert-SplitSliceGates {
    param($Root)
    # The gate steps name no shell, so the workflow's default is what runs them.
    $defaults = Child $Root 'defaults'
    Assert-KeySet $defaults @('run') 'ci.yml defaults'
    Assert-ScalarMap (Child $defaults 'run') @{ shell = 'pwsh' } 'ci.yml defaults.run'
    $Jobs = Child $Root 'jobs'
    foreach ($split in @(
        @{ Gate='sql-integration'; Parts='sql-parts'; Slice='Sql' },
        @{ Gate='schema'; Parts='schema-parts'; Slice='Schema' }
    )) {
        $context = "Job $($split.Gate)"
        $gate = Child $Jobs $split.Gate
        Assert-KeySet $gate @('name', 'needs', 'if', 'runs-on', 'timeout-minutes', 'steps') $context
        if ((Scalar $gate 'needs') -cne $split.Parts) { throw "$context must need $($split.Parts)." }
        if ((Scalar $gate 'if') -cne '${{ always() }}') { throw "$context must run whatever happened to its parts." }
        $steps = (Child $gate 'steps').Children
        if ($steps.Count -ne 2 -or -not (Scalar $steps[0] 'uses').StartsWith('actions/checkout@')) {
            throw "$context must be exactly a checkout and the parts check."
        }
        Assert-KeySet $steps[1] @('name', 'env', 'run') "$context check step"
        Assert-KeySet (Child $steps[1] 'env') @('NEEDS_JSON') "$context check step environment"
        if ((Scalar (Child $steps[1] 'env') 'NEEDS_JSON') -cne '${{ toJSON(needs) }}' -or
            (Scalar $steps[1] 'run') -cne "./eng/ci/Assert-CiTestParts.ps1 -Slice $($split.Slice)") {
            throw "$context must run the parts check over its needs."
        }
        $parts = Child $Jobs $split.Parts
        foreach ($node in @(,$parts) + @((Child $parts 'steps').Children)) {
            if (HasKey $node 'continue-on-error') { throw "Job $($split.Parts) cannot hide failures." }
        }
    }
    $fts = @((Child (Child $Jobs 'schema-parts') 'steps').Children |
        Where-Object { (HasKey $_ 'run') -and (Scalar $_ 'run').Contains('test-fts-image.sh') })
    if ($fts.Count -ne 1 -or (Scalar $fts[0] 'if') -cne '${{ !cancelled() && matrix.part == ''rest'' }}') {
        throw 'Exactly one schema part must run the FTS image check.'
    }
    # The gate counts test methods only, so nothing else notices a step that names the script and does not run it.
    Assert-KeySet $fts[0] @('name', 'if', 'run') 'FTS image check step'
    $ftsRun = ". ./eng/ci/Enter-CiEnvironment.ps1`nbash eng/ci/test-fts-image.sh`nif (`$LASTEXITCODE -ne 0) { exit `$LASTEXITCODE }"
    if ((BlockText $fts[0] 'run') -cne $ftsRun) { throw 'The FTS image check step must run the check and keep its exit code.' }
}
# The split gates and their mutations run only over ci.yml, so it must be there under that name.
function Assert-CiWorkflowPresent {
    param([string[]] $Names)
    if ($Names -cnotcontains 'ci.yml') { throw '.github/workflows/ci.yml is missing or renamed; its final-job gates must be checked.' }
}
$total = 0
$mutants = 0
$variants = 0
$workflowDirectory = Join-Path $SourceRoot '.github/workflows'
$workflowFiles = @(Get-ChildItem -Path (Join-Path $workflowDirectory '*') -File -Include *.yml,*.yaml | Sort-Object Name)
if ($workflowFiles.Name -cnotcontains $liveWorkflowFile) {
    throw ".github/workflows/$liveWorkflowFile is missing or renamed; the reviewed live-eval profile and its mutations must run."
}
Assert-CiWorkflowPresent $workflowFiles.Name
Assert-Rejects 'ci.yml renamed' 'ci.yml is missing or renamed' {
    Assert-CiWorkflowPresent @($workflowFiles.Name | ForEach-Object { $_ -creplace '^ci\.yml$', 'build.yml' })
}
$mutants++
foreach ($workflowFile in $workflowFiles) {
    $file = $workflowFile.Name
    $reader = [IO.StringReader]::new((Get-Content -LiteralPath $workflowFile.FullName -Raw))
    $yaml = [YamlDotNet.RepresentationModel.YamlStream]::new()
    try { $yaml.Load($reader) } finally { $reader.Dispose() }
    if ($yaml.Documents.Count -ne 1) { throw 'Expected one YAML document.' }
    $root = $yaml.Documents[0].RootNode
    if ($file -ceq $liveWorkflowFile) { Assert-EvalsLivePolicy $root }
    else { $total += Assert-Policy $root }
    Assert-TopPermissions $root $file
    Assert-JobCredentials $root $file
    Assert-LiveApprovalReserved $root $file
    if ($file -eq 'ci.yml') { Assert-SplitSliceGates $root }
    if ($file -eq 'docs-site.yml') {
        $jobs = Child $root 'jobs'
        foreach ($entry in $jobs.Children.GetEnumerator()) {
            $jobName = $entry.Key.Value
            $job = $entry.Value
            $uploadStepCount = 0
            if ($jobName -eq 'source') {
                foreach ($key in @('permissions', 'environment', 'continue-on-error', 'uses')) {
                    if (HasKey $job $key) { throw "Documentation source job cannot set $key." }
                }
            }
            elseif ($jobName -eq 'pages') {
                Assert-KeySet $job @('name', 'runs-on', 'needs', 'permissions', 'timeout-minutes', 'steps') 'Pages artifact job'
                if ((Scalar $job 'runs-on') -ne 'ubuntu-24.04') { throw 'Pages artifact job must run on ubuntu-24.04.' }
                $permissions = Child $job 'permissions'
                if ($permissions.Children.Count -ne 1 -or (Scalar $permissions 'contents') -ne 'read') {
                    throw 'Pages artifact job permissions must be exactly contents: read.'
                }
                if ((HasKey $job 'environment') -or (HasKey $job 'continue-on-error') -or (HasKey $job 'uses')) {
                    throw 'Pages artifact job cannot set environment, continue-on-error or uses.'
                }
                $needs = Child $job 'needs'
                if ($needs.Value -ne 'source') { throw 'Pages artifact job must need source.' }
                # The upload must ship the dist sealed and verified by the single publication run,
                # so the whole step sequence is pinned; nothing may run between verify and upload.
                $pagesSteps = (Child $job 'steps').Children
                $expectedActions = @('actions/checkout@', 'actions/setup-dotnet@', 'actions/setup-node@')
                if ($pagesSteps.Count -ne 5) { throw 'Pages artifact job must have exactly checkout, setup-dotnet, setup-node, publication run and upload steps.' }
                for ($index = 0; $index -lt 3; $index++) {
                    if (-not (HasKey $pagesSteps[$index] 'uses') -or -not (Scalar $pagesSteps[$index] 'uses').StartsWith($expectedActions[$index])) {
                        throw "Pages artifact job step $($index + 1) must be $($expectedActions[$index].TrimEnd('@'))."
                    }
                }
                Assert-KeySet $pagesSteps[3] @('name', 'run') 'Pages publication run step'
                if ((Scalar $pagesSteps[3] 'run').Trim() -cne './eng/ci/Invoke-DocsSite.ps1 -Publication') {
                    throw 'Pages publication step must run exactly ./eng/ci/Invoke-DocsSite.ps1 -Publication.'
                }
                if (-not (HasKey $pagesSteps[4] 'uses') -or -not (Scalar $pagesSteps[4] 'uses').StartsWith('actions/upload-pages-artifact@')) {
                    throw 'Pages artifact upload must be the final step, directly after the publication run.'
                }
            }
            elseif ($jobName -eq 'deploy') {
                Assert-KeySet $job @('name', 'runs-on', 'needs', 'if', 'permissions', 'environment', 'concurrency', 'steps') 'Deploy job'
                if ((Scalar $job 'runs-on') -ne 'ubuntu-24.04') { throw 'Deploy job must run on ubuntu-24.04.' }
                Assert-MainOnlyExpression (Scalar $job 'if') 'Deploy job'
                $needs = Child $job 'needs'
                if ($needs -isnot [YamlDotNet.RepresentationModel.YamlSequenceNode] -or
                    ($needs.Children.Value | Sort-Object) -join ',' -cne 'pages,source') {
                    throw 'Deploy job must need both source and pages.'
                }
                $permissions = Child $job 'permissions'
                if ($permissions.Children.Count -ne 2 -or (Scalar $permissions 'pages') -ne 'write' -or
                    (Scalar $permissions 'id-token') -ne 'write') {
                    throw 'Deploy job permissions must be exactly pages: write and id-token: write.'
                }
                $environment = Child $job 'environment'
                if ($environment -isnot [YamlDotNet.RepresentationModel.YamlMappingNode] -or $environment.Children.Count -ne 2) {
                    throw 'Deploy job environment must be a mapping with name and url.'
                }
                Assert-KeySet $environment @('name', 'url') 'Deploy job environment'
                if ((Scalar $environment 'name') -ne 'github-pages') { throw 'Deploy job must target github-pages environment.' }
                if ((Scalar $environment 'url') -ne '${{ steps.deployment.outputs.page_url }}') { throw 'Deploy job environment url must come from the deployment step.' }
                $concurrency = Child $job 'concurrency'
                if ((Scalar $concurrency 'group') -ne 'pages' -or (Scalar $concurrency 'cancel-in-progress') -ne 'false') {
                    throw 'Deploy job must use non-canceling Pages concurrency.'
                }
                $steps = Child $job 'steps'
                if ($steps.Children.Count -ne 1) { throw 'Deploy job must contain exactly one step.' }
                $step = $steps.Children[0]
                Assert-KeySet $step @('id', 'uses') 'Deploy step'
                if ((HasKey $step 'run') -or (HasKey $step 'with') -or (HasKey $step 'continue-on-error')) {
                    throw 'Deploy step cannot run commands, configure inputs or hide failures.'
                }
                if ((Scalar $step 'id') -ne 'deployment') { throw 'Deploy step id must be deployment.' }
                $action = Scalar $step 'uses'
                if ($action -cnotmatch '^actions/deploy-pages@[a-f0-9]{40}$') {
                    throw "Deploy job must use SHA-pinned actions/deploy-pages: $action"
                }
                continue
            }
            else { throw "Unexpected documentation workflow job: $jobName" }
            foreach ($step in (Child $job 'steps').Children) {
                if ($step.Children.ContainsKey([YamlDotNet.RepresentationModel.YamlScalarNode]::new('continue-on-error'))) {
                    throw 'Documentation steps cannot hide failures.'
                }
                if ($step.Children.ContainsKey([YamlDotNet.RepresentationModel.YamlScalarNode]::new('uses'))) {
                    $action = (Child $step 'uses').Value
                    if ($action -cmatch '^actions/upload-pages-artifact@') {
                        if ($jobName -ne 'pages' -or $action -cnotmatch '^actions/upload-pages-artifact@[a-f0-9]{40}$') {
                            throw "Upload Pages artifact is only allowed as a SHA-pinned pages job action: $action"
                        }
                        $uploadStepCount++
                        Assert-PagesUploadStep $step
                    }
                    elseif ($jobName -eq 'pages' -and $action -cmatch '^actions/setup-python@') {
                        throw 'Pages artifact job must not install Python.'
                    }
                    elseif ($action -cnotmatch '^actions/(checkout|setup-dotnet|setup-node|setup-python)@[a-f0-9]{40}$') {
                        throw "Documentation CI only permits SHA-pinned source setup actions: $action"
                    }
                    if ($action.StartsWith('actions/checkout@') -and
                        (Scalar (Child $step 'with') 'persist-credentials') -ne 'false') {
                        throw 'Documentation checkout must not persist credentials.'
                    }
                    if ($action -cmatch '^actions/(upload-artifact|download-artifact|deploy-pages)@') {
                        throw "Unexpected upload/deploy action outside the reviewed Pages profile: $action"
                    }
                }
            }
            if ($jobName -eq 'pages' -and $uploadStepCount -ne 1) {
                throw 'Pages artifact job must contain exactly one upload-pages-artifact step.'
            }
        }
    }
    if ($file -ceq $liveWorkflowFile) {
        Write-Host "PASS ${file}: reviewed owner-gated live-eval profile"
        $events = Child $root 'on'
        $job = Child (Child $root 'jobs') 'live'
        $steps = Child $job 'steps'
        $runStep = $steps.Children[4]
        $mutations = @(
            foreach ($trigger in @('push', 'pull_request', 'schedule', 'workflow_call')) {
                @{ Name = "a $trigger trigger"; Target = $events; Apply = $setKey; Key = $trigger; Value = (New-Scalar ''); Expect = 'workflow_dispatch only' }
            }
            @{ Name = 'a dropped environment'; Target = $job; Apply = $removeKey; Key = 'environment'; Expect = 'environment must be exactly azure-live' }
            @{ Name = 'a changed environment'; Target = $job; Apply = $setKey; Key = 'environment'; Value = (New-Scalar 'production'); Expect = 'environment must be exactly azure-live' }
            $runnerLabels = [YamlDotNet.RepresentationModel.YamlSequenceNode]::new()
            $runnerLabels.Add('self-hosted')
            $runnerLabels.Add('linux')
            foreach ($runner in @((New-Scalar 'self-hosted'), (New-Scalar 'ubuntu-latest'), $runnerLabels)) {
                @{ Name = "runs-on: $runner"; Target = $job; Apply = $setKey; Key = 'runs-on'; Value = $runner; Expect = 'must run on the reviewed ubuntu-24.04 runner' }
            }
            @{ Name = 'a removed ref check'; Target = $steps; Apply = { param($Node) $Node.Children.RemoveAt(0) }; Expect = 'must be the main-only ref check' }
            @{ Name = 'azure/login before the ref check'; Target = $steps; Expect = 'must be the main-only ref check'; Apply = {
                param($Node) $login = $Node.Children[3]; $Node.Children.RemoveAt(3); $Node.Children.Insert(0, $login) } }
            @{ Name = 'an if: on the ref check'; Target = $steps.Children[0]; Apply = $setKey; Key = 'if'
                Value = (New-Scalar "github.ref == 'refs/heads/main'"); Expect = 'ref check) cannot have an if:' }
            foreach ($index in 0..5) {
                @{ Name = "continue-on-error on step $($index + 1)"; Target = $steps.Children[$index]; Apply = $setKey; Key = 'continue-on-error'
                    Value = (New-Scalar 'true'); Expect = "step $($index + 1) cannot set continue-on-error" }
            }
            foreach ($status in @(@{ Index = 3; If = 'always()' }, @{ Index = 4; If = 'failure()' },
                    @{ Index = 5; If = '${{ !cancelled() }}' }, @{ Index = 5; If = 'success() || failure()' })) {
                @{ Name = "if: $($status.If) on step $($status.Index + 1)"; Target = $steps.Children[$status.Index]; Apply = $setKey; Key = 'if'
                    Value = (New-Scalar $status.If); Expect = "step $($status.Index + 1) cannot run after a failure" }
            }
            @{ Name = 'the upload condition on the run step'; Target = $runStep; Apply = $setKey; Key = 'if'
                Value = (New-Scalar $evalsUploadCondition); Expect = 'step 5 cannot run after a failure' }
            @{ Name = 'a bare always() on the upload'; Target = $steps.Children[5]; Apply = $setKey; Key = 'if'
                Value = (New-Scalar '${{ always() }}'); Expect = 'step 6 cannot run after a failure' }
            @{ Name = 'an upload that skips a failed run'; Target = $steps.Children[5]; Apply = $removeKey; Key = 'if'; Expect = 'evals-live step 6' }
            @{ Name = 'a run step without --levels "$LEVELS"'; Target = $runStep; Apply = $setKey; Key = 'run'
                Value = (New-Scalar ((Scalar $runStep 'run').Replace('--levels "$LEVELS"', '--levels low'))); Expect = 'must pass --levels "$LEVELS"' }
            @{ Name = 'an input expanded inside run:'; Target = $runStep; Apply = $setKey; Key = 'run'
                Value = (New-Scalar ((Scalar $runStep 'run').Replace('"$LEVELS"', '"${{ inputs.levels }}"'))); Expect = 'cannot expand expressions' }
            @{ Name = 'an unpinned action'; Target = $steps.Children[3]; Apply = $setKey; Key = 'uses'
                Value = (New-Scalar 'azure/login@v3.1.0'); Expect = 'must be SHA-pinned azure/login' }
        )
        foreach ($mutation in $mutations) {
            Test-Mutation $mutation { Assert-EvalsLivePolicy $root }
            $mutants++
        }
        # Step probes target the ref check: an existing run-only step outside the reviewed run step's exemption.
        foreach ($mutation in (New-LiveApprovalMutations $root $job $steps.Children[0])) {
            Test-Mutation $mutation { Assert-LiveApprovalReserved $root $file }
            $mutants++
        }
        foreach ($variant in (New-LiveApprovalVariants $job)) {
            Test-Mutation $variant { Assert-LiveApprovalReserved $root $file } -Accept
            $variants++
        }
        # The same reviewed document under a differently cased name keeps neither exemption.
        $recased = 'Evals-Live.yml'
        Assert-Rejects "the live profile as $recased (OIDC)" "$recased job live cannot grant write, Pages or OIDC credentials" {
            Assert-JobCredentials $root $recased }
        Assert-Rejects "the live profile as $recased (approval)" "$recased job live step 5 env declares $liveApprovalVariable" {
            Assert-LiveApprovalReserved $root $recased }
        $mutants += 2
        continue
    }
    Write-Host "PASS ${file}: parsed main/PR/manual event and concurrency scenarios"
    $oidcPermissions = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $oidcPermissions.Add('contents', 'read')
    $oidcPermissions.Add('id-token', 'write')
    # An injected job, so the guard is proven on a job no exemption can name, whatever order the real jobs are in.
    $oidcProbe = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $oidcProbe.Add('runs-on', 'ubuntu-24.04')
    $oidcProbe.Add('permissions', $oidcPermissions)
    $concurrency = Child $root 'concurrency'
    foreach ($mutation in @(
        @{ Name = 'non-main push'; Target = (Child (Child (Child $root 'on') 'push') 'branches'); Expect = 'Push must target main only.'
            Apply = { param($Node) $Node.Children[0] = New-Scalar 'topic' } },
        @{ Name = 'main cancellation'; Target = $concurrency; Apply = $setKey; Key = 'cancel-in-progress'; Value = (New-Scalar 'true')
            Expect = 'Unsupported concurrency policy expression.' },
        @{ Name = 'PR identity loss'; Target = $concurrency; Apply = $setKey; Key = 'group'; Value = (New-Scalar '${{ github.workflow }}-${{ github.ref }}')
            Expect = 'Unsupported concurrency policy expression.' }
    )) {
        Test-Mutation $mutation { Assert-Policy $root }
        $mutants++
    }
    $oidcProbeId = New-ProbeJobId $root 'policy-oidc-probe'
    Test-Mutation @{ Name = 'id-token: write outside the reviewed jobs'; Target = (Child $root 'jobs'); Apply = $setKey; Key = $oidcProbeId
        Value = $oidcProbe; Expect = "job $oidcProbeId cannot grant write, Pages or OIDC credentials" } { Assert-JobCredentials $root $file }
    $mutants++
    if ($file -eq 'docs-site.yml') {
        # The Pages exception matches its name case-insensitively, as it did before the live profile; only the
        # live profile is bound to an exact case.
        Assert-JobCredentials $root $file.ToUpperInvariant()
    }
    # Outside evals-live.yml no scope is exempt. The probes go in an injected, schema-valid run-only job, so they
    # neither depend on the workflow having inline steps nor add run: to a uses: step.
    $probeStep = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $probeStep.Add('run', 'true')
    $probeSteps = [YamlDotNet.RepresentationModel.YamlSequenceNode]::new()
    $probeSteps.Add($probeStep)
    $approvalProbe = [YamlDotNet.RepresentationModel.YamlMappingNode]::new()
    $approvalProbe.Add('runs-on', 'ubuntu-24.04')
    $approvalProbe.Add('steps', $probeSteps)
    $jobs = Child $root 'jobs'
    $approvalProbeId = New-ProbeJobId $root 'policy-approval-probe'
    $jobs.Add($approvalProbeId, $approvalProbe)
    try {
        foreach ($mutation in (New-LiveApprovalMutations $root $approvalProbe $probeStep)) {
            Test-Mutation $mutation { Assert-LiveApprovalReserved $root $file }
            $mutants++
        }
        foreach ($variant in (New-LiveApprovalVariants $approvalProbe)) {
            Test-Mutation $variant { Assert-LiveApprovalReserved $root $file } -Accept
            $variants++
        }
    }
    finally { [void] $jobs.Children.Remove((New-Scalar $approvalProbeId)) }
    if ($file -eq 'ci.yml') {
        $jobs = Child $root 'jobs'
        $ftsStep = @((Child (Child $jobs 'schema-parts') 'steps').Children |
            Where-Object { (HasKey $_ 'run') -and (Scalar $_ 'run').Contains('test-fts-image.sh') })[0]
        $mutations = @(@{ Name = 'FTS check in no part'; Target = $ftsStep; Apply = $setKey; Key = 'if'
                Value = (New-Scalar '${{ !cancelled() && matrix.part == ''none'' }}'); Expect = 'Exactly one schema part must run the FTS image check' })
        foreach ($run in @(
            @{ Name = 'FTS check only named'; Script = "Write-Host 'test-fts-image.sh'" },
            @{ Name = 'FTS check exit code dropped'; Script = ". ./eng/ci/Enter-CiEnvironment.ps1`nbash eng/ci/test-fts-image.sh`nexit 0" }
        )) {
            $mutations += @{ Name = $run.Name; Target = $ftsStep; Apply = $setKey; Key = 'run'
                Value = (New-Scalar $run.Script); Expect = 'must run the check and keep its exit code' }
        }
        foreach ($gate in 'sql-integration', 'schema') {
            $job = Child $jobs $gate
            $mutations += @{ Name = "$gate skipped after a failed part"; Target = $job; Apply = $setKey; Key = 'if'
                Value = (New-Scalar '${{ success() }}'); Expect = "Job $gate must run whatever happened to its parts" }
            $mutations += @{ Name = "$gate checks nothing"; Target = (Child $job 'steps').Children[1]; Apply = $setKey; Key = 'run'
                Value = (New-Scalar 'Write-Host ok'); Expect = "Job $gate must run the parts check over its needs" }
        }
        foreach ($parts in 'sql-parts', 'schema-parts') {
            $mutations += @{ Name = "$parts hides failures"; Target = (Child $jobs $parts); Apply = $setKey; Key = 'continue-on-error'
                Value = (New-Scalar 'true'); Expect = "Job $parts cannot hide failures" }
        }
        $mutations += @{ Name = 'gates run by another shell'; Target = (Child (Child $root 'defaults') 'run'); Apply = $setKey
            Key = 'shell'; Value = (New-Scalar 'true {0}'); Expect = 'ci.yml defaults.run shell must be pwsh' }
        foreach ($mutation in $mutations) {
            Test-Mutation $mutation { Assert-SplitSliceGates $root }
            $mutants++
        }
    }
}
Write-Host "Parsed workflow policy scenarios: $total passed (local model, not hosted event execution)."
Write-Host "Parsed-policy mutations rejected and restored: $mutants."
Write-Host "Parsed-policy variants accepted and restored: $variants."
