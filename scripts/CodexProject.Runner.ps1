# Run these functions from the Windows account that will host the listener.
function Get-ProjectRunners($Api) {
    $page = Invoke-ProjectApi "$Api/actions/runners?per_page=100"
    if ($page.total_count -ne @($page.runners).Count) { throw 'Incomplete runner list. Inspect manually.' }
    return $page.runners
}

function Find-ProjectRunner([array]$Runners, $Directory, $Name, $Repo) {
    $existing = @($Runners | Where-Object { $_.name -eq $Name })
    if (!(Test-Path -LiteralPath $Directory)) {
        if ($existing.Count) { throw 'Runner name already registered. Do not replace it.' }
        if (@($Runners | Where-Object { $_.labels.name -contains 'codex-issue' }).Count) {
            throw 'A codex-issue runner already exists. Review its use before adding another.'
        }
        return
    }
    $path = Join-Path $Directory '.runner'
    if ($existing.Count -ne 1 -or !(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Partial or unrelated installation. Inspect $Directory and GitHub before retrying."
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    foreach ($item in $Directory,$path,"$Directory\run.cmd","$Directory\bin","$Directory\bin\Runner.Listener.exe") {
        if (((Get-Item -LiteralPath $item -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-Acl -LiteralPath $item).GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $identity) {
            throw 'Runner files must be local and owned by this Windows account.'
        }
    }
    try { $config = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { throw 'Invalid runner configuration.' }
    $runner = $existing[0]
    if ($config.agentName -cne $Name -or $config.agentId -ne $runner.id -or
        $config.gitHubUrl.TrimEnd('/') -ine "https://github.com/$Repo" -or (Test-Path -LiteralPath "$Directory\.service")) {
        throw 'Runner registration does not match this account and repository.'
    }
    foreach ($label in 'self-hosted','Windows','X64','codex-issue') {
        if ($runner.labels.name -notcontains $label) { throw "Missing runner label: $label" }
    }
    return $runner
}

function New-WorkerProcess {
    $p = New-Object Diagnostics.Process
    $p.StartInfo.UseShellExecute = $false
    foreach ($key in @($p.StartInfo.EnvironmentVariables.Keys)) {
        if ($key -match '^(ACTIONS_|OPENAI_|CODEX_|GH_|GITHUB_|GIT_|NODE_OPTIONS$|NPM_TOKEN$|NODE_AUTH_TOKEN$)') {
            $p.StartInfo.EnvironmentVariables.Remove($key)
        }
    }
    return $p
}

function Invoke-LoginCommand($CliPath, $WorkerHome, [switch]$Status) {
    $p = New-WorkerProcess
    $p.StartInfo.EnvironmentVariables['CODEX_HOME'] = $WorkerHome
    $arguments = '-c forced_login_method=chatgpt login'
    if ($Status) { $arguments += ' status' }
    if ($CliPath -like '*.cmd') {
        if ($CliPath -match '[%"]') { throw 'Invalid CLI path.' }
        $p.StartInfo.FileName = "$env:SystemRoot\System32\cmd.exe"
        $p.StartInfo.Arguments = '/d /s /c ""' + $CliPath + '" ' + $arguments + '"'
    } else {
        $p.StartInfo.FileName = $CliPath
        $p.StartInfo.Arguments = $arguments
    }
    $p.StartInfo.RedirectStandardOutput = $true
    $p.StartInfo.RedirectStandardError = $true
    try {
        $null = $p.Start()
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        $p.WaitForExit()
        $message = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        return ($p.ExitCode -eq 0 -and (!$Status -or $message -match 'Logged in using ChatGPT'))
    } finally { $p.Dispose() }
}

function Assert-CodexLogin([switch]$AllowLogin) {
    $workerHome = Join-Path $env:LOCALAPPDATA 'codex-issue-worker'
    $cli = Get-Command codex.exe,codex.cmd -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$cli -and $AllowLogin) {
        & npm.cmd install --global '@openai/codex@0.171.0'
        if ($LASTEXITCODE) { throw 'Codex CLI installation failed.' }
        $cli = Get-Command codex.cmd -CommandType Application
    }
    if (!$cli) { throw 'No Codex CLI. Run Configure first.' }
    if ($AllowLogin) { $null = [IO.Directory]::CreateDirectory($workerHome) }
    if (!(Invoke-LoginCommand $cli.Source $workerHome -Status)) {
        if (!$AllowLogin) { throw 'Worker ChatGPT login not confirmed.' }
        Write-Output 'Complete ChatGPT login in your browser. If it does not open, use the README login steps.'
        if (!(Invoke-LoginCommand $cli.Source $workerHome) -or !(Invoke-LoginCommand $cli.Source $workerHome -Status)) {
            throw 'Worker ChatGPT login not confirmed. Sign in before retrying.'
        }
    }
    Write-Output 'Worker ChatGPT login verified.'
}

function Get-RunnerAsset {
    $release = Invoke-ProjectApi 'repos/actions/runner/releases/latest'
    $tag = $release.tag_name
    if ($tag -notmatch '^v\d+\.\d+\.\d+$') { throw 'Unexpected runner release.' }
    $name = "actions-runner-win-x64-$($tag.Substring(1)).zip"
    $matchesForWindows = @($release.assets | Where-Object { $_.name -ceq $name })
    $url = "https://github.com/actions/runner/releases/download/$tag/$name"
    if ($matchesForWindows.Count -ne 1 -or $matchesForWindows[0].browser_download_url -cne $url -or
        $matchesForWindows[0].digest -notmatch '^sha256:[a-f0-9]{64}$') {
        throw 'No unique official Windows x64 runner archive with a SHA-256 digest.'
    }
    return $matchesForWindows[0]
}

function Register-ProjectRunner($Api, $Directory, $Name, $Repo) {
    # Pass the short-lived input only to this child. Never put it in argv or files.
    $p = New-WorkerProcess
    $p.StartInfo.FileName = Join-Path $Directory 'bin\Runner.Listener.exe'
    $p.StartInfo.WorkingDirectory = $Directory
    $p.StartInfo.Arguments = "configure --unattended --url https://github.com/$Repo --name $Name --labels codex-issue --work _work"
    $p.StartInfo.RedirectStandardOutput = $true
    $p.StartInfo.RedirectStandardError = $true
    $response = Invoke-ProjectApi "$Api/actions/runners/registration-token" POST
    try {
        if (!$response.token) { throw 'Missing registration response.' }
        $p.StartInfo.EnvironmentVariables['ACTIONS_RUNNER_INPUT_TOKEN'] = $response.token
        $null = $p.Start()
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        $p.WaitForExit()
        $null = $stdout.GetAwaiter().GetResult()
        $null = $stderr.GetAwaiter().GetResult()
        if ($p.ExitCode) { throw 'Registration failed.' }
    } catch {
        throw 'Runner registration uncertain. Check GitHub and local configuration before retrying.'
    } finally {
        $p.StartInfo.EnvironmentVariables.Remove('ACTIONS_RUNNER_INPUT_TOKEN')
        $response = $null
        $p.Dispose()
    }
}

function Install-ProjectRunner($Api, $Directory, $Name, $Repo) {
    $asset = Get-RunnerAsset
    $parent = Split-Path -Parent $Directory
    $null = [IO.Directory]::CreateDirectory($parent)
    $null = New-Item -ItemType Directory -Path $Directory -ErrorAction Stop
    $archive = Join-Path $Directory 'runner.zip'
    Write-Output "Installing $($asset.name) in $Directory"
    Invoke-WebRequest -UseBasicParsing -Uri $asset.browser_download_url -OutFile $archive
    if ("sha256:$((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash)" -ine $asset.digest) {
        throw 'Runner SHA-256 mismatch. Nothing was executed.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $Directory
    Remove-Item -LiteralPath $archive
    $current = @(Get-ProjectRunners $Api)
    if (@($current | Where-Object { $_.name -eq $Name -or $_.labels.name -contains 'codex-issue' }).Count) {
        throw 'Runner appeared during installation. Inspect before registering.'
    }
    Register-ProjectRunner $Api $Directory $Name $Repo
    $runner = Find-ProjectRunner @(Get-ProjectRunners $Api) $Directory $Name $Repo
    if (!$runner) { throw 'Runner registration not confirmed.' }
    Write-Output "Registered runner $($runner.id) ($Name)."
}
