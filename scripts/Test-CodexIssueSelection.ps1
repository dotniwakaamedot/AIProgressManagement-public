# Run with Windows PowerShell. Exercise the actual select step without network access.
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '../.github/workflows/process-codex-issue.yml'
$yaml = [IO.File]::ReadAllText($path)
$helper = [regex]::Match($yaml, '(?ms)WORKER_CLI: &worker_cli \|\r?\n((?:            [^\n]*\n)+)')
if (!$helper.Success) { throw 'Cannot locate worker CLI helper' }
$env:WORKER_CLI = $helper.Groups[1].Value
$step = [regex]::Match($yaml, '(?ms)^      - id: issue\r?\n.*?^        run: \|\r?\n((?:          [^\n]*\n)+)')
if (!$step.Success) { throw 'Cannot locate the issue selection step' }
$selectIssue = [scriptblock]::Create($step.Groups[1].Value)

function New-TestIssue($Number, $Children = 0, $Blocked = 0, $Label = 'ai-ready') {
    @{
        number = $Number
        created_at = '2026-01-01T00:00:00Z'
        labels = @(@{name = 'ai-ready'}, @{name = $Label})
        sub_issues_summary = @{total = $Children; completed = $Children}
        issue_dependencies_summary = @{blocked_by = $Blocked; total_blocked_by = 2}
    }
}

function Test-Selection($Name, $Pages, $Expected, $ExistingPR = '') {
    function node {
        if ($env:ISSUE -ne '7' -or $args[0] -ne '-') { throw 'Unexpected resume check' }
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($Name -eq 'eligible reply') { return '12' + ((':' + ('a' * 64)) * 3) }
    }
    function gh {
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($args[0] -eq 'api') { return ConvertTo-Json -InputObject $Pages -Depth 8 -Compress }
        if ($args[0] -eq 'pr' -and $args[1] -eq 'list') { return [int]($args -contains $ExistingPR) }
        throw "Unexpected gh command: $args"
    }
    $LASTEXITCODE = 0
    [IO.File]::WriteAllText($env:GITHUB_OUTPUT, '')
    & $selectIssue
    $actual = [IO.File]::ReadAllText($env:GITHUB_OUTPUT).Trim()
    if ($actual -ne $Expected) { throw "$Name expected '$Expected', got '$actual'" }
    Write-Host "PASS $Name"
}

