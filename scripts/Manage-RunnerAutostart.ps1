#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Install','Start','Status','Remove','Watch')]
    [string]$Action,
    [Parameter(Mandatory)]
    [string]$RunnerDirectory,
    [string]$Registration,
    [guid]$InstallationId
)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $RunnerDirectory).FullName.TrimEnd('\')
if ($root -notmatch '^[A-Za-z]:\\.' -or "$root$PSCommandPath" -match "[%']") {
    throw 'Use a local directory without percent signs or single quotes.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $identity.User.Value
$engine = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$source = 'AIProgressManagement.Runner.v1'

function Get-RunnerKey([string]$Value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Value.ToUpperInvariant())
        return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '')
    } finally { $sha.Dispose() }
}

function Get-RegistrationKey {
    $path = Join-Path $root '.runner'
    if ((Get-Acl -LiteralPath $path).GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $sid) {
        throw 'Run as the owner of .runner.'
    }
    $config = Get-Content -LiteralPath $path -Encoding UTF8 -Raw | ConvertFrom-Json
    if (!$config.agentName -or !$config.agentId -or !$config.gitHubUrl -or $config.ephemeral) {
        throw 'Expected a registered, persistent repository runner.'
    }
    if ((Test-Path -LiteralPath "$root\.service") -or
        !(Test-Path -LiteralPath "$root\run.cmd" -PathType Leaf) -or
        !(Test-Path -LiteralPath "$root\bin\Runner.Listener.exe" -PathType Leaf)) {
        throw 'Expected a complete non-service runner installation.'
    }
    Get-RunnerKey "$($config.gitHubUrl)|$($config.agentId)|$($config.agentName)"
}

function Get-RunnerProcesses {
    $filter = "Name='Runner.Listener.exe' OR Name='Runner.Worker.exe' OR Name='RunnerService.exe'"
    foreach ($process in Get-CimInstance Win32_Process -Filter $filter) {
        if (!$process.ExecutablePath) { throw 'Cannot identify an existing runner process.' }
        if ($process.ExecutablePath -eq "$root\bin\$($process.Name)") {
            $process | Select-Object Name,ProcessId
        }
    }
}

function Write-RunnerEvent([string]$Event) {
    Add-Content -LiteralPath "$root\_diag\autostart.log" -Encoding UTF8 -Value "$(Get-Date -Format o) $Event"
}

function Invoke-RunnerWatch {
    # Hold across the whole run.cmd lifetime, including its update/retry gaps.
    try {
        $lock = [IO.File]::Open("$root\_diag\autostart.lock", 'OpenOrCreate', 'ReadWrite', 'None')
    } catch [IO.IOException] {
        # ERROR_SHARING_VIOLATION: a concurrent check already holds the lock.
        if ($_.Exception.GetBaseException().HResult -eq -2147024864) { return }
        throw
    }
    try {
        if (!$Registration -or (Get-RegistrationKey) -ne $Registration) {
            throw 'Runner registration changed.'
        }
        if (@(Get-RunnerProcesses).Count) { return }
        Write-RunnerEvent 'no listener or worker; starting run.cmd'
        Push-Location -LiteralPath $root
        try {
            & '.\run.cmd' *> $null
            $result = $LASTEXITCODE
        } finally { Pop-Location }
        Write-RunnerEvent "run.cmd exited ($result); next trigger will check again"
        # run.cmd can return zero even after a listener crash.
        exit 1
    } catch {
        Write-RunnerEvent 'check or launch failed; inspect task and runner diagnostics'
        throw
    } finally { $lock.Dispose() }
}

if ($Action -eq 'Watch') { Invoke-RunnerWatch; return }

