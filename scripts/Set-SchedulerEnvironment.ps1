[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$GhPath = (Join-Path $env:ProgramFiles 'GitHub CLI\gh.exe'),
    [switch]$ProcessOnly
)

$ErrorActionPreference = 'Stop'

if ($GhPath -notmatch '^[A-Za-z]:[\\/]' -or
    [System.IO.Path]::GetFileName($GhPath) -ine 'gh.exe' -or
    -not (Test-Path -LiteralPath $GhPath -PathType Leaf)) {
    throw 'GitHub CLI が見つかりません。-GhPath で gh.exe の絶対パスを指定してください。'
}

$settings = [ordered]@{
    GAS_GH_PATH     = (Get-Item -LiteralPath $GhPath).FullName
    GAS_GITHUB_HOST = 'github.com'
}
$scopes = if ($ProcessOnly) { 'Process' } else { 'User', 'Process' }
$target = if ($ProcessOnly) { '現在の PowerShell' } else { '現在の Windows ユーザーと PowerShell' }

if (-not $PSCmdlet.ShouldProcess($target, "GAS_GH_PATH=$($settings.GAS_GH_PATH), GAS_GITHUB_HOST=github.com")) {
    return
}

foreach ($scope in $scopes) {
    foreach ($entry in $settings.GetEnumerator()) {
        if ([Environment]::GetEnvironmentVariable($entry.Key, $scope) -cne $entry.Value) {
            [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, $scope)
            if ([Environment]::GetEnvironmentVariable($entry.Key, $scope) -cne $entry.Value) {
                throw "$scope の $($entry.Key) を設定できませんでした。"
            }
        }
    }
}

Write-Output "$target に GitHub Actions Scheduler の接続設定を適用しました。"
Write-Output '起動中の Scheduler を閉じ、この PowerShell から再起動してください。'
