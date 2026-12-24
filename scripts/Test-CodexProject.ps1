#requires -Version 5.1
# Offline. No GitHub credentials, runner, network, or writes to a target checkout.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. "$PSScriptRoot\CodexProject.Helpers.ps1"
. "$PSScriptRoot\CodexProject.Runner.ps1"
$passed = 0
function Assert-SetupTest($Condition, $Title) {
    if (!$Condition) { throw "Failed: $Title" }
    $script:passed++
}
function Assert-SetupStop([scriptblock]$Action, $Pattern) {
    try { $null = & $Action } catch {
        if ($_.Exception.Message -notmatch $Pattern) { throw }
        $script:passed++
        return
    }
    throw "Expected stop: $Pattern"
}

$files = & "$PSScriptRoot\Install-CodexIssueWorkflow.ps1" -TargetPath (Split-Path $PSScriptRoot) -SingleIssue -AsManifest
$caller = $files['codex-issues.yml']
Assert-SetupTest ($files.Count -eq 3 -and $caller -match '(?m)^      max_issues: 1$' -and
    $caller -match 'codex-targeted' -and $caller -notmatch '(?m)^  schedule:') 'manual single-issue caller'
foreach ($key in 'mode','issue_number','request_id') {
    Assert-SetupTest (([regex]::Matches($caller, "(?m)^      $key`:")).Count -eq 2) "pass through $key"
}
Assert-SetupTest ((Get-ProjectName 'git@github.com:owner/sample.git') -ceq 'owner/sample') 'SSH origin'
Assert-SetupTest ((Get-ProjectName 'https://github.com/owner/sample') -ceq 'owner/sample') 'HTTPS origin'
Assert-SetupStop { Get-ProjectName 'https://github.com.example/owner/sample' } 'GitHub.com origin'
Assert-SetupStop { Get-ProjectName 'https://user@github.com/owner/sample' } 'GitHub.com origin'
& {
    function git.exe {
        if ($args -notcontains '.github/workflows/codex-issues.yml') { throw 'Unexpected path filter.' }
        Set-Variable -Scope 1 -Name LASTEXITCODE -Value 0
        if ($dirty) { return '?? .github/workflows/codex-issues.yml' }
    }
    $dirty = $true
    Assert-SetupTest (Test-LocalWorkflowWork $PSScriptRoot $files Missing) 'preserve untracked workflow'
    $dirty = $false
    Assert-SetupTest (!(Test-LocalWorkflowWork $PSScriptRoot $files Missing)) 'clean workflow path'
}

# Replace the entire GitHub transport. An unexpected call fails the test.
$treeId = 'a'*40
$baseId = 'b'*40
$headId = 'c'*40
$repo = 'owner/sample'
$api = "repos/$repo"
$entries = @()
$truncated = $false
$hasPr = $false
$hasRef = $false
$denyPermission = $false
$allowed = $false
$writes = [Collections.Generic.List[string]]::new()
function Invoke-ProjectApi($Path,$Method='GET',$Body) {
    if ($Method -ne 'GET') { $writes.Add($Path) }
    switch -Regex ($Path) {
        '/git/commits/b{40}$' { return @{tree=@{sha=$treeId}} }
        '/git/trees/a{40}\?recursive=1$' { return @{truncated=$truncated;sha=$treeId;tree=$entries} }
        '/git/blobs/(.*)$' {
            $text = $files[$Matches[1]]
            return @{content=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text))}
        }
        '/pulls\?' { if ($hasPr) { return @{html_url='existing'} }; return }
        '/git/matching-refs/' { if ($hasRef) { return @{ref='refs/heads/setup/codex-issue-worker'} }; return }
        '/git/trees$' {
            if ($Body.base_tree -ne $treeId -or $Body.tree.Count -ne 3) { throw 'wrong tree' }
            return @{sha='d'*40}
        }
        '/git/commits$' {
            if ($Body.parents[0] -ne $baseId) { throw 'wrong parent' }
            return @{sha=$headId}
        }
        '/git/refs$' { $script:hasRef=$true; return }
        '/git/ref/heads/' { return @{object=@{sha=$headId}} }
        '/pulls$' {
            if (!$Body.draft -or $Body.base -ne 'main') { throw 'not draft' }
            $script:hasPr=$true
            return @{number=8}
        }
        '/pulls/8$' {
            return @{draft=$true;base=@{ref='main'};head=@{sha=$headId;repo=@{full_name=$repo}};changed_files=3;html_url='test-pr'}
        }
        '/permissions/workflow$' {
            if ($Method -eq 'PUT') {
                if ($Body.Count -ne 1 -or !$Body.can_approve_pull_request_reviews) { throw 'unexpected permission change' }
                $script:allowed = !$denyPermission
                return
            }
            return @{can_approve_pull_request_reviews=$allowed;default_workflow_permissions='read'}
        }
        '/releases/latest$' {
            $asset = 'actions-runner-win-x64-2.0.1.zip'
            return @{tag_name='v2.0.1';assets=@(@{name=$asset;browser_download_url="https://github.com/actions/runner/releases/download/v2.0.1/$asset";digest=$digest})}
        }
        default { throw "Unexpected call: $Path" }
    }
}
Assert-SetupTest ((Get-WorkflowState $api $baseId $files).Status -eq 'Missing') 'fresh target'
$truncated = $true
Assert-SetupStop { Get-WorkflowState $api $baseId $files } 'Incomplete Git tree'
$truncated = $false
foreach ($name in $files.Keys) {
    $entries += @{path=".github/workflows/$name";mode='100644';sha=$name}
    if ($entries.Count -lt 3) {
        Assert-SetupTest ((Get-WorkflowState $api $baseId $files).Status -eq 'Conflict') 'partial installation'
    }
}
Assert-SetupTest ((Get-WorkflowState $api $baseId $files).Status -eq 'Installed') 'all three files'
$entries[1].mode='120000'
Assert-SetupTest ((Get-WorkflowState $api $baseId $files).Status -eq 'Conflict') 'no symlink'
Assert-SetupTest ($writes.Count -eq 0) 'no setup writes during inspection'
$proposal = New-WorkflowProposal $api $repo main $baseId $treeId $files
Assert-SetupTest ($proposal -match 'test-pr' -and $writes.Count -eq 4) 'draft proposal readback'
$null = New-WorkflowProposal $api $repo main $baseId $treeId $files
Assert-SetupTest ($writes.Count -eq 4) 'no duplicate after success'
$hasPr=$false
Assert-SetupStop { New-WorkflowProposal $api $repo main $baseId $treeId $files } 'branch already exists'
Assert-SetupTest ($writes.Count -eq 4) 'no duplicate after partial publication'
$before = @{default_workflow_permissions='read';can_approve_pull_request_reviews=$false}
Enable-WorkerPullRequest $api $before
Assert-SetupTest $allowed 'permission readback'
$allowed=$false
$denyPermission=$true
Assert-SetupStop { Enable-WorkerPullRequest $api $before } 'Verify Actions'
$digest='sha256:' + ('a'*64)
Assert-SetupTest ((Get-RunnerAsset).name -eq 'actions-runner-win-x64-2.0.1.zip') 'official asset'
$digest=''
Assert-SetupStop { Get-RunnerAsset } 'SHA-256'

