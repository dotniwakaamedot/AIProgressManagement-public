[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$TargetPath,
    [switch]$SingleIssue,
    [switch]$AsManifest
)

$ErrorActionPreference = 'Stop'

$target = Get-Item -LiteralPath $TargetPath -Force
if ($target -isnot [System.IO.DirectoryInfo] -or
    -not (Test-Path -LiteralPath (Join-Path $target.FullName '.git'))) {
    throw 'TargetPath must point to the root of a local Git checkout.'
}

$sourceDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) '.github/workflows'
$processName = 'process-codex-issue.yml'
$reusableName = 'reusable-codex-issues.yml'
$caller = @'
name: Codex issue worker
run-name: ${{ inputs.mode == 'targeted' && format('codex-targeted {0} {1}', inputs.issue_number, inputs.request_id) || 'Codex issue worker' }}

on:
  workflow_dispatch:
    inputs:
      mode:
        description: auto or targeted
        type: string
        default: auto
      issue_number:
        description: Issue number (targeted only)
        type: string
      request_id:
        description: New lowercase UUID v4 (targeted only)
        type: string

permissions: {}

jobs:
  worker:
    uses: ./.github/workflows/reusable-codex-issues.yml
    permissions:
      actions: read
      contents: write
      issues: write
      pull-requests: write
    with:
      mode: ${{ github.event_name == 'schedule' && 'auto' || inputs.mode }}
      issue_number: ${{ inputs.issue_number }}
      request_id: ${{ inputs.request_id }}
'@

$githubDirectory = Join-Path $target.FullName '.github'
$workflowDirectory = Join-Path $githubDirectory 'workflows'
foreach ($directory in @($githubDirectory, $workflowDirectory)) {
    $existing = Get-Item -LiteralPath $directory -Force -ErrorAction SilentlyContinue
    if ($null -ne $existing -and
        ($existing -isnot [System.IO.DirectoryInfo] -or
         ($existing.Attributes -band [System.IO.FileAttributes]::ReparsePoint))) {
        throw "Expected a regular directory at '$directory'."
    }
}

# Install dependencies first so each caller has a local definition.
$workflows = [ordered]@{
    $processName = [System.IO.File]::ReadAllText((Join-Path $sourceDirectory $processName))
    $reusableName = [System.IO.File]::ReadAllText((Join-Path $sourceDirectory $reusableName))
    'codex-issues.yml' = $caller + "`n"
}

if ($SingleIssue) {
    $workflows['codex-issues.yml'] += "      max_issues: 1`n"
}
if ($AsManifest) {
    foreach ($name in @($workflows.Keys)) {
        $workflows[$name] = $workflows[$name].Replace("`r`n", "`n")
    }
    return $workflows
}

$missing = foreach ($name in $workflows.Keys) {
    $destination = Join-Path $workflowDirectory $name
    $existing = Get-Item -LiteralPath $destination -Force -ErrorAction SilentlyContinue
    if ($null -eq $existing) {
        $name
        continue
    }

    if ($existing -isnot [System.IO.FileInfo] -or
        ($existing.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
        ([System.IO.File]::ReadAllText($destination).Replace("`r`n", "`n") -cne
         $workflows[$name].Replace("`r`n", "`n"))) {
        throw "A different item already exists at '$destination'. Review it before installing."
    }
}

if (-not $missing) {
    Write-Output "Codex issue workflows are already installed in '$workflowDirectory'."
    return
}

if ($PSCmdlet.ShouldProcess($workflowDirectory, "Install $($missing -join ', ')")) {
    [System.IO.Directory]::CreateDirectory($workflowDirectory) | Out-Null
    foreach ($name in $missing) {
        $destination = Join-Path $workflowDirectory $name
        $temporary = Join-Path $workflowDirectory ([System.IO.Path]::GetRandomFileName())
        try {
            [System.IO.File]::WriteAllText($temporary, $workflows[$name])
            # Moving within the same directory publishes a complete file and refuses to overwrite.
            [System.IO.File]::Move($temporary, $destination)
        }
        finally {
            [System.IO.File]::Delete($temporary)
        }
        Write-Output "Installed '$destination'."
    }
}
