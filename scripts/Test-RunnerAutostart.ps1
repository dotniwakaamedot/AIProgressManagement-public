# Windows PowerShell 5.1. No registered tasks, GitHub access or real runner required.
param([switch]$CheckProcesses)
$ErrorActionPreference = 'Stop'
$manage = Join-Path $PSScriptRoot 'Manage-RunnerAutostart.ps1'
$fixture = Join-Path $env:TEMP ("runner test " + [guid]::NewGuid().ToString('N'))
$account = [Security.Principal.WindowsIdentity]::GetCurrent()
$store = @{Task=$null; Processes=@()}
# Only create an in-memory definition. Registration stays on the test double.
$windowsService = Microsoft.PowerShell.Utility\New-Object -ComObject Schedule.Service
$windowsService.Connect()

function Assert-Case($Condition, $Name) {
    if (!$Condition) { throw "FAIL $Name" }
    Write-Host "PASS $Name"
}
function Assert-Rejected([scriptblock]$Operation, $Pattern) {
    try { & $Operation | Out-Null } catch {
        if ($_.Exception.Message -notmatch $Pattern) { throw }
        Write-Host "PASS rejected: $Pattern"
        return
    }
    throw "FAIL expected rejection: $Pattern"
}
function Get-CimInstance($ClassName,$Filter) {
    foreach ($entry in $store.Processes) { $entry }
}

function Start-TestWatch($Definition) {
    $child = Start-Process -FilePath $Definition.Path -ArgumentList $Definition.Arguments -WorkingDirectory $fixture -WindowStyle Hidden -PassThru
    $null = $child.Handle
    return $child
}