$dir = Join-Path ([IO.Path]::GetTempPath()) ("worker-test-" + [guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $dir) { throw 'Unexpected fixture collision.' }
Assert-SetupStop { Find-ProjectRunner @(@{name='codex-1'}) $dir 'codex-1' $repo } 'already registered'
$null = New-Item -ItemType Directory -Path $dir
$mock = Join-Path $dir 'test login.cmd'
try {
    Assert-SetupStop { Find-ProjectRunner @() $dir 'codex-1' $repo } 'Partial'
    [IO.File]::WriteAllText($mock, "@echo off`r`necho Logged in using ChatGPT 1>&2`r`nexit /b 0`r`n")
    Assert-SetupTest (Invoke-LoginCommand $mock $dir -Status) 'login via stderr'
    [IO.File]::WriteAllText($mock, "@echo off`r`necho Logged in using an API key`r`nexit /b 0`r`n")
    Assert-SetupTest (!(Invoke-LoginCommand $mock $dir -Status)) 'wrong login type'
    [IO.File]::WriteAllText($mock, "@echo off`r`necho Logged in using ChatGPT`r`nexit /b 1`r`n")
    Assert-SetupTest (!(Invoke-LoginCommand $mock $dir -Status)) 'failed login'
    $null = New-Item -ItemType Directory -Path "$dir\bin"
    [IO.File]::WriteAllText("$dir\run.cmd",'')
    [IO.File]::WriteAllText("$dir\bin\Runner.Listener.exe",'')
    [IO.File]::WriteAllText("$dir\.runner",'{"agentId":42,"agentName":"codex-1","gitHubUrl":"https://github.com/owner/sample"}')
    $labels = @('self-hosted','Windows','X64','codex-issue') | ForEach-Object { [pscustomobject]@{name=$_} }
    $runner = [pscustomobject]@{id=42;name='codex-1';labels=$labels}
    Assert-SetupTest ((Find-ProjectRunner @($runner) $dir 'codex-1' $repo).id -eq 42) 'reuse matching runner'
    Assert-SetupStop { Find-ProjectRunner @($runner) $dir 'codex-1' 'owner/other' } 'does not match'
    $runner.id = 99
    Assert-SetupStop { Find-ProjectRunner @($runner) $dir 'codex-1' $repo } 'does not match'
} finally {
    foreach ($file in $mock,"$dir\run.cmd","$dir\bin\Runner.Listener.exe","$dir\.runner") {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    if (Test-Path -LiteralPath "$dir\bin") { [IO.Directory]::Delete("$dir\bin") }
    [IO.Directory]::Delete($dir)
}
Assert-SetupTest (!(Test-Path -LiteralPath $dir)) 'fixture cleanup'
Write-Output "$passed offline setup checks passed."
