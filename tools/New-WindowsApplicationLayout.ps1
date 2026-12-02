#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$LegalDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$release = Get-Item -LiteralPath $ReleaseDirectory
$legal = Get-Item -LiteralPath $LegalDirectory
$licenses = Get-Item -LiteralPath (Join-Path $legal.FullName 'licenses')
$target = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDirectory, $PWD.ProviderPath))
$parent = [IO.Path]::GetDirectoryName($target)
if (!$parent -or !(Test-Path -LiteralPath $parent -PathType Container) -or (Test-Path -LiteralPath $target)) {
    throw 'Choose an unused application layout directory under an existing parent.'
}
foreach ($root in @($release,$legal,$licenses)) {
    if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $target.StartsWith($root.FullName + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose ordinary input directories outside the application layout.'
    }
}

$inputFiles = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
function Add-InputFile([string]$RelativePath, [IO.FileInfo]$File) {
    if (($File.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $RelativePath -cnotmatch '\A[A-Za-z0-9_. -]+(?:/[A-Za-z0-9_. -]+)*\z' -or
        !$inputFiles.TryAdd($RelativePath,$File.FullName)) { throw 'Invalid or duplicate application file.' }
}

foreach ($root in @($release,$licenses)) {
    $isRelease = $root.FullName -eq $release.FullName
    foreach ($item in Get-ChildItem -LiteralPath $root.FullName -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Layout inputs contain a reparse point.' }
        if ($item.PSIsContainer -or ($isRelease -and $item.Extension -ieq '.pdb')) { continue }
        $path = [IO.Path]::GetRelativePath($root.FullName,$item.FullName).Replace('\','/')
        if (!$isRelease) { $path = "licenses/$path" }
        elseif ($path -ine 'opssh.exe') {
            if ($path -ieq 'opssh-portable.exe' -or $path.StartsWith('opssh-runtime/',[StringComparison]::OrdinalIgnoreCase)) {
                throw 'Use the flat output of the validated Release build.'
            }
            $path = "opssh-runtime/$path"
        }
        Add-InputFile $path $item
    }
}
foreach ($name in 'LICENSE','THIRD-PARTY-NOTICES.md') {
    Add-InputFile $name (Get-Item -LiteralPath (Join-Path $legal.FullName $name) -Force)
}
$requiredRuntime = 'opssh-tray.exe','opssh-tray.dll','opssh-tray.pri','opssh-core.exe','opssh-agent-helper.exe',
    'opssh-tray.deps.json','opssh-tray.runtimeconfig.json','Microsoft.UI.Xaml.dll','coreclr.dll','hostfxr.dll'
$required = @('opssh.exe','LICENSE','THIRD-PARTY-NOTICES.md','licenses/wix/wix-7.0.1-source.zip')
foreach ($name in $requiredRuntime) { $required += "opssh-runtime/$name" }
foreach ($path in $required) {
    if (!$inputFiles.ContainsKey($path) -or [IO.FileInfo]::new($inputFiles[$path]).Length -le 0) {
        throw "Missing application file $path."
    }
}

$work = Join-Path $parent ('.layout-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
try {
    foreach ($entry in $inputFiles.GetEnumerator()) {
        $file = Join-Path $work ($entry.Key.Replace('/','\'))
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
        [IO.File]::Copy($entry.Value,$file)
    }
    [IO.Directory]::Move($work,$target)
} finally {
    if ([IO.Directory]::Exists($work)) {
        $resolved = (Get-Item -LiteralPath $work -Force).FullName
        if ([IO.Path]::GetDirectoryName($resolved) -ne $parent -or $resolved -ne $work) {
            throw 'Unexpected temporary application directory.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
