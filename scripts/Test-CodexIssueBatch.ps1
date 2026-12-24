# Windows PowerShell 5.1. Exercise the workflow's select -> record -> select handoff offline.
. (Join-Path $PSScriptRoot 'Test-CodexIssueSelection.ps1')
$worker = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../.github/workflows/reusable-codex-issues.yml'))
$default = [regex]::Match($worker, '(?s)max_issues:.*?default: (\d+)').Groups[1].Value
if ($default -ne '3') { throw 'Expected a default of three issues' }
$previous = $null
$calls = [regex]::Matches(($worker -split '(?m)^jobs:')[1], '(?ms)^  (\w+):\r?\n(.*?)(?=^  \w+:|\z)')
if ($calls.Count -ne 3) { throw 'Expected three sequential calls' }
foreach ($call in $calls) {
    $job = $call.Groups[2].Value
    if (!$job.Contains('uses: ./.github/workflows/process-codex-issue.yml') -or
        !$job.Contains('max_issues: ${{ inputs.max_issues }}')) { throw 'Missing single-issue call or limit' }
    if ($previous) {
        $guard = "if: `${{ !cancelled() && inputs.mode == 'auto' && needs.$previous.result == 'success' && needs.$previous.outputs.next_exclusions != '' }}"
        if (!$job.Contains("needs: $previous") -or !$job.Contains($guard) -or
            !$job.Contains("exclusions: `${{ needs.$previous.outputs.next_exclusions }}")) {
            throw "Missing continuation guard or exclusion handoff after $previous"
        }
    }
    $previous = $call.Groups[1].Value
}
if (!$yaml.Contains('value: ${{ jobs.record.outputs.next_exclusions }}') -or
    !$yaml.Contains('next_exclusions: ${{ steps.outcome.outputs.next_exclusions }}') -or
    !$yaml.Contains('id: outcome')) { throw 'Missing record output binding' }

# A rerun may download an earlier successful implement job's artifacts.
$suffix = '${{ needs.select.outputs.number }}-${{ github.run_attempt }}'
if (!$yaml.Contains("artifact_suffix: $suffix")) { throw 'Missing implementation artifact suffix' }
foreach ($name in 'codex-classification','codex-proposal') {
    if (!$yaml.Contains("name: $name-$suffix") -or
        !$yaml.Contains("name: $name-`${{ needs.implement.outputs.artifact_suffix }}")) {
        throw "Mismatched artifact names for $name"
    }
}
Write-Host 'PASS workflow output and artifact bindings'

$record = [regex]::Match($yaml, '(?ms)^      - name: Record outcome\r?\n.*?^        run: \|\r?\n(.*)\z')
if (!$record.Success) { throw 'Cannot locate the result recording step' }
$recordIssue = [scriptblock]::Create(($record.Groups[1].Value -replace '(?m)^          ', ''))

