#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$WixPath,
    [Parameter(Mandatory)][string]$LegalDirectory,
    [string]$PortableDirectory
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$wixVersion = '7.0.1'
$wixNamespace = 'http://wixtoolset.org/schemas/v4/wxs'
$identityNamespace = [Guid]'e586ad48-dbb2-4a41-9e09-39d7cd6c2a82'
$msiUpgradeCode = '{51789FE4-B851-4225-8E02-B09E6E2C4696}'

if ($Version -cnotmatch '\A(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})\z' -or
    [int]$Matches[1] -gt 255 -or [int]$Matches[2] -gt 255 -or [int]$Matches[3] -gt 65534) {
    throw 'Use a canonical major.minor.patch version in the range 0.0.0 through 255.255.65534.'
}
$ReleaseDirectory = (Get-Item -LiteralPath $ReleaseDirectory).FullName
$LegalDirectory = (Get-Item -LiteralPath $LegalDirectory).FullName
$WixPath = (Get-Item -LiteralPath $WixPath).FullName
$OutputDirectory = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDirectory, $PWD.ProviderPath))
$outputParent = [IO.Path]::GetDirectoryName($OutputDirectory)
if (!$outputParent -or !(Test-Path -LiteralPath $outputParent -PathType Container) -or
    (Test-Path -LiteralPath $OutputDirectory)) {
    throw 'Choose a new output directory under an existing parent directory.'
}
if ($OutputDirectory.StartsWith($ReleaseDirectory + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose an output directory outside the Release directory.'
}

function Get-Identity([string]$Name) {
    # UUIDv5 uses the namespace and result in network byte order.
    $inputBytes = $identityNamespace.ToByteArray($true) + [Text.Encoding]::UTF8.GetBytes($Name)
    $bytes = [byte[]]([Security.Cryptography.SHA1]::HashData([byte[]]$inputBytes)[0..15])
    $bytes[6] = ($bytes[6] -band 0x0f) -bor 0x50
    $bytes[8] = ($bytes[8] -band 0x3f) -bor 0x80
    [Guid]::new($bytes, $true)
}

function Add-WixElement([System.Xml.XmlNode]$Parent, [string]$Name, [hashtable]$Attributes) {
    $doc = $Parent.OwnerDocument
    if ($Parent -is [System.Xml.XmlDocument]) { $doc = $Parent }
    $element = $doc.CreateElement($Name, $wixNamespace)
    foreach ($key in $Attributes.Keys) { $element.SetAttribute($key, $Attributes[$key]) }
    [void]$Parent.AppendChild($element)
    $element
}

function Add-Component([string]$Id, [string]$Identity, [string]$Directory) {
    $component = Add-WixElement $group 'Component' @{
        Id = $Id
        Guid = (Get-Identity $Identity).ToString('B')
        Directory = $Directory
        Bitness = 'always64'
    }
    $null = Add-WixElement $component 'RegistryValue' @{
        Root = 'HKMU'
        Key = 'Software\opssh\Installer\Components'
        Name = $Id
        Type = 'integer'
        Value = '1'
        KeyPath = 'yes'
    }
    $component
}

function Invoke-Wix([string[]]$Arguments) {
    & $WixPath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "WiX $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

$wixSource = 'licenses/wix/wix-7.0.1-source.zip'
if ($PortableDirectory) {
    $PortableDirectory = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($PortableDirectory,$PWD.ProviderPath))
    $portableParent = [IO.Path]::GetDirectoryName($PortableDirectory)
    if (!$portableParent -or !(Test-Path -LiteralPath $portableParent -PathType Container) -or
        (Test-Path -LiteralPath $PortableDirectory) -or $PortableDirectory -ieq $OutputDirectory -or
        $PortableDirectory.StartsWith($ReleaseDirectory + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a new portable directory separate from the package output and the Release inputs.'
    }
}

$actualWixVersion = Invoke-Wix @('--version')
if ($actualWixVersion -notmatch ('\A' + [regex]::Escape($wixVersion) + '(?:\+[^ ]+)?\z')) {
    throw "The Windows MSI requires WiX $wixVersion."
}

$stem = "opssh-$Version-windows-x64"
# Keep WiX source paths short while staging the final move on the output volume.
$work = Join-Path $outputParent ('.opssh-' + [IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $work | Out-Null
$payload = if ($PortableDirectory) { Join-Path $portableParent ('.opssh-app-' + [Guid]::NewGuid().ToString('N')) } else { Join-Path $work 'payload' }
$packages = Join-Path $work 'packages'
try {
    & (Join-Path $PSScriptRoot 'New-WindowsApplicationLayout.ps1') -ReleaseDirectory $ReleaseDirectory -LegalDirectory $LegalDirectory -OutputDirectory $payload
    New-Item -ItemType Directory -Path $packages | Out-Null
    $sourceFiles = @{}
    foreach ($item in Get-ChildItem -LiteralPath $payload -Recurse -File -Force) {
        $relative = [IO.Path]::GetRelativePath($payload,$item.FullName).Replace('\','/')
        $sourceFiles.Add($relative,$item.FullName)
    }
    $document = [xml]::new()
    $wix = Add-WixElement $document 'Wix' @{}
    $fragment = Add-WixElement $wix 'Fragment' @{}
    $directoryRef = Add-WixElement $fragment 'DirectoryRef' @{ Id = 'OPSSHINSTALLDIR' }
    $group = Add-WixElement $fragment 'ComponentGroup' @{ Id = 'Payload' }
    $directories = [Collections.Generic.Dictionary[string,System.Xml.XmlElement]]::new([StringComparer]::OrdinalIgnoreCase)
    $directories.Add('', $directoryRef)

    $rootComponent = Add-Component 'InstallDirectory' 'directory/' 'OPSSHINSTALLDIR'
    $null = Add-WixElement $rootComponent 'CreateFolder' @{}
    $null = Add-WixElement $rootComponent 'RemoveFolder' @{ Id = 'RemoveInstallDirectory'; On = 'uninstall' }

    $paths = [string[]]@($sourceFiles.Keys)
    [Array]::Sort($paths, [StringComparer]::OrdinalIgnoreCase)
    $files = foreach ($relativePath in $paths) {
        $parts = $relativePath.Split('/')
        $directoryPath = ''
        $directory = $directoryRef
        for ($i = 0; $i -lt $parts.Length - 1; $i++) {
            $part = $parts[$i]
            $nextPath = ($directoryPath + '/' + $part).TrimStart('/')
            if (!$directories.ContainsKey($nextPath)) {
                $identity = 'directory/' + $nextPath.ToLowerInvariant()
                $suffix = (Get-Identity $identity).ToString('N')
                $id = "Dir_$suffix"
                $child = Add-WixElement $directory 'Directory' @{ Id = $id; Name = $part }
                $directories.Add($nextPath, $child)
                $folder = Add-Component "Folder_$suffix" $identity $id
                $null = Add-WixElement $folder 'CreateFolder' @{}
                $null = Add-WixElement $folder 'RemoveFolder' @{ Id = "Remove_$suffix"; On = 'uninstall' }
            }
            $directory = $directories[$nextPath]
            $directoryPath = $nextPath
        }

        $path = $sourceFiles[$relativePath]
        $identity = 'file/' + $relativePath.ToLowerInvariant()
        $suffix = (Get-Identity $identity).ToString('N')
        $component = Add-Component "FileComponent_$suffix" $identity $directory.GetAttribute('Id')
        $null = Add-WixElement $component 'File' @{
            Id = "File_$suffix"
            Name = $parts[-1]
            Source = '!(bindpath.payload)\' + $relativePath.Replace('/', '\')
        }
        [ordered]@{
            path = $relativePath
            size = [IO.FileInfo]::new($path).Length
            sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }

    $trayVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload 'opssh-runtime/opssh-tray.dll')).Version
    if ($trayVersion -ne [version]"$Version.0") { throw 'The Release tray assembly version differs from the package version.' }
    $payloadSource = Join-Path $work 'Payload.wxs'
    $document.Save($payloadSource)

    $msi = Join-Path $packages "$stem.msi"
    $uiBuild = Join-Path $work 'ui'
    & (Join-Path $PSScriptRoot 'Build-InstallerUI.ps1') -WixPath $WixPath -OutputDirectory $uiBuild -WixSourceArchive $sourceFiles[$wixSource]
    $wixBuild = @('build', '-acceptEula', 'wix7', '-arch', 'x64', '-pdbtype', 'none',
        '-culture','en-US','-d', "Version=$Version", '-d', "MsiUpgradeCode=$msiUpgradeCode", '-d',"InstallerUI=$uiBuild")
    Push-Location -LiteralPath $repo
    try {
        Invoke-Wix ($wixBuild + @(
            (Join-Path $repo 'installer/Package.wxs'), $payloadSource,
            '-b', "payload=$payload", '-d', ('ProductCode=' + (Get-Identity "product/$Version").ToString('B')),
            '-d', ('LauncherFileId=File_' + (Get-Identity 'file/opssh.exe').ToString('N')),
            '-d', ('TrayFileId=File_' + (Get-Identity 'file/opssh-runtime/opssh-tray.exe').ToString('N')),
            '-intermediateFolder', (Join-Path $work 'msi-obj'), '-o', $msi
        ))
    } finally {
        Pop-Location
    }
    $manifest = [ordered]@{ version = $Version; architecture = 'x64'; files = @($files) }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $packages 'payload-manifest.json') -Encoding utf8
    [IO.Directory]::Move($packages, $OutputDirectory)
    if ($PortableDirectory) { [IO.Directory]::Move($payload,$PortableDirectory) }
    Write-Host 'Built the Windows x64 MSI.'
} finally {
    # This path was created above under the explicit output parent.
    if ([IO.Path]::GetDirectoryName($work) -cne $outputParent) { throw 'Unexpected packaging work directory.' }
    Remove-Item -LiteralPath $work -Recurse -Force
    if ($PortableDirectory -and [IO.Directory]::Exists($payload)) {
        $owned = (Get-Item -LiteralPath $payload -Force).FullName
        if ([IO.Path]::GetDirectoryName($owned) -ne $portableParent -or $owned -ne $payload -or
            [IO.Path]::GetFileName($owned) -notmatch '^\.opssh-app-[0-9a-f]{32}$') { throw 'Unexpected portable staging directory.' }
        Remove-Item -LiteralPath $owned -Recurse -Force
    }
}
