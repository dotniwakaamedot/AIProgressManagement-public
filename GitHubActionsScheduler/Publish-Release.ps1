[CmdletBinding()]
param(
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$destination = Join-Path $PSScriptRoot 'bin'
$stage = Join-Path $PSScriptRoot 'obj\Release\SchedulerPublish'
$files = @(
    'Scheduler.Core.dll', 'YamlDotNet.dll',
    'Scheduler.Dispatcher.exe', 'Scheduler.Dispatcher.dll',
    'Scheduler.Dispatcher.deps.json', 'Scheduler.Dispatcher.runtimeconfig.json',
    'Scheduler.GUI.exe', 'Scheduler.GUI.dll',
    'Scheduler.GUI.deps.json', 'Scheduler.GUI.runtimeconfig.json'
)

if (-not (Test-Path -LiteralPath (Join-Path $destination 'YamlDotNet.LICENSE.txt') -PathType Leaf)) {
    throw 'Missing bin\YamlDotNet.LICENSE.txt. Restore the tracked license before publishing.'
}

# Build both executables before touching the copy used by Windows Task Scheduler.
$options = @('-c', 'Release', '--self-contained', 'false', '-o', $stage,
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:ContinuousIntegrationBuild=true')
if ($NoRestore) { $options += '--no-restore' }
foreach ($project in 'Scheduler.Dispatcher', 'Scheduler.GUI') {
    $projectFile = Join-Path $PSScriptRoot "src\$project\$project.csproj"
    dotnet publish $projectFile @options
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish $project." }
}

# Refuse to deploy an incomplete package or overwrite a running executable.
$published = Get-ChildItem -LiteralPath $stage -Force
if (Compare-Object -ReferenceObject $files -DifferenceObject $published.Name -CaseSensitive) {
    throw 'Unexpected publish output. Check the file list and .gitignore before updating bin.'
}
foreach ($file in $files) {
    $target = Join-Path $destination $file
    if (Test-Path -LiteralPath $target) {
        $handle = [IO.File]::Open($target, 'Open', 'ReadWrite', 'None')
        $handle.Dispose()
    }
}
foreach ($file in $files) {
    Copy-Item -LiteralPath (Join-Path $stage $file) -Destination (Join-Path $destination $file) -ErrorAction Stop
}
Write-Output "Published Scheduler to $destination"
