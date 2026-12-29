param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateSet('Release', 'Test', 'Preview')][string]$Target = 'Release'
)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$manifest = Join-Path $PSScriptRoot 'src\Route.manifest'
$icon = Join-Path $PSScriptRoot 'docs\paper-wing.ico'
$scene = Join-Path $PSScriptRoot 'docs\paper-wing-scene.png'
$tlds = Join-Path $PSScriptRoot 'docs\public-tlds.txt'
$core = @('Aero', 'ConnectRelay', 'ConnectionRequest', 'Diagnostics', 'ExitMonitor', 'FrontProxy', 'Journal',
    'MainForm', 'Program', 'ProxyImport', 'ReadingTunnel', 'Route', 'RoutePolicy', 'RouteState', 'WebDiagnostics', 'WebDiagnosisWindow', 'Windows')
$sources = @($core | ForEach-Object { Join-Path $PSScriptRoot "src\$_.cs" })
$options = @()
$name = 'AntigravityRoute.exe'
switch ($Target) {
    'Test' {
        $name = 'AntigravityRoute.Tests.exe'
        $options += '/define:ROUTE_TEST', '/reference:System.Management.dll'
        $tests = @('BrowserTests', 'FixtureClock', 'FollowupTests', 'FrontTests', 'HandshakeTests', 'LineageTests', 'LoopbackTest', 'PauseTests',
            'PrivacyTests', 'ProductionTests', 'ReadingTests', 'RegressionTests', 'SelfTest', 'SteadyTests', 'WebDiagnosticsTests')
        $sources += @($tests | ForEach-Object { Join-Path $PSScriptRoot "tests\$_.cs" })
    }
    'Preview' {
        $name = 'AntigravityRoute.Preview.exe'
        $options += '/define:ROUTE_PREVIEW'
        $sources += @((Join-Path $PSScriptRoot 'tests\FixtureClock.cs'), (Join-Path $PSScriptRoot 'tests\RoutePreview.cs'))
    }
}
$dist = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[IO.Directory]::CreateDirectory($dist) | Out-Null
$output = Join-Path $dist $name
if (Test-Path -LiteralPath $output) { throw 'Specify a fresh output directory or target.' }
& $compiler /nologo /target:winexe /platform:x64 /langversion:5 /codepage:65001 /optimize+ "/win32manifest:$manifest" "/win32icon:$icon" "/resource:$icon,Route.Aero.Icon" "/resource:$scene,Route.Aero.Scene" "/resource:$tlds,Route.PublicTlds" "/out:$output" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Security.dll @options @sources
$code = $LASTEXITCODE
if ($code -ne 0 -or !(Test-Path -LiteralPath $output -PathType Leaf)) { throw "Build failed ($code)" }
Get-Item -LiteralPath $output | Select-Object -ExpandProperty Name