$name = 'AIProgressManagement-Runner-' + (Get-RunnerKey $root).Substring(0,16)
$prefix = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}" -Action Watch -RunnerDirectory "{1}" -Registration ' -f $PSCommandPath,$root
$service = New-Object -ComObject Schedule.Service
$service.Connect()
$folder = $service.GetFolder('\')

function Get-ManagedTask {
    try { $task = $folder.GetTask($name) }
    catch {
        if ($_.Exception.GetBaseException().HResult -eq -2147024894) { return }
        throw
    }
    $definition = $task.Definition
    $principal = $definition.Principal
    $owner = $principal.UserId
    if ($owner -notmatch '^S-1-') {
        $owner = ([Security.Principal.NTAccount]$owner).Translate([Security.Principal.SecurityIdentifier]).Value
    }
    $exec = $definition.Actions.Item(1)
    $timer = $definition.Triggers.Item(1)
    if ($owner -ne $sid -or $principal.LogonType -ne 3 -or $principal.RunLevel -ne 0 -or
        $definition.RegistrationInfo.Source -ne $source -or
        $definition.RegistrationInfo.Description -notmatch '^Runner autostart [a-f0-9]{32}$' -or
        $definition.Actions.Count -ne 1 -or $exec.Type -ne 0 -or $exec.Path -ne $engine -or
        $exec.WorkingDirectory -ne $root -or $exec.Arguments -notmatch ('^'+[regex]::Escape($prefix)+'[A-F0-9]{64}$') -or
        $definition.Triggers.Count -ne 1 -or $timer.Type -ne 1 -or !$timer.Enabled -or
        $timer.Repetition.Interval -ne 'PT1M' -or $timer.Repetition.Duration -or $timer.EndBoundary -or
        $definition.Settings.MultipleInstances -ne 2 -or $definition.Settings.ExecutionTimeLimit -ne 'PT0S') {
        throw "Task ownership or definition mismatch: $name"
    }
    return $task
}

$task = Get-ManagedTask
if ($Action -eq 'Install') {
    if ($task) { throw "Existing task will not be replaced: $name" }
    $key = Get-RegistrationKey
    $InstallationId = [guid]::NewGuid()
    $definition = $service.NewTask(0)
    $definition.RegistrationInfo.Source = $source
    $definition.RegistrationInfo.Description = 'Runner autostart ' + $InstallationId.ToString('N')
    $definition.Principal.UserId = $sid
    $definition.Principal.LogonType = 3 # InteractiveToken
    $definition.Principal.RunLevel = 0
    $timer = $definition.Triggers.Create(1) # TimeTrigger, indefinite repetition while logged on
    $timer.StartBoundary = [datetime]::UtcNow.AddMinutes(1).ToString('yyyy-MM-ddTHH:mm:ssZ')
    $timer.Repetition.Interval = 'PT1M'
    $definition.Settings.MultipleInstances = 2 # IgnoreNew
    $definition.Settings.ExecutionTimeLimit = 'PT0S'
    $definition.Settings.DisallowStartIfOnBatteries = $false
    $definition.Settings.StopIfGoingOnBatteries = $false
    $definition.Settings.StartWhenAvailable = $true
    $exec = $definition.Actions.Create(0)
    $exec.Path = $engine
    $exec.WorkingDirectory = $root
    $exec.Arguments = $prefix + $key
    # TASK_CREATE only. A concurrent installation must never be overwritten.
    $null = $folder.RegisterTaskDefinition($name, $definition, 2, $sid, $null, 3, $null)
    $task = Get-ManagedTask
    if (!$task -or !$task.Enabled -or $task.Definition.Actions.Item(1).Arguments -ne ($prefix + $key) -or
        $task.Definition.RegistrationInfo.Description -ne $definition.RegistrationInfo.Description) {
        throw 'Could not verify installation.'
    }
}
if ($Action -eq 'Remove' -and $task) {
    if (!$InstallationId -or $task.Definition.RegistrationInfo.Description -ne ('Runner autostart ' + $InstallationId.ToString('N')) -or
        $task.Definition.Actions.Item(1).Arguments -ne ($prefix + (Get-RegistrationKey))) {
        throw 'Installation ID or runner registration mismatch. Refusing to remove task.'
    }
    # Do not stop an active listener or interrupt its job.
    $folder.DeleteTask($name, 0)
    $task = Get-ManagedTask
    if ($task) { throw 'Task still present.' }
}
if ($Action -eq 'Start') {
    if (!$task -or !$task.Enabled -or $task.Definition.Actions.Item(1).Arguments -ne ($prefix + (Get-RegistrationKey))) {
        throw 'No enabled task for this runner registration.'
    }
    $null = $task.Run($null)
}
$currentId = $null
if ($task) { $currentId = [guid]($task.Definition.RegistrationInfo.Description.Split(' ')[-1]) }
[pscustomobject]@{
    TaskName = $name
    Account = $identity.Name
    Installed = [bool]$task
    InstallationId = $currentId
    Enabled = $task.Enabled
    LastRun = $task.LastRunTime
    LastResult = $task.LastTaskResult
    NextCheck = $task.NextRunTime
    Processes = @(Get-RunnerProcesses)
}
