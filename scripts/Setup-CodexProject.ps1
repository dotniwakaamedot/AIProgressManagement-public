#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$TargetPath,
    [ValidateSet('Plan','Propose','Configure','Start')][string]$Stage = 'Plan',
    [string]$Repository
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. "$PSScriptRoot\CodexProject.Helpers.ps1"
. "$PSScriptRoot\CodexProject.Runner.ps1"

$root = (Get-Item -LiteralPath $TargetPath).FullName
$files = & "$PSScriptRoot\Install-CodexIssueWorkflow.ps1" -TargetPath $root -SingleIssue -AsManifest
$origin = & git.exe -C $root remote get-url origin 2>$null
if ($LASTEXITCODE -ne 0) { throw 'Cannot read origin.' }
$repo = Get-ProjectName $origin
if (($Repository -and $Repository -ine $repo) -or ($Stage -ne 'Plan' -and !$Repository)) {
    throw "Confirm the target with -Repository $repo (must match origin)."
}
$api = "repos/$repo"
$info = Invoke-ProjectApi $api
if ($info.full_name -ine $repo -or !$info.private -or $info.archived -or !$info.has_issues -or !$info.permissions.admin) {
    throw 'Expected an active private GitHub.com repository with Issues and admin access.'
}
$branch = $info.default_branch
$base = (Invoke-ProjectApi "$api/branches/$([uri]::EscapeDataString($branch))").commit.sha
$state = Get-WorkflowState $api $base $files
$localWork = Test-LocalWorkflowWork $root $files $state.Status
$policy = Invoke-ProjectApi "$api/actions/permissions"
$permissions = Invoke-ProjectApi "$api/actions/permissions/workflow"
$runners = @(Get-ProjectRunners $api)
$runnerName = "codex-$($info.id)"
$directory = Join-Path $env:LOCALAPPDATA "AIProgressManagement\Runners\$runnerName"
Write-Output "$repo ($branch @ $base) | workflow files: $($state.Status)"
if ($localWork) { Write-Warning 'Local workflow changes detected. Reconcile existing work before setup.' }
Write-Output "Actions enabled: $($policy.enabled) | allowed: $($policy.allowed_actions) | PR creation/approval: $($permissions.can_approve_pull_request_reviews)"
Write-Output "Repository runners: $($runners.Count) | dedicated path: $directory"
foreach ($runner in $runners) { Write-Output "Runner $($runner.id): $($runner.status) busy=$($runner.busy)" }
if ($state.Status -eq 'Installed') {
    $workflow = Invoke-ProjectApi "$api/actions/workflows/codex-issues.yml"
    Write-Output "Codex issue worker: $($workflow.state)"
}
if ($Stage -eq 'Plan') {
    if ($localWork) { Write-Output 'Setup paused for local workflow review.' }
    elseif ($state.Status -eq 'Conflict') {
        Write-Warning 'Conflicting or partial installation. Manual review required.'
    } elseif ($state.Status -eq 'Missing') {
        Write-Output 'Propose: draft PR for three manual workflows (maximum one Issue). Merge after review.'
    }
    Write-Output 'Configure: verify ChatGPT login and set up PR permission and a Windows x64 runner if missing.'
    Write-Output 'Start: run the verified listener in this terminal. No workflow dispatch.'
    foreach ($tool in 'gh.exe','git.exe','npm.cmd','codex.exe','codex.cmd','python.exe') {
        Write-Output ("{0}: {1}" -f $tool, [bool](Get-Command $tool -ErrorAction SilentlyContinue))
    }
    return
}
if ($localWork) { throw 'Review the local workflow files and any existing PR first.' }
if ($state.Status -eq 'Conflict') { throw 'Existing workflows differ or are incomplete. Review them manually. No overwrite.' }
if ($Stage -eq 'Propose') {
    if ($state.Status -eq 'Installed') { Write-Output 'Already installed.'; return }
    if ($PSCmdlet.ShouldProcess($repo, 'Publish setup branch and draft pull request')) {
        New-WorkflowProposal $api $repo $branch $base $state.Tree $files
    }
    return
}
if ($state.Status -ne 'Installed' -or !$policy.enabled -or $workflow.state -cne 'active' -or
    $workflow.path -cne '.github/workflows/codex-issues.yml') {
    throw 'Review and merge the setup PR, then check Actions and the worker are enabled.'
}
if ($policy.allowed_actions -ne 'all') {
    Write-Warning 'Check the Actions allowlist for the actions used in the reviewed workflows.'
}
if (![Environment]::Is64BitOperatingSystem -or $env:OS -ne 'Windows_NT' -or
    !(Test-Path -LiteralPath "$env:ProgramFiles\Git\bin\bash.exe" -PathType Leaf)) {
    throw 'Windows x64 and Git Bash are required.'
}
$registered = Find-ProjectRunner $runners $directory $runnerName $repo
if ($Stage -eq 'Configure') {
    if (!$PSCmdlet.ShouldProcess($repo, 'Prepare Codex login, allow PR creation/approval and register dedicated runner')) { return }
    Assert-CodexLogin -AllowLogin
    $current = Invoke-ProjectApi $api
    if ($current.id -ne $info.id -or !$current.private -or $current.default_branch -cne $branch -or
        (Invoke-ProjectApi "$api/branches/$([uri]::EscapeDataString($branch))").commit.sha -cne $base) {
        throw 'Repository changed during login. Run Plan again.'
    }
    if (!$permissions.can_approve_pull_request_reviews) {
        Enable-WorkerPullRequest $api $permissions
    }
    if (!$registered) {
        Install-ProjectRunner $api $directory $runnerName $repo
    }
    Write-Output 'Configured. Run Plan to inspect the registration, then Start when ready.'
    return
}
if (!$registered -or !$permissions.can_approve_pull_request_reviews) { throw 'Run Configure first.' }
if ($registered.status -ne 'offline' -or $registered.busy) { throw 'Runner already online or busy. Do not start another listener.' }
if ($PSCmdlet.ShouldProcess($repo, 'Start runner in foreground; queued jobs may run')) {
    Assert-CodexLogin
    foreach ($status in 'queued','in_progress','waiting','pending','requested') {
        $pending = Invoke-ProjectApi "$api/actions/runs?status=$status&per_page=1"
        if ($pending.total_count -ne 0) { throw "Review outstanding Actions runs ($status) before starting." }
    }
    $filter = "Name='Runner.Listener.exe' OR Name='Runner.Worker.exe' OR Name='RunnerService.exe'"
    foreach ($process in Get-CimInstance Win32_Process -Filter $filter) {
        if (!$process.ExecutablePath -or $process.ExecutablePath.StartsWith("$directory\",[StringComparison]::OrdinalIgnoreCase)) {
            throw 'A runner process exists or cannot be identified. Inspect before starting.'
        }
    }
    Write-Output "Starting $runnerName. Confirm Idle in GitHub. Stop with Ctrl+C after jobs finish."
    $listener = New-WorkerProcess
    $listener.StartInfo.FileName = "$env:SystemRoot\System32\cmd.exe"
    $listener.StartInfo.WorkingDirectory = $directory
    $listener.StartInfo.Arguments = '/d /c .\run.cmd'
    try {
        $null = $listener.Start()
        $listener.WaitForExit()
        if ($listener.ExitCode -ne 0) { throw 'Listener failed. Check runner diagnostics.' }
    } finally { $listener.Dispose() }
}
