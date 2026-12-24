# Windows PowerShell 5.1. Run the workflow steps against in-memory GitHub and Git responses.
. (Join-Path $PSScriptRoot 'Test-CodexIssueBatch.ps1')
function Get-WorkerStep($Id) {
    $match = [regex]::Match($yaml, "(?ms)^        id: $Id\r?\n.*?^        run: \|\r?\n(.*?)(?=^      - |^  \w+:|\z)")
    if (!$match.Success) { throw "Missing step $Id" }
    return [scriptblock]::Create(($match.Groups[1].Value -replace '(?m)^          ', ''))
}
# Check native exit status, including when a caller has a local LASTEXITCODE.
. ([scriptblock]::Create($env:WORKER_CLI))
if ((Invoke-WorkerCli 'Git smoke' @('--version') -Git) -notmatch '^git version ') { throw 'Git smoke failed' }
if ($null -ne (Invoke-WorkerCli 'Git error' @('--invalid-worker-option') -Git -Reconcile)) { throw 'Expected Git failure' }
Write-Host 'PASS native Git success and failure'
$publish = Get-WorkerStep 'publish'
$preflight = Get-WorkerStep 'check'
function Start-Sleep { param($Seconds) }
function Test-ReadFailure($ErrorText, $Expected, $Count) {
    $state = @{ reads = 0 }
    function gh {
        $state.reads++
        if ($state.reads -eq 1 -or $Expected -match 'failure=') {
            Set-Variable LASTEXITCODE 1 -Scope Global
            Write-Output 'quota in private-content'
            Write-Error "$ErrorText private-content"
            return
        }
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($args[0] -eq 'pr') { return '0' }
        return '[]'
    }
    [IO.File]::WriteAllText($env:GITHUB_OUTPUT, '')
    try {
        & $preflight
        if ($Expected -match 'failure=') { throw 'Unexpected success' }
    } catch {
        if ($_.Exception.Message -notmatch 'Stopping batch' -or $_.Exception.Message.Contains('private-content')) { throw }
    }
    $actual = [IO.File]::ReadAllText($env:GITHUB_OUTPUT).Trim()
    if ($state.reads -ne $Count -or $actual -ne $Expected) { throw "Read count $($state.reads), result $actual" }
    Write-Host "PASS read: $ErrorText"
}

function Test-Publication($Case, $Expected, $Pushes, $Creates, $Checks) {
    $state = @{ push = 0; create = 0; check = 0; branchChecked = $false }
    function node {
        if (!$state.branchChecked -or $args[1] -cne 'publish') { throw 'Unexpected skill verification' }
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($Case -eq 'skill_missing') {
            Write-WorkerOutput 'outcome=skill_hold'
            return
        }
        'verified'
    }
    $sha = 'a' * 40
    $url = "$env:REPO_URL/pull/42"
    function git {
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($args[0] -eq 'switch' -and $args[1] -eq '--detach') { $state.detached = $true; return }
        if ($args -contains 'commit' -and !$state.detached) { throw 'Would update existing branch' }
        if ($args[0] -eq 'rev-parse') { return $sha }
        if ($args -contains 'push') {
            if (!$state.branchChecked) { throw 'Missing branch check before push' }
            if ($args -cnotcontains '--force-with-lease=refs/heads/codex/issue-3:') { throw 'Unsafe push' }
            $state.push++
            if ($Case -in 'lost_push','different_commit','prior_attempt','git_auth') {
                Set-Variable LASTEXITCODE 1 -Scope Global
                if ($Case -eq 'git_auth') { Write-Error 'The requested URL returned error: 403'; return }
                Write-Error 'connection reset private-content'
                return
            }
        } elseif ($args[0] -eq 'diff' -and $Case -eq 'workflow') {
            Set-Variable LASTEXITCODE 1 -Scope Global
        } elseif ($args[0] -notin 'apply','diff','-c') { throw 'Unexpected Git operation' }
    }
    function gh {
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($args[0] -eq 'pr') {
            if ($args[1] -eq 'list') { return '0' }
            if ($args[1] -ne 'create') { throw 'Unexpected PR operation' }
            $state.create++
            if (![IO.File]::ReadAllText($args[-1]).Contains('<!-- codex-run:123/2 -->')) { throw 'Missing run marker' }
            if ($Case -in 'lost_pr','unknown_pr','other_pr','auth') {
                Set-Variable LASTEXITCODE 1 -Scope Global
                if ($Case -eq 'auth') { Write-Error 'HTTP 401'; return }
                Write-Error 'timeout private-content'
                return
            }
            return $url
        }
        if ($args[0] -ne 'api') { throw 'Unexpected write' }
        if ($args[1] -eq 'repos/test/repo/issues/3') {
            $data = New-TestIssue 3 -Label 'ai-needs-review'
            $data.state = 'open'
            return ConvertTo-Json $data -Depth 6 -Compress
        }
        if ($args[1] -eq 'repos/test/repo/git/matching-refs/heads/codex/issue-3' -and !$state.push) {
            $state.branchChecked = $true
            if ($Case -eq 'rerun') { return '[{"ref":"refs/heads/codex/issue-3","object":{"sha":"previous"}}]' }
            return '[]'
        }
        $state.check++
        switch -Wildcard ($args[1]) {
            'repos/test/repo/actions/runs/123' {
                if ($Case -eq 'prior_attempt') { return '{"id":123,"run_attempt":1,"status":"in_progress"}' }
                return '{"id":123,"run_attempt":2,"status":"in_progress"}'
            }
            'repos/test/repo/git/matching-refs/heads/codex/issue-3' {
                $head = if ($Case -eq 'different_commit') { 'b' * 40 } else { $sha }
                return ConvertTo-Json -InputObject @( @{ref='refs/heads/codex/issue-3'; object=@{sha=$head}} ) -Depth 5 -Compress
            }
            'repos/test/repo/pulls?state=all&head=test:codex/issue-3*' {
                if ($Case -notin 'lost_pr','other_pr') { return '[]' }
                $pr = @{state='open'; draft=$true; html_url=$url; user=@{login='github-actions[bot]'}
                    head=@{repo=@{full_name='test/repo'}; ref='codex/issue-3'; sha=$sha}
                    body='<!-- codex-run:123/2 -->'}
                if ($Case -eq 'other_pr') { $pr.head.sha = 'b' * 40 }
                return ConvertTo-Json -InputObject @($pr) -Depth 6 -Compress
            }
            default { throw 'Unexpected API endpoint' }
        }
    }
    $report = switch ($Case) {
        'test_failed' { 'TEST_RESULT=failed' }
        'contradiction' { "Success`nTEST_RESULT=failed" }
        'blocked_and_failed' { "TEST_RESULT=failed`nWORKER_BLOCKED=environment" }
        'quota' { 'WORKER_BLOCKED=limit' }
        default { 'Report' }
    }
    [IO.File]::WriteAllText((Join-Path $dir 'result.txt'), $report)
    [IO.File]::WriteAllText($env:GITHUB_OUTPUT, '')
    try {
        & $publish
        if ($Expected -match 'failure=') { throw 'Unexpected success' }
    } catch {
        if ($_.Exception.Message -notmatch 'Stopping batch' -or $_.Exception.Message.Contains('private-content')) { throw }
    }
    $output = [IO.File]::ReadAllText($env:GITHUB_OUTPUT)
    if ($output -notmatch $Expected -or $output.Contains('private-content') -or
        ($Expected -match 'failure=' -and $output.Contains('outcome=published')) -or
        ($Expected -eq 'outcome=published' -and !$output.Contains("pr_url=$url")) -or
        $state.push -ne $Pushes -or $state.create -ne $Creates -or $state.check -ne $Checks) {
        throw "$Case failed: $($state | ConvertTo-Json -Compress) $output"
    }
    Write-Host "PASS publication: $Case"
}