function Test-TargetPath {
    # The Node tests exercise the real reader. Here check the PowerShell routing around it.
    $mark = [regex]::Match($yaml, '(?ms)^      - id: mark\r?\n.*?^        run: \|\r?\n((?:          [^\n]*\n)+)')
    if (!$mark.Success) { throw 'Cannot locate hold' }
    $hold = [scriptblock]::Create($mark.Groups[1].Value)
    $state = @{ steps = @() }
    function node {
        if ($env:ISSUE -ne $env:TARGET_ISSUE -and $env:WORKER_MODE -cne 'auto') { throw 'Unexpected target' }
        $state.steps += $env:MODE
        Set-Variable LASTEXITCODE 0 -Scope Global
    }
    function gh {
        Set-Variable LASTEXITCODE 0 -Scope Global
        $state.steps += $args[1]
        if ($args[0] -eq 'label' -and $args[1] -eq 'list') { return '[{"name":"ai-needs-review"}]' }
        if ($args[0] -ne 'issue' -or $args[2] -ne '42') { throw 'Unexpected call' }
    }
    $savedTarget = @{}
    foreach ($key in 'ISSUE_READER','TARGET_ISSUE','MODE','RESUME') {
        $savedTarget[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    try {
        $env:WORKER_MODE = 'targeted'
        $env:TARGET_ISSUE = '42'
        $env:ISSUE_READER = 'reader'
        $env:EXCLUSIONS = $env:RESUME = ''
        & $selectIssue
        & $hold
        if (($state.steps -join ',') -ne 'select,claim,list,reserve,edit,lock,comment') { throw 'Unexpected target sequence' }
        $state.steps = @()
        $env:RESUME = 'existing'
        & $hold
        if (($state.steps -join ',') -ne 'claim,reserve,lock,comment') { throw 'Existing hold must not change' }
        $state.steps = @()
        $env:WORKER_MODE = 'auto'
        $env:RESUME = $env:TARGET_ISSUE = ''
        & $hold
        if (($state.steps -join ',') -ne 'list,reserve,edit,lock,comment') { throw 'Missing normal hold verification' }
        $state.steps = @()
        $env:WORKER_MODE = 'a' + [char]0xad + 'uto'
        & $selectIssue
        if (($state.steps -join ',') -ne 'select') { throw 'Non-ordinal auto mode routed to automatic selection' }
        Write-Host 'PASS targeted routing and ownership checks'
    } finally {
        foreach ($key in $savedTarget.Keys) { [Environment]::SetEnvironmentVariable($key, $savedTarget[$key]) }
    }
}

$previousOutput = $env:GITHUB_OUTPUT
$previousIssue = $env:ISSUE
$previousLimit = $env:MAX_ISSUES
$previousExclusions = $env:EXCLUSIONS
$previousMode = $env:WORKER_MODE
$previousAttempt = $env:GITHUB_RUN_ATTEMPT
$env:MAX_ISSUES = '3'
$env:WORKER_MODE = 'auto'
$env:GITHUB_RUN_ATTEMPT = '1'
$env:EXCLUSIONS = ''
$env:GITHUB_OUTPUT = [IO.Path]::GetTempFileName()
try {
    $parent = New-TestIssue 1 -Children 2 -Label 'priority:high'
    $blocked = New-TestIssue 2 -Blocked 1
    $ready = New-TestIssue 3
    $ready.issue_dependencies_summary.total_blocked_by = 0
    Test-Selection 'closed children still make a parent' (,@($parent)) ''
    Test-Selection 'one remaining blocker' (,@($blocked, $ready)) 'number=3'
    $blocked.issue_dependencies_summary.blocked_by = 0
    Test-Selection 'all blockers closed' (,@($blocked, $ready)) 'number=2'
    $missing = New-TestIssue 4
    $missing.Remove('issue_dependencies_summary')
    $missingChildren = New-TestIssue 5
    $missingChildren.Remove('sub_issues_summary')
    Test-Selection 'incomplete summaries' (,@($missing, $missingChildren)) ''
    $high = New-TestIssue 6 -Label 'priority:high'
    Test-Selection 'priority across pages' @(@($parent, $ready), @($high)) 'number=6'
    $skill = New-TestIssue 9 -Label 'skill:docs-update'
    Test-Selection 'capture skill' (,@($skill)) "number=9`nselected_name=docs-update"
    $skill.labels += @{name='skill:other'}
    Test-Selection 'during swap' (,@($skill)) "number=9`nselected_name=!"
    $held = New-TestIssue 7 -Label 'ai-needs-review'
    $pr = New-TestIssue 8
    $pr.pull_request = @{}
    Test-Selection 'review hold, PR entry and existing PR' (,@($held, $pr, $high)) '' 'codex/issue-6'
    $held.comments = 2
    $held.labels += @{ name = 'priority:high' }
    Test-Selection 'skip unanswered and continue' (,@($held, $ready)) 'number=3'
    Test-Selection 'eligible reply' (,@($held, $ready)) ("resume=12" + ((':' + ('a' * 64)) * 3) + "`nnumber=7")
    $env:EXCLUSIONS = '6,3'
    Test-Selection 'exclude exact issue numbers across pages' @(@($high), @($ready, (New-TestIssue 36))) 'number=36'
    Test-TargetPath
} finally {
    [IO.File]::Delete($env:GITHUB_OUTPUT)
    $env:GITHUB_OUTPUT = $previousOutput
    $env:ISSUE = $previousIssue
    $env:MAX_ISSUES = $previousLimit
    $env:EXCLUSIONS = $previousExclusions
    $env:WORKER_MODE = $previousMode
    $env:GITHUB_RUN_ATTEMPT = $previousAttempt
}
