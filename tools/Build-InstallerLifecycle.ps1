#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$CompilerPath,
    [Parameter(Mandatory)][string[]]$CompilerArguments,
    [Parameter(Mandatory)][string]$DtfAssembly,
    [Parameter(Mandatory)][string]$SfxPackager,
    [Parameter(Mandatory)][string]$SfxStub
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$out = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$source = Join-Path $repo 'installer/Lifecycle'
$maintenance = Join-Path $out 'opssh-install-maintenance.exe'
$go = Get-Command go -CommandType Application -ErrorAction Stop | Select-Object -First 1 -ExpandProperty Source
Push-Location -LiteralPath $repo
$savedTarget = @($env:GOOS, $env:GOARCH, $env:CGO_ENABLED)
try {
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    $env:CGO_ENABLED = '0'
    & $go build -trimpath -buildvcs=false -ldflags '-s -w -H=windowsgui' -o $maintenance ./cmd/opssh-install-maintenance
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the MSI maintenance program.' }
} finally {
    $env:GOOS, $env:GOARCH, $env:CGO_ENABLED = $savedTarget
    Pop-Location
}
$digest = [Convert]::FromHexString((Get-FileHash -LiteralPath $maintenance).Hash)
[IO.File]::WriteAllBytes((Join-Path $out 'maintenance.sha256'), $digest)
$arguments = @('/nologo','/optimize+','/warnaserror+','/target:library',"/out:$out\LifecycleActions.dll",
    "/r:$DtfAssembly",'/r:System.Xml.Linq.dll','/r:Microsoft.CSharp.dll',
    "/resource:$out\maintenance.sha256,opssh.maintenance.sha256")
$arguments += @(Get-ChildItem -LiteralPath (Join-Path $repo 'installer/Common') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName)
$arguments += @(Get-ChildItem -LiteralPath $source -Filter '*.cs' -File |
    Where-Object Name -ne 'ConsentClient.cs' | Sort-Object Name | ForEach-Object FullName)
& $CompilerPath @CompilerArguments @arguments
if ($LASTEXITCODE -ne 0) { throw 'Could not compile the installer lifecycle actions.' }
& $SfxPackager "$out\LifecycleCA.dll" $SfxStub "$out\LifecycleActions.dll" $DtfAssembly $maintenance (Join-Path $repo 'installer/Wizard/CustomAction.config')
if ($LASTEXITCODE -ne 0) { throw 'Could not package the trusted lifecycle resources.' }