function Test-ConcurrentWatch($Definition) {
    # Use the actual scheduled command line, with an isolated run.cmd that exits on signal.
    Set-Content -LiteralPath "$fixture\run.cmd" -Encoding Ascii -Value @(
        '@echo launch>>child-starts.txt'
        '@powershell.exe -NoProfile -NonInteractive -Command "for ($i=0; $i -lt 300 -and !(Test-Path -LiteralPath release); $i++) { Start-Sleep -Milliseconds 100 }"'
        '@exit /b 27'
    )
    $first = Start-TestWatch $Definition
    $second = $null
    try {
        $deadline = [datetime]::UtcNow.AddSeconds(15)
        while (!(Test-Path -LiteralPath "$fixture\child-starts.txt") -and !$first.HasExited -and [datetime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 100
        }
        Assert-Case ((Test-Path -LiteralPath "$fixture\child-starts.txt") -and !$first.HasExited) 'task command starts the isolated batch'
        $second = Start-TestWatch $Definition
        Assert-Case ($second.WaitForExit(10000) -and $second.ExitCode -eq 0 -and !$first.HasExited -and
            @(Get-Content -LiteralPath "$fixture\child-starts.txt").Count -eq 1) 'concurrent process skips launch without reporting a crash'
    } finally {
        Set-Content -LiteralPath "$fixture\release" -Value 'release' -Encoding Ascii
        if ($second) { $second.WaitForExit(); $second.Dispose() }
        $first.WaitForExit()
        $code = $first.ExitCode
        $first.Dispose()
    }
    $log = "$fixture\_diag\autostart.log"
    Assert-Case ($code -eq 1 -and @(Select-String -LiteralPath $log -SimpleMatch 'run.cmd exited (27)').Count -eq 1) 'nonzero batch exit recorded by the watcher process'
    $next = Start-TestWatch $Definition
    try {
        $next.WaitForExit()
        Assert-Case ($next.ExitCode -eq 1 -and @(Get-Content -LiteralPath "$fixture\child-starts.txt").Count -eq 2 -and
            @(Select-String -LiteralPath $log -SimpleMatch 'run.cmd exited (27)').Count -eq 2) 'next process acquires released lock and starts exactly once'
    } finally { $next.Dispose() }
}

# Exercise the real registration checks against an in-memory Task Scheduler.
function New-Object($ComObject) {
    if ($ComObject -ne 'Schedule.Service') { throw 'Unexpected COM object' }
    $mock = [pscustomobject]@{}
    $mock | Add-Member ScriptMethod Connect {}
    $mock | Add-Member ScriptMethod GetFolder { $this }
    $mock | Add-Member ScriptMethod GetTask {
        if (!$store.Task) { throw [IO.FileNotFoundException]::new('No task') }
        $store.Task
    }
    $mock | Add-Member ScriptMethod DeleteTask { $store.Task=$null }
    $mock | Add-Member ScriptMethod NewTask { $windowsService.NewTask(0) }
    $mock | Add-Member ScriptMethod RegisterTaskDefinition {
        param($name,$definition,$flags,$user,$password,$logon)
        if ($flags -ne 2 -or $logon -ne 3 -or $password -or $user -ne $account.User.Value) {
            throw 'Unexpected task credentials or flags'
        }
        $definition.Principal.UserId=$account.Name
        $store.Task=[pscustomobject]@{Definition=$definition; Enabled=$true; Calls=0}
        $store.Task | Add-Member ScriptMethod Run { $this.Calls++ }
    }
    $mock
}

if (Test-Path -LiteralPath $fixture) { throw 'Fixture collision' }
$null = New-Item -ItemType Directory -Path $fixture
try {
    $null = New-Item -ItemType Directory -Path "$fixture\bin","$fixture\_diag"
    Set-Content -LiteralPath "$fixture\.runner" -Encoding Ascii -Value '{"agentName":"test","agentId":7,"gitHubUrl":"https://github.com/example/test"}'
    Set-Content -LiteralPath "$fixture\bin\Runner.Listener.exe" -Encoding Ascii -Value 'unused'
    Set-Content -LiteralPath "$fixture\run.cmd" -Encoding Ascii -Value '@echo launch>>starts.txt','@exit /b 0'
    $state = & $manage Install $fixture
    $installedId = $state.InstallationId
    $def = $store.Task.Definition
    $actionDefinition = $def.Actions.Item(1)
    $key = ($actionDefinition.Arguments -split ' ')[-1]
    Assert-Case ($state.Installed -and $def.Settings.MultipleInstances -eq 2 -and
        $def.Settings.ExecutionTimeLimit -eq 'PT0S' -and $def.Triggers.Item(1).Repetition.Interval -eq 'PT1M' -and
        $actionDefinition.Arguments.Contains('"' + $fixture + '"')) 'interactive repeating task, IgnoreNew, quoted path'
    Assert-Rejected { & $manage Install $fixture } 'not be replaced'
    & $manage Start $fixture | Out-Null
    Assert-Case ($store.Task.Calls -eq 1) 'manual start goes through the same task'

    foreach ($exe in 'Runner.Listener.exe','Runner.Worker.exe','RunnerService.exe') {
        $store.Processes = @([pscustomobject]@{Name=$exe; ExecutablePath="$fixture\bin\$exe"})
        & $manage Watch $fixture $key
        Assert-Case (!(Test-Path "$fixture\starts.txt")) "skip $exe"
    }
    $store.Processes = @([pscustomobject]@{Name='Runner.Listener.exe'; ExecutablePath=$null})
    Assert-Rejected { & $manage Watch $fixture $key } 'Cannot identify'
    $store.Processes = @([pscustomobject]@{Name='Runner.Listener.exe'; ExecutablePath='D:\another\bin\Runner.Listener.exe'})
    Assert-Rejected { & $manage Watch $fixture 'invalid' } 'registration changed'
    $handle = [IO.File]::Open("$fixture\_diag\autostart.lock",'Open','ReadWrite','None')
    try {
        & $manage Watch $fixture $key
        Assert-Case (!(Test-Path -LiteralPath "$fixture\starts.txt")) 'skip when lock is already held'
    } finally { $handle.Dispose() }
    & $manage Watch $fixture $key
    $first = $LASTEXITCODE
    & $manage Watch $fixture $key
    Assert-Case ($first -eq 1 -and $LASTEXITCODE -eq 1 -and @(Get-Content "$fixture\starts.txt").Count -eq 2 -and
        @(Select-String -LiteralPath "$fixture\_diag\autostart.log" -SimpleMatch 'run.cmd exited').Count -eq 2) 'detect exit even with code zero and restart on next trigger'
    if ($CheckProcesses) { Test-ConcurrentWatch $actionDefinition }
    $def.Principal.UserId = 'S-1-5-18'
    Assert-Rejected { & $manage Remove $fixture -InstallationId $installedId } 'ownership or definition mismatch'
    $def.Principal.UserId = $account.User.Value
    $actionDefinition.WorkingDirectory = 'D:\another'
    Assert-Rejected { & $manage Remove $fixture -InstallationId $installedId } 'ownership or definition mismatch'
    $actionDefinition.WorkingDirectory = $fixture
    Assert-Rejected { & $manage Remove $fixture -InstallationId ([guid]::NewGuid()) } 'Installation ID'
    $original = $actionDefinition.Arguments
    $actionDefinition.Arguments = $original.Replace($key, ('0' * 64))
    Assert-Rejected { & $manage Remove $fixture -InstallationId $installedId } 'runner registration mismatch'
    $actionDefinition.Arguments = $original
    $state = & $manage Remove $fixture -InstallationId $installedId
    Assert-Case (!$state.Installed -and !$store.Task) 'remove only matching task'
} catch {
    Write-Host $_.ScriptStackTrace
    throw
} finally {
    $dir = Get-Item -LiteralPath $fixture
    if ($dir.FullName -eq $fixture -and $dir.Parent.FullName -eq [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -and
        (Get-Acl -LiteralPath $fixture).GetOwner([Security.Principal.SecurityIdentifier]).Value -eq $account.User.Value) {
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
    Write-Host "Fixture removed: $(!(Test-Path -LiteralPath $fixture))"
}
exit 0
