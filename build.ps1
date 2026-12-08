param([switch]$Snapshots, [switch]$Run)
$ErrorActionPreference = 'Stop'
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$out = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $out | Out-Null

$refs = 'WPF\PresentationFramework.dll', 'WPF\PresentationCore.dll', 'WPF\WindowsBase.dll', 'System.Xaml.dll', 'System.Web.Extensions.dll', 'System.Security.dll' |
    ForEach-Object { "/r:$fw\$_" }

$src = @(Get-ChildItem "$PSScriptRoot\BWUI\*.cs") + @(Get-ChildItem "$PSScriptRoot\src\*.cs") | ForEach-Object { $_.FullName }
$exe = Join-Path $out 'TodayGmail.exe'

$version = (Get-Content "$PSScriptRoot\VERSION").Trim()
Set-Content "$out\AppInfo.g.cs" "namespace Bwui { public static class AppInfo { public const string Version = `"$version`"; } }" -Encoding utf8
$src += "$out\AppInfo.g.cs"

# Optional embedded OAuth client from oauth-client.json (git-ignored)
$clientId = ''
$clientSecret = ''
$clientFile = Join-Path $PSScriptRoot 'oauth-client.json'
if (Test-Path $clientFile) {
    $j = Get-Content -Raw -Encoding UTF8 $clientFile | ConvertFrom-Json
    $node = if ($j.installed) { $j.installed } else { $j }
    if ($node.client_id) { $clientId = $node.client_id }
    if ($node.client_secret) { $clientSecret = $node.client_secret }
}
$escId = $clientId.Replace('\', '\\').Replace('"', '\"')
$escSec = $clientSecret.Replace('\', '\\').Replace('"', '\"')
Set-Content "$out\OAuthConfig.g.cs" "namespace TodayGmail { static class OAuthConfig { public const string ClientId = `"$escId`"; public const string ClientSecret = `"$escSec`"; } }" -Encoding utf8
$src += "$out\OAuthConfig.g.cs"

Get-Process 'TodayGmail' -ErrorAction SilentlyContinue | Stop-Process -Force
& "$fw\csc.exe" /nologo /codepage:65001 /optimize+ /target:winexe "/win32manifest:$PSScriptRoot\BWUI\bwui.manifest" "/out:$exe" @refs @src
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
Write-Host "Built $exe"

if ($Snapshots) {
    $docs = Join-Path $PSScriptRoot 'docs'
    New-Item -ItemType Directory -Force $docs | Out-Null
    $jobs = @(
        @('preview-compact.png', 'light', 'compact'),
        @('preview-light.png', 'light'),
        @('preview-dark.png', 'dark'),
        @('preview-wide.png', 'light', 'wide'),
        @('preview-wide-dark.png', 'dark', 'wide'),
        @('empty-light.png', 'light', 'empty'),
        @('setup-light.png', 'light', 'setup')
    )
    foreach ($j in $jobs) {
        $a = @('--snapshot', (Join-Path $docs $j[0])) + $j[1..($j.Count - 1)]
        Start-Process $exe -ArgumentList $a -Wait
    }
    Start-Process $exe -ArgumentList '--contrast', (Join-Path $docs 'contrast.txt') -Wait
    Write-Host "Snapshots written to $docs"
}
if ($Run) { Start-Process $exe }