function Test-Batch($Name, $Expected, $Reads, $First = 'published', $Limit = $default, $ErrorText = '') {
    $state = @{ reads = 0; comments = @(); selected = @() }
    function gh {
        Set-Variable LASTEXITCODE 0 -Scope Global
        if ($args[0] -eq 'api') {
            if ($args[-1] -like '*/events?per_page=100') {
                $id = if ($First -eq 'changed_hold') { 790 } else { 789 }
                return "[[{`"id`":$id,`"event`":`"labeled`",`"label`":{`"name`":`"ai-needs-review`"},`"actor`":{`"login`":`"github-actions[bot]`",`"type`":`"Bot`"}}]]"
            }
            $state.reads++
            if ($First -eq 'api_failure') { Set-Variable LASTEXITCODE 1 -Scope Global; return }
            $issues = @()
            if ($First -ne 'empty' -and !($First -eq 'drained' -and $state.reads -gt 1)) {
                # Even completed items stay visible. Issue 4 gains priority after the first comment.
                $issues = @(1..4 | ForEach-Object { New-TestIssue $_ })
                if ($First -eq 'clarify' -and $state.comments.Count) {
                    $issues[3] = New-TestIssue 4 -Label 'priority:high'
                }
            }
            return ConvertTo-Json -InputObject (,$issues) -Depth 8 -Compress
        }
        if ($args[0] -eq 'pr' -and $args[1] -eq 'list') { return 0 }
        if ($args[0] -eq 'issue' -and $args[1] -eq 'comment') {
            $body = [IO.File]::ReadAllText($args[-1])
            if ($env:SKILL_NAME -and (!$body.Contains('docs-update') -or !$body.TrimEnd().EndsWith("($env:RUN_URL)"))) {
                throw 'Missing skill or final run link'
            }
            if (!$env:SKILL_NAME -and $body.Contains('docs-update')) { throw 'Leaked previous skill' }
            if ($env:SKILL_ERROR -in 'multiple','invalid') {
                $reason = if ($env:SKILL_ERROR -eq 'multiple') { '複数の指定があります。' } else { 'ラベル名が不正です。' }
                if (!$body.Contains("スキル（指定を確認してください） $reason") -or
                    !$body.TrimEnd().EndsWith("($env:RUN_URL)")) { throw 'Missing reason or run link' }
            }
            if (!$body.Contains($env:RUN_URL) -or $args[2] -ne $env:ISSUE) { throw 'Wrong issue or run link' }
            if ($env:DECISION -eq 'clarify' -and $env:CLASSIFICATION_REPORT -eq 'success' -and
                !$body.Contains('Test question')) { throw 'Missing clarification' }
            $automatic = $env:DECISION -eq 'clarify' -and $env:CLASSIFICATION_REPORT -eq 'success'
            if ($body.Contains('<!-- codex-clarify:') -ne $automatic) { throw 'Unexpected resume marker state' }
            if ($automatic -and (!$body.TrimEnd().EndsWith("<!-- codex-clarify:v1:123:1:$env:BASELINE -->") -or
                $body.Contains('ai-needs-review'))) { throw 'Incorrect baseline or conflicting manual instructions' }
            $deferred = $env:DECISION -in 'corrected','wait' -and $env:IMPLEMENT_RESULT -eq 'success'
            if ($body.Contains('<!-- codex-recheck:') -ne $deferred) { throw 'Unexpected recheck marker' }
            if ($deferred) {
                $hash = if ($env:DECISION -eq 'wait') { ('a' * 64) + ':23' } else { '-' }
                if (!$body.TrimEnd().EndsWith("<!-- codex-recheck:v1:123:12:$hash -->") -or
                    $body.Contains('Test question')) { throw 'Wrong recheck receipt or repeated question' }
            }
            if ($env:OUTCOME -eq 'test_failed' -and !$body.Contains('result.txt')) { throw 'Missing test report' }
            if ($env:FAILURE -and !$body.Contains('ai-needs-review')) { throw 'Missing recovery hint' }
            $state.comments += $args[2]
            if ($First -eq 'comment_failure') { Set-Variable LASTEXITCODE 1 -Scope Global }
            return
        }
        if ($args[0] -eq 'issue' -and $args[1] -eq 'edit' -and $env:OUTCOME -eq 'published') {
            if ($First -in 'changed_hold','record_rerun') { throw 'Must not release another hold' }
            if ($First -eq 'edit_failure') { Set-Variable LASTEXITCODE 1 -Scope Global }
            return
        }
        throw "Unexpected gh command: $args"
    }
    $LASTEXITCODE = 0
    $env:MAX_ISSUES = $Limit
    $env:EXCLUSIONS = ''
    try {
        foreach ($call in $calls) {
            [IO.File]::WriteAllText($env:GITHUB_OUTPUT, '')
            & $selectIssue
            $output = [IO.File]::ReadAllText($env:GITHUB_OUTPUT).Trim()
            if (!$output) { break }
            if ($output -notmatch '^number=(\d+)$') { throw 'Unexpected selection output' }
            $env:ISSUE = $Matches[1]
            $env:ARTIFACT_SUFFIX = "$env:ISSUE-1"
            $state.selected += $env:ISSUE
            $env:PREFLIGHT_RESULT = 'success'
            $env:PREFLIGHT_OUTCOME = 'clear'
            $env:IMPLEMENT_RESULT = 'success'
            $env:DECISION = 'implement'
            $env:PUBLISH_RESULT = 'success'
            $env:OUTCOME = 'published'
            $env:FAILURE = $env:RETRIED = $env:RECONCILED = ''
            $env:NO_CHANGES_REASON = ''
            $env:SKILL_NAME = $env:SKILL_ERROR = ''
            $env:CLASSIFICATION_REPORT = 'skipped'
            if ($state.selected.Count -eq 1) {
                switch ($First) {
                    { $_ -in 'multiple','invalid','definition','config','unavailable','check','actor' } {
                        if ($First -notin 'multiple','invalid') { $env:SKILL_NAME = 'docs-update' }
                        $env:SKILL_ERROR = $env:DECISION = $First
                        $env:PUBLISH_RESULT = 'skipped'
                        $env:OUTCOME = ''
                        if ($First -in 'config','unavailable') { $env:FAILURE = 'skill' }
                    }
                    'skill_hold' {
                        $env:SKILL_NAME = 'docs-update'
                        $env:SKILL_ERROR = 'changed'
                        $env:OUTCOME = $First
                    }
                    'clarify' { $env:DECISION = 'clarify'; $env:CLASSIFICATION_REPORT = 'success'; $env:PUBLISH_RESULT = 'skipped' }
                    { $_ -in 'corrected','wait' } { $env:DECISION = $First; $env:PUBLISH_RESULT = 'skipped'; $env:OUTCOME = '' }
                    'invalid_defer' { $env:DECISION = 'corrected'; $env:IMPLEMENT_RESULT = 'failure'; $env:PUBLISH_RESULT = 'skipped'; $env:OUTCOME = '' }
                    'report_failure' { $env:DECISION = 'clarify'; $env:CLASSIFICATION_REPORT = 'failure'; $env:PUBLISH_RESULT = 'skipped' }
                    { $_ -in 'pr_exists', 'branch_exists' } { $env:PREFLIGHT_OUTCOME = $First; $env:IMPLEMENT_RESULT = $env:PUBLISH_RESULT = 'skipped' }
                    'preflight_failure' { $env:PREFLIGHT_RESULT = 'failure'; $env:IMPLEMENT_RESULT = $env:PUBLISH_RESULT = 'skipped' }
                    'login_failure' { $env:IMPLEMENT_RESULT = 'failure'; $env:PUBLISH_RESULT = 'skipped' }
                    'test_failed' { $env:OUTCOME = $First }
                    { $_ -in 'auth','limit','exhausted','uncertain' } { $env:FAILURE = $First; $env:PUBLISH_RESULT = 'failure'; $env:OUTCOME = '' }
                    'publish_failure' { $env:PUBLISH_RESULT = 'failure' }
                    'blocked' { $env:OUTCOME = 'no_changes'; $env:NO_CHANGES_REASON = 'blocked' }
                    'unknown_reason' { $env:OUTCOME = 'no_changes' }
                    'already_satisfied' { $env:OUTCOME = 'no_changes'; $env:NO_CHANGES_REASON = $First }
                    'ineligible' { $env:OUTCOME = $First }
                }
            }
            [IO.File]::WriteAllText($env:GITHUB_OUTPUT, '')
            if ($First -eq 'record_rerun') { $env:GITHUB_RUN_ATTEMPT = '2' }
            & $recordIssue
            $next = [IO.File]::ReadAllText($env:GITHUB_OUTPUT).Trim()
            if (!$next) { break }
            if ($next -ne "next_exclusions=$($state.selected -join ',')" -or $state.selected.Count -ge $Limit) {
                throw "Unexpected continuation: $next"
            }
            $env:EXCLUSIONS = $next.Split('=')[1]
        }
        if ($ErrorText) { throw 'Expected failure was not raised' }
    } catch {
        $expectedOutput = if ($First -in 'api_failure','comment_failure','edit_failure') { 'failure=environment' } else { '' }
        if ($First -in 'changed_hold','record_rerun') { $expectedOutput = 'failure=conflict' }
        if (!$ErrorText -or !$_.Exception.Message.Contains($ErrorText) -or
            [IO.File]::ReadAllText($env:GITHUB_OUTPUT).Trim() -ne $expectedOutput) { throw }
    }
    if (($state.selected -join ',') -ne $Expected -or ($state.comments -join ',') -ne $Expected -or
        $state.reads -ne $Reads) { throw "$Name failed: $($state | ConvertTo-Json -Compress)" }
    Write-Host "PASS $Name"
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ("codex-batch-" + [guid]::NewGuid())
if (Test-Path -LiteralPath $temp) { throw 'Test directory exists' }
$saved = @{}
foreach ($key in 'RUNNER_TEMP','GITHUB_OUTPUT','RUN_URL','REPORT_DIR','MAX_ISSUES','EXCLUSIONS','ISSUE',
    'PREFLIGHT_RESULT','PREFLIGHT_OUTCOME','IMPLEMENT_RESULT','DECISION','PUBLISH_RESULT','OUTCOME','SKILL_ERROR','SKILL_NAME',
    'FAILURE','RETRIED','RECONCILED','NO_CHANGES_REASON','CLASSIFICATION_REPORT','PR_URL','RECOVERY_URL',
    'BASELINE','LAST_REPLY','RESUME','ARTIFACT_SUFFIX','GITHUB_RUN_ID','GITHUB_RUN_ATTEMPT','WORKER_MODE','HOLD_ID') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    $env:RUNNER_TEMP = $temp
    $env:GITHUB_OUTPUT = Join-Path $temp 'output'
    $env:RUN_URL = 'https://example.test/runs/123/attempts/1'
    $env:GITHUB_RUN_ID = '123'
    $env:GITHUB_RUN_ATTEMPT = '1'
    $env:WORKER_MODE = 'auto'
    $env:HOLD_ID = '789'
    $env:BASELINE = '789:' + ('a' * 64)
    $env:LAST_REPLY = '23'
    $env:RESUME = ''
    $env:PR_URL = $env:RECOVERY_URL = ''
    $env:REPORT_DIR = 'report'
    New-Item -ItemType Directory -Path (Join-Path $temp 'report') | Out-Null
    [IO.File]::WriteAllText((Join-Path $temp 'report/classification-report.md'), 'Test question')
    Test-Batch 'four candidates' '1,2,3' 3
    foreach ($local in 'multiple','invalid','definition','actor','check','skill_hold') {
        Test-Batch "skill hold $local then fresh selection" '1,2,3' 3 $local
    }
    foreach ($shared in 'config','unavailable') { Test-Batch "skill stop $shared" '1' 1 $shared }
    Test-Batch 'clarification then refreshed priorities' '1,4,2' 3 'clarify'
    Test-Batch 'one slot' '1' 1 'clarify' 1
    Test-Batch 'branch hold counts' '1,2' 2 'branch_exists' 2
    Test-Batch 'PR created after selection' '1,2,3' 3 'pr_exists'
    Test-Batch 'no candidates' '' 1 'empty'
    Test-Batch 'queue drains' '1' 2 'drained'
    Test-Batch 'issue became ineligible' '1,2,3' 3 'ineligible'
    Test-Batch 'known no change' '1,2,3' 3 'already_satisfied'
    Test-Batch 'individual test failure' '1,2,3' 3 'test_failed'
    foreach ($failure in 'auth','limit','exhausted','uncertain','login_failure','preflight_failure','publish_failure','report_failure','blocked','unknown_reason') {
        Test-Batch $failure '1' 1 $failure
    }
    Test-Batch 'list failed' '' 1 'api_failure' 3 'Could not list eligible issues'
    Test-Batch 'comment failed' '1' 1 'comment_failure' 3 'Could not record outcome'
    Test-Batch 'release failed' '1' 1 'edit_failure' 3 'Could not clear review label'
    Test-Batch 'normal hold replaced after publication' '1' 1 'changed_hold' 1 'Hold changed or unconfirmed'
    $env:RESUME = '12:' + ('b' * 64) + ':' + ('c' * 64) + ':' + ('d' * 64)
    Test-Batch 'correction before implementation then next candidate' '1,2' 2 'corrected' 2
    Test-Batch 'acknowledgement without repeating question' '1,2' 2 'wait' 2
    Test-Batch 'failed implementation cannot defer' '1' 1 'invalid_defer' 2
    Test-Batch 'resume and publish' '1' 1 'published' 1
    Test-Batch 'insufficient answer stays held' '1' 1 'clarify' 1
    Test-Batch 'hold replaced after publication' '1' 1 'changed_hold' 1 'Hold changed or unconfirmed'
    Test-Batch 'record rerun cannot release hold' '1' 1 'record_rerun' 1 'Hold changed or unconfirmed'
    Test-Batch 'normal rerun stops at selection' '' 0 'published' 1 'Start a new run'
    foreach ($limit in '0','4','1.5') { Test-Batch "invalid limit $limit" '' 0 'published' $limit 'max_issues must be' }
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    [IO.Directory]::Delete($temp, $true)
}
