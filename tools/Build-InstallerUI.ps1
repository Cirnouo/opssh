#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WixPath,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$WixSourceArchive,
    [string]$PackageCache = $env:NUGET_PACKAGES
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repo 'installer'
$managed = Join-Path $source 'Wizard'
$out = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$WixPath = (Get-Item -LiteralPath $WixPath).FullName
if (!$PackageCache) { $PackageCache = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$dotnet = if ($env:DOTNET_ROOT -and (Test-Path -LiteralPath (Join-Path $env:DOTNET_ROOT 'dotnet.exe'))) {
    Join-Path $env:DOTNET_ROOT 'dotnet.exe'
} else { Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1 -ExpandProperty Source }
Push-Location -LiteralPath $repo
try { $sdkVersion = & $dotnet --version | Select-Object -Last 1 }
finally { Pop-Location }
if ($LASTEXITCODE -ne 0 -or $sdkVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') { throw 'The repository .NET SDK is unavailable.' }
$roslyn = (Get-Item -LiteralPath (Join-Path (Split-Path -Parent $dotnet) "sdk/$sdkVersion/Roslyn/bincore/csc.dll")).FullName
# Use the pinned SDK's C# parser while targeting the CLR and assemblies loaded by SfxCA.
$compilerArguments = @($roslyn,'/noconfig','/nostdlib+','/deterministic+','/utf8output',"/lib:$framework")
foreach ($name in 'mscorlib','System','System.Core','System.Xml','System.Xml.Linq','Microsoft.CSharp') {
    $compilerArguments += "/reference:$framework\$name.dll"
}
$pin = (Get-Content -Raw -LiteralPath (Join-Path $repo 'third_party/licenses/manifest.json') | ConvertFrom-Json).wix
if ((Get-Item -LiteralPath $WixSourceArchive).Length -ne $pin.sourceSize -or (Get-FileHash -LiteralPath $WixSourceArchive).Hash -ine $pin.sourceSha256) {
    throw 'WiX corresponding source has a different SHA-256 from the packaging manifest.'
}
$zip = [IO.Compression.ZipFile]::OpenRead($WixSourceArchive)
try {
    foreach ($name in 'bannrbmp.bmp','dlgbmp.bmp','up.ico','new.ico','info.ico') {
        $entries = @($zip.Entries | Where-Object { $_.FullName -like "*/src/ext/UI/wixlib/*/$name" })
        if ($entries.Count -ne 1) { throw "Could not locate the pinned WixUI artwork $name." }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0], (Join-Path $out $name), $true)
    }
} finally { $zip.Dispose() }

# Restore only these pinned build tools; ordinary builds reuse NuGet's local archives.
$digests = [ordered]@{
    'wixtoolset.dtf.customaction' = 'F08C3F65F823597D0BE8D8B12BFCE4F7154D0229673F9E54F6BC184361969313'
    'wixtoolset.dtf.windowsinstaller' = 'CA8B3087C834860DFA60FDE39F0A41830C92EC34411A0BD535E070EF5C563FA8'
}
foreach ($id in $digests.Keys) {
    $file = "$id.$($pin.version).nupkg"
    $archive = Join-Path $PackageCache "$id/$($pin.version)/$file"
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        $archive = Join-Path $out $file
        Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$id/$($pin.version)/$file" -OutFile $archive
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -cne $digests[$id]) { throw "SHA-256 mismatch for $file." }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, (Join-Path $out $id), $true)
}
$caTools = Join-Path $out 'wixtoolset.dtf.customaction/tools'
$dtf = Join-Path $out 'wixtoolset.dtf.windowsinstaller/lib/net20/WixToolset.Dtf.WindowsInstaller.dll'
$stub = Join-Path $caTools 'x64/SfxCA.dll'
$make = Join-Path $caTools 'WixToolset.Dtf.MakeSfxCA.exe'
function Invoke-BuildTool([string]$Path, [string[]]$Arguments) {
    & $Path @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($Path)) exited with $LASTEXITCODE." }
}
# Apache-2.0 is presented in its original language and can be printed from ScrollableText.
$license = [IO.File]::ReadAllText((Join-Path $repo 'LICENSE'))
if ($license -match '[^\u0009\u000A\u000D\u0020-\u007E]') { throw 'License RTF needs Unicode escaping.' }
$rtf = '{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\fs17 ' +
    $license.Replace('\','\\').Replace('{','\{').Replace('}','\}').ReplaceLineEndings("\par " + [Environment]::NewLine) + '}'
[IO.File]::WriteAllText((Join-Path $out 'License.rtf'), $rtf, [Text.Encoding]::ASCII)
$common = @('/nologo','/optimize+','/warnaserror+',"/resource:$managed\Strings.tsv,opssh.wizard.strings")
$sharedSources = @("$managed\WizardText.cs","$managed\WizardState.cs")
& (Join-Path $PSScriptRoot 'Build-InstallerLifecycle.ps1') -OutputDirectory $out -CompilerPath $dotnet -CompilerArguments $compilerArguments -DtfAssembly $dtf -SfxPackager $make -SfxStub $stub
Invoke-BuildTool $dotnet ($compilerArguments + $common + @('/target:library',"/out:$out\Actions.dll","/r:$dtf") + $sharedSources + @("$managed\Actions.cs","$managed\Destination.cs"))
$consentSources = @("$source\Lifecycle\ConsentClient.cs","$source\Lifecycle\ConsentHandoff.cs","$source\Lifecycle\MaintenanceImage.cs")
$consentSources += @("$source\Lifecycle\InstalledProduct.cs","$source\Common\InstalledProcesses.cs","$source\Common\TrayShutdown.cs")
Invoke-BuildTool $dotnet ($compilerArguments + $common + @('/target:library',"/out:$out\Embedded.dll","/r:$dtf","/resource:$out\maintenance.sha256,opssh.maintenance.sha256") +
    $sharedSources + $consentSources + "$managed\EmbeddedUI.cs")
Invoke-BuildTool $dotnet ($compilerArguments + $common + @('/target:exe','/platform:x64',"/out:$out\ProgressView.exe",'/r:System.Windows.Forms.dll') + $sharedSources + "$managed\ProgressView.cs")
foreach ($entry in @(@('WizardCA.dll','Actions.dll','CustomAction.config'),@('WizardUI.dll','Embedded.dll','EmbeddedUI.config'))) {
    Invoke-BuildTool $make @("$out\$($entry[0])",$stub,"$out\$($entry[1])",$dtf,"$managed\$($entry[2])")
}
Invoke-BuildTool $WixPath @('build','-acceptEula','wix7','-arch','x64','-culture','en-US','-pdbtype','none',
    '-d',"InstallerUI=$out",'-intermediateFolder',"$out\view-obj",'-o',"$out\ViewData.msi","$source\ViewData.wxs")
