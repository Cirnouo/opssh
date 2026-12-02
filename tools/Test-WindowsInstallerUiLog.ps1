#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][string]$Log
)

$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Log
if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt 64MB) {
    throw 'Expected a completed full-UI Windows Installer log of at most 64 MiB.'
}
$contents = [IO.File]::ReadAllText($file.FullName)
if ($contents -match '(?im)^(?:DEBUG:\s*Error\s+(?:2803|2836|2866|2867|2868|2869)\b|Action [^\r\n]*:\s*(?:ErrorDlg|FilesInUse|MsiRMFilesInUse|FatalError|UserExit)\.\s*Dialog created|opssh\.wizard\.v1 (?:rollback|progress-view-(?:unavailable|error))\b)|\bReturn value 3\.') {
    throw 'The running-tray removal recorded a native dialog error, a file-in-use prompt, rollback or an unsuccessful action.'
}

# Compare the cached transaction's package identity with the actual Release
# artifact. ProductCode alone is shared by different builds of the same version.
$package = Get-Item -LiteralPath $Msi
$installer = New-Object -ComObject WindowsInstaller.Installer
try {
    $database = $installer.OpenDatabase($package.FullName, 0)
    try {
        $summary = $database.SummaryInformation(0)
        try { $packageCode = ([guid]$summary.Property(9)).ToString('B').ToUpperInvariant() }
        finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($summary) }
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }

foreach ($property in @('ProductName = opssh', 'REMOVE = ALL', 'UILevel = 5', "PackageCode = $packageCode")) {
    if ($contents -notmatch ('(?im)^Property\(S\): ' + [regex]::Escape($property) + '\r?$')) {
        throw 'The log is missing the matching package, removal operation or full user-interface level.'
    }
}
# The server can return success while a broken result dialog is still onscreen.
# Require the original interactive client to finish after its success dialog.
$steps = [ordered]@{
    confirmation = '(?m)^Action [^\r\n]*: OpsshRemoveDlg\. Dialog created\r?$'
    remove = '(?m)^opssh\.wizard\.v1 remove-(?:en|zh)\r?$'
    admitted = '(?m)^opssh\.wizard\.v1 begin\r?$'
    shutdown = '(?m)^opssh\.lifecycle\.v1 before-stop\r?$'
    liveTray = '(?m)^opssh\.lifecycle\.v1 closed-running-tray\r?$'
    filesFree = '(?m)^opssh\.lifecycle\.v1 stopped\r?$'
    integrationRemoval = '(?m)^opssh\.lifecycle\.v1 removed-integrations\r?$'
    finalizing = '(?m)^opssh\.wizard\.v1 end\r?$'
    completion = '(?m)^Action [^\r\n]*: ExitDialog\. Dialog created\r?$'
    clientFinished = '(?m)^MSI \(c\) [^\r\n]*MainEngineThread is returning 0\r?$'
}
$position = 0
foreach ($step in $steps.Keys) {
    $match = [regex]::new($steps[$step]).Match($contents, $position)
    if (!$match.Success) { throw "Missing or out-of-order running-tray uninstall evidence: $step." }
    $position = $match.Index + $match.Length
}
[pscustomobject]@{
    packageSha256 = (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash
    operation = 'full-ui-running-tray-removal'
    verified = $true
}
