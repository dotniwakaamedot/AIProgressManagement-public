# Helpers for Setup-CodexProject.ps1. No work at import time.
function Get-ProjectName([string]$Url) {
    if ($Url -notmatch '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([a-z0-9-]+/[a-z0-9_.-]+?)(?:\.git)?/?$') {
        throw 'Expected a GitHub.com origin without embedded credentials.'
    }
    $name = $Matches[1]
    if ($name -match '/\.\.?$') { throw 'Invalid repository.' }
    return $name
}

function Invoke-ProjectApi([string]$Path, [ValidateSet('GET','POST','PUT')]$Method = 'GET', $Body = $null) {
    if ($Path -match '[\s"]') { throw 'Invalid API path.' }
    $p = New-Object System.Diagnostics.Process
    $p.StartInfo.FileName = (Get-Command gh.exe -CommandType Application | Select-Object -First 1).Source
    $p.StartInfo.Arguments = "api --hostname github.com --method $Method $Path"
    $p.StartInfo.UseShellExecute = $false
    $p.StartInfo.CreateNoWindow = $true
    $p.StartInfo.RedirectStandardInput = $true
    $p.StartInfo.RedirectStandardOutput = $true
    $p.StartInfo.RedirectStandardError = $true
    $p.StartInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p.StartInfo.EnvironmentVariables.Remove('GH_DEBUG')
    if ($null -ne $Body) {
        $data = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10 -Compress))
        $p.StartInfo.Arguments += ' --input -'
    }
    try {
        $null = $p.Start()
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        if ($null -ne $Body) { $p.StandardInput.BaseStream.Write($data,0,$data.Length) }
        $p.StandardInput.Close()
        $p.WaitForExit()
        $null = $stderr.GetAwaiter().GetResult()
        $result = $stdout.GetAwaiter().GetResult()
        if ($p.ExitCode -ne 0) { throw 'gh failed' }
        if ($result) { return ($result | ConvertFrom-Json -ErrorAction Stop) }
    } catch {
        throw "GitHub $Method $Path failed. Check gh authentication, permissions and current state before retrying."
    } finally { $p.Dispose() }
}

function Test-LocalWorkflowWork($Root, $Files, $Status) {
    $paths = @($Files.Keys | ForEach-Object { ".github/workflows/$_" })
    $changes = & git.exe --no-optional-locks -C $Root status --porcelain=v1 --untracked-files=all -- @paths
    if ($LASTEXITCODE -ne 0) { throw 'Cannot check local workflow changes.' }
    if ($changes) { return $true }
    if ($Status -eq 'Missing') {
        foreach ($path in $paths) {
            if (Test-Path -LiteralPath (Join-Path $Root $path)) { return $true }
        }
    }
    return $false
}

function Get-WorkflowState($Api, $Commit, $Files) {
    $treeId = (Invoke-ProjectApi "$Api/git/commits/$Commit").tree.sha
    if ($treeId -notmatch '^[a-f0-9]{40}$') { throw 'Invalid base tree.' }
    $tree = Invoke-ProjectApi "$Api/git/trees/$($treeId)?recursive=1"
    if ($tree.truncated -or $tree.sha -cne $treeId) { throw 'Incomplete Git tree.' }
    $matched = 0
    $status = 'Conflict'
    foreach ($name in $Files.Keys) {
        $path = ".github/workflows/$name"
        $entry = @($tree.tree | Where-Object { $_.path -eq $path })
        if (!$entry.Count) { continue }
        if ($entry.Count -ne 1 -or $entry[0].path -cne $path -or $entry[0].mode -ne '100644') {
            return @{Status='Conflict'}
        }
        $blob = Invoke-ProjectApi "$Api/git/blobs/$($entry[0].sha)"
        $text = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($blob.content))
        if ($text.Replace("`r`n","`n") -cne $Files[$name]) { return @{Status='Conflict'} }
        $matched++
    }
    if ($matched -eq $Files.Count) { $status = 'Installed' }
    if (!$matched) { $status = 'Missing' }
    foreach ($dir in '.github','.github/workflows') {
        if (@($tree.tree | Where-Object { $_.path -eq $dir -and ($_.path -cne $dir -or $_.type -ne 'tree') }).Count) {
            $status = 'Conflict'
        }
    }
    return @{Status=$status;Tree=$tree.sha}
}

function New-WorkflowProposal($Api, $Repo, $Branch, $Base, $Tree, $Files) {
    $head = 'setup/codex-issue-worker'
    $owner = $Repo.Split('/')[0]
    $prs = @(Invoke-ProjectApi "$Api/pulls?state=all&head=$($owner)%3Asetup%2Fcodex-issue-worker")
    if ($prs.Count) {
        Write-Output "Existing setup PR. Review before continuing: $($prs[0].html_url)"
        return
    }
    $refs = @(Invoke-ProjectApi "$Api/git/matching-refs/heads/$head" | Where-Object { $_.ref -ceq "refs/heads/$head" })
    if ($refs.Count) { throw 'Setup branch already exists. Inspect it and create the PR manually if appropriate.' }
    $entries = foreach ($name in $Files.Keys) {
        @{path=".github/workflows/$name";mode='100644';type='blob';content=$Files[$name]}
    }
    $newTree = Invoke-ProjectApi "$Api/git/trees" POST @{base_tree=$Tree;tree=$entries}
    if ($newTree.sha -notmatch '^[a-f0-9]{40}$') { throw 'Invalid proposal tree.' }
    $commit = Invoke-ProjectApi "$Api/git/commits" POST @{
        message='Install manual Codex issue worker';tree=$newTree.sha;parents=@($Base)
    }
    if ($commit.sha -notmatch '^[a-f0-9]{40}$') { throw 'Invalid proposal commit.' }
    $null = Invoke-ProjectApi "$Api/git/refs" POST @{ref="refs/heads/$head";sha=$commit.sha}
    $ref = Invoke-ProjectApi "$Api/git/ref/heads/$head"
    if ($ref.object.sha -cne $commit.sha) { throw 'Branch mismatch. Inspect before continuing.' }
    $pr = Invoke-ProjectApi "$Api/pulls" POST @{
        title='Install manual Codex issue worker';base=$Branch;head=$head;draft=$true
        body='Adds three workflows for manual dispatch only, capped at one issue. Review permissions, runner isolation and workflow changes before merging. No live run requested.'
    }
    $check = Invoke-ProjectApi "$Api/pulls/$($pr.number)"
    if (!$check.draft -or $check.base.ref -cne $Branch -or $check.head.sha -cne $commit.sha -or
        $check.head.repo.full_name -ine $Repo -or $check.changed_files -ne 3) {
        throw 'Inspect the setup PR. Unexpected head, base or file count.'
    }
    Write-Output "Review the three files and merge after approval: $($check.html_url)"
}

function Enable-WorkerPullRequest($Api, $Before) {
    $path = "$Api/actions/permissions/workflow"
    if ($Before.default_workflow_permissions -notin 'read','write') { throw 'Unknown default workflow permission.' }
    $latest = Invoke-ProjectApi $path
    if ($latest.default_workflow_permissions -ne $Before.default_workflow_permissions) {
        throw 'Workflow permissions changed. Check the current policy before retrying.'
    }
    if ($latest.can_approve_pull_request_reviews) { return }
    $null = Invoke-ProjectApi $path PUT @{can_approve_pull_request_reviews=$true}
    $after = Invoke-ProjectApi $path
    if (!$after.can_approve_pull_request_reviews -or $after.default_workflow_permissions -ne $Before.default_workflow_permissions) {
        throw 'Verify Actions workflow permissions manually.'
    }
}
