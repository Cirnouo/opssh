[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$WixSourceArchive
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -Raw -LiteralPath (Join-Path $root 'third_party/licenses/manifest.json') | ConvertFrom-Json
$wix = $manifest.wix
if ($wix.version -cne '7.0.1' -or
    $wix.source -cne 'https://github.com/wixtoolset/wix/archive/642f1a0f7c857ffa4fc9fa3f9d1433aab895dd29.zip' -or
    $wix.sourceSize -le 0 -or $wix.sourceSize -gt 20MB -or $wix.sourceSha256 -cnotmatch '\A[0-9a-f]{64}\z') {
    throw 'The corresponding WiX source pin is invalid.'
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory, $PWD.ProviderPath)
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a fresh legal payload directory.' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $OutputDirectory
Copy-Item -LiteralPath (Join-Path $root 'third_party/licenses') -Destination (Join-Path $OutputDirectory 'licenses') -Recurse
$adapted = Join-Path $OutputDirectory 'licenses/wix/opssh'
foreach ($name in 'Banner.wxi','Side.wxi','Fonts.wxi','CancelDlg.wxi','FileDialogs.wxi','WizardDialogs.wxi','ResultDialogs.wxi','ViewData.wxs','Wizard/Strings.tsv') {
    $source = Join-Path $root "installer/$name"
    $destination = Join-Path $adapted $name
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
    [IO.File]::Copy($source, $destination)
    if ((Get-FileHash -LiteralPath $source).Hash -cne (Get-FileHash -LiteralPath $destination).Hash) {
        throw 'The derived WixUI source differs from the packaged source.'
    }
}
$notices = [IO.File]::ReadAllText((Join-Path $root 'THIRD-PARTY-NOTICES.md'))
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'THIRD-PARTY-NOTICES.md'),
    $notices.Replace('](third_party/licenses/', '](licenses/'))
$archive = Join-Path $OutputDirectory 'licenses/wix/wix-7.0.1-source.zip'
if ($WixSourceArchive) {
    Copy-Item -LiteralPath $WixSourceArchive -Destination $archive
} else {
    & curl.exe --fail --silent --show-error --location --max-redirs 2 --max-time 90 --proto '=https' --proto-redir '=https' `
        --max-filesize $wix.sourceSize --output $archive $wix.source
    if ($LASTEXITCODE -ne 0) { throw 'Could not download the pinned corresponding WiX source.' }
}
if ((Get-Item -LiteralPath $archive).Length -ne $wix.sourceSize -or
    (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $wix.sourceSha256) {
    throw 'The corresponding WiX source differs from the pinned size or SHA-256.'
}
Write-Host 'Staged license notices and the pinned corresponding WiX source.'