$dir = Join-Path ([IO.Path]::GetTempPath()) ("codex-recovery-" + [guid]::NewGuid())
if (Test-Path -LiteralPath $dir) { throw 'Test directory exists' }
$saved = @{}
foreach ($key in 'RUNNER_TEMP','PROPOSAL_DIR','GITHUB_OUTPUT','REPO','REPO_URL','ISSUE','GITHUB_RUN_ID',
    'GITHUB_RUN_ATTEMPT','GH_TOKEN','WORKER_GIT_AUTH') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    $env:RUNNER_TEMP = $dir
    $env:PROPOSAL_DIR = '.'
    $env:GITHUB_OUTPUT = Join-Path $dir 'output'
    $env:REPO = 'test/repo'
    $env:REPO_URL = 'https://example.test/test/repo'
    $env:ISSUE = '3'
    $env:GITHUB_RUN_ID = '123'
    $env:GITHUB_RUN_ATTEMPT = '2'
    $env:GH_TOKEN = 'mock'
    [IO.File]::WriteAllText((Join-Path $dir 'codex.patch'), 'mock patch')
    Test-ReadFailure 'HTTP 503' "retried=true`noutcome=clear" 3
    Test-ReadFailure 'connection reset' "retried=true`nfailure=exhausted" 2
    Test-ReadFailure 'HTTP 401 timeout' 'failure=auth' 1
    Test-ReadFailure 'GraphQL: Resource not accessible by integration' 'failure=auth' 1
    Test-ReadFailure 'HTTP 403 rate limit' 'failure=limit' 1
    Test-Publication normal 'outcome=published' 1 1 0
    Test-Publication skill_missing 'outcome=skill_hold' 0 0 0
    Test-Publication contradiction 'outcome=test_failed' 0 0 0
    Test-Publication blocked_and_failed 'failure=environment' 0 0 0
    Test-Publication test_failed 'outcome=test_failed' 0 0 0
    Test-Publication quota 'failure=limit' 0 0 0
    Test-Publication workflow 'failure=environment' 0 0 0
    Test-Publication rerun 'failure=conflict' 0 0 0
    Test-Publication git_auth 'failure=auth' 1 0 0
    Test-Publication lost_push 'outcome=published' 1 1 3
    Test-Publication different_commit 'failure=uncertain' 1 0 3
    Test-Publication prior_attempt 'failure=uncertain' 1 0 3
    Test-Publication lost_pr 'outcome=published' 1 1 3
    Test-Publication unknown_pr 'failure=uncertain' 1 1 3
    Test-Publication other_pr 'failure=uncertain' 1 1 3
    Test-Publication auth 'failure=auth' 1 1 0
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    [IO.Directory]::Delete($dir, $true)
}
