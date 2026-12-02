#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$VerificationDirectory,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$WixPath,
    [Parameter(Mandatory)][string]$LegalDirectory
)

$ErrorActionPreference = 'Stop'
$PackageDirectory = (Get-Item -LiteralPath $PackageDirectory).FullName
$ReleaseDirectory = (Get-Item -LiteralPath $ReleaseDirectory).FullName
$VerificationDirectory = [IO.Path]::GetFullPath($VerificationDirectory, $PWD.ProviderPath)
if (Test-Path -LiteralPath $VerificationDirectory) { throw 'Choose a new package verification directory.' }
if ($Version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z') { throw 'Use the canonical package version.' }
$stem = "opssh-$Version-windows-x64"
$msi = Join-Path $PackageDirectory "$stem.msi"
$expectedArtifacts = @("$stem.msi", 'payload-manifest.json')
if (Compare-Object $expectedArtifacts @(Get-ChildItem -LiteralPath $PackageDirectory -Force -Name) -CaseSensitive) {
    throw 'Expected only the Windows x64 MSI and its payload manifest.'
}
$manifest = Get-Content -Raw -LiteralPath (Join-Path $PackageDirectory 'payload-manifest.json') | ConvertFrom-Json
if ($manifest.version -cne $Version -or $manifest.architecture -cne 'x64') { throw 'Payload manifest identity mismatch.' }

function Assert-File([string]$Path, $Expected) {
    $item = Get-Item -LiteralPath $Path
    if ($item.PSIsContainer -or $item.Length -ne $Expected.size -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Expected.sha256) {
        throw "Payload bytes differ for $($Expected.path)."
    }
}

function Invoke-Wix([string[]]$Arguments) {
    & $WixPath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "WiX $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Get-MsiRows([string]$Table, [int]$Fields) {
    $query = 'SELECT * FROM ' + [char]96 + $Table + [char]96
    $view = $database.OpenView($query)
    try {
        $null = $view.Execute()
        while ($record = $view.Fetch()) {
            try {
                $values = for ($i = 1; $i -le $Fields; $i++) { $record.StringData($i) }
                [PSCustomObject]@{ Values = @($values) }
            } finally {
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record)
            }
        }
    } finally {
        $null = $view.Close()
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

function Assert-Manifest($Entries, [hashtable]$Expected) {
    $entriesByPath = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($entry in $Entries) {
        if (!$entriesByPath.TryAdd($entry.path, $entry)) { throw 'Duplicate MSI manifest path.' }
    }
    if ($Expected.Count -ne $entriesByPath.Count) { throw 'MSI manifest file count differs from the curated Release.' }
    foreach ($path in $Expected.Keys) {
        if (!$entriesByPath.ContainsKey($path)) { throw "Missing curated MSI file $path." }
        Assert-File $Expected[$path] $entriesByPath[$path]
    }
    return ,$entriesByPath
}

$expected = @{}
foreach ($file in Get-ChildItem -LiteralPath $ReleaseDirectory -Recurse -Force -File) {
    if ($file.Name -ieq 'opssh-portable.exe') { throw 'Use a fresh Release directory without the retired launcher.' }
    if ($file.Extension -ieq '.pdb') { continue }
    $name = [IO.Path]::GetRelativePath($ReleaseDirectory, $file.FullName).Replace('\', '/')
    if ($name -cne 'opssh.exe') { $name = "opssh-runtime/$name" }
    $expected.Add($name, $file.FullName)
}
foreach ($name in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
    $expected.Add($name, (Join-Path $LegalDirectory $name))
}
$licenses = (Get-Item -LiteralPath (Join-Path $LegalDirectory 'licenses')).FullName
foreach ($file in Get-ChildItem -LiteralPath $licenses -Recurse -Force -File) {
    $path = [IO.Path]::GetRelativePath($licenses, $file.FullName).Replace('\', '/')
    $expected.Add("licenses/$path", $file.FullName)
}
$files = Assert-Manifest $manifest.files $expected
if (!$files.ContainsKey('licenses/wix/wix-7.0.1-source.zip')) { throw 'The MSI must include WiX corresponding source.' }
if ((Get-AuthenticodeSignature -LiteralPath $msi).Status -ne 'NotSigned') { throw 'Expected an unsigned Windows MSI.' }

$msiFiles = Join-Path $VerificationDirectory 'msi'
$wixWork = Join-Path $VerificationDirectory 'wix'
New-Item -ItemType Directory -Path $VerificationDirectory,$wixWork | Out-Null

Invoke-Wix @('msi', 'validate', '-acceptEula', 'wix7', '-ice', 'ICE38', '-ice', 'ICE64',
    '-intermediateFolder', $wixWork, $msi)
Invoke-Wix @('msi', 'decompile', '-acceptEula', 'wix7', '-data', '-x', $msiFiles,
    '-intermediateFolder', $wixWork, '-o', (Join-Path $VerificationDirectory 'msi.wixout'), $msi)

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $null
try {
    $database = $installer.OpenDatabase($msi, 0)
    $summary = $database.SummaryInformation(0)
    try {
        # PID_TEMPLATE identifies the platform, PID_PAGECOUNT the minimum engine version.
        if ($summary.Property(7) -cne 'x64;1033' -or [int]$summary.Property(14) -ne 500 -or
            ([int]$summary.Property(15) -band 8) -ne 0) {
            throw 'Expected a dual-purpose x64 MSI for Windows Installer 5.0.'
        }
    } finally {
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($summary)
    }

    $tables = @(Get-MsiRows '_Tables' 1 | ForEach-Object { $_.Values[0] })
    foreach ($forbidden in @('Environment', 'ServiceInstall', 'ServiceControl', 'RemoveRegistry', 'DuplicateFile')) {
        if ($forbidden -in $tables) { throw "Unexpected MSI table $forbidden." }
    }
    foreach ($name in 'MsiEmbeddedUI','Dialog','Control','ControlEvent','InstallUISequence','InstallExecuteSequence') {
        if ($name -cnotin $tables) { throw "Missing wizard table $name." }
    }
    $properties = @{}
    foreach ($row in Get-MsiRows 'Property' 2) { $properties.Add($row.Values[0], $row.Values[1]) }
    if ($properties.ProductVersion -cne $Version -or $properties.UpgradeCode -cne '{51789FE4-B851-4225-8E02-B09E6E2C4696}' -or
        $properties.ALLUSERS -cne '2' -or $properties.MSIINSTALLPERUSER -cne '1' -or $properties.OpsshScope -cne 'user' -or
        $properties.OpsshStartup -cne '1' -or $properties.OpsshLaunch -or $properties.ARPNOMODIFY -cne '1' -or
        $properties.ARPSYSTEMCOMPONENT -cne '1' -or $properties.ContainsKey('ARPNOREMOVE') -or
        $properties.MSIRESTARTMANAGERCONTROL -cne 'DisableShutdown' -or $properties.REBOOT -cne 'ReallySuppress' -or
        $properties.ErrorDialog -cne 'ErrorDlg') {
        throw 'Unexpected package scope, version, Finish choices or Windows Restart Manager behavior.'
    }
    $actions = @{}
    foreach ($row in Get-MsiRows 'InstallExecuteSequence' 3) {
        $actions.Add($row.Values[0], [int]$row.Values[2])
        if ($row.Values[0] -ceq 'InstallExecute' -and $row.Values[1]) {
            throw 'A fresh installation must run the script before RemoveExistingProducts.'
        }
    }
    $sequence = 'OpsshInitializeDirectory','CostInitialize','CostFinalize','OpsshRequireDirectory','OpsshPlanLifecycle',
        'InstallInitialize','OpsshBeginProgress','OpsshUndoUser','OpsshApplyUser','OpsshUndoMachine','OpsshApplyMachine',
        'OpsshUndoOriginalUser','OpsshApplyOriginalUser','OpsshRetireNotifications','OpsshRetireLinkedNotifications','InstallExecute','RemoveExistingProducts','ProcessComponents',
        'RemoveFiles','InstallFiles','OpsshCommitOriginalUser','OpsshCommitMachine','OpsshCommitUser',
        'OpsshCleanupOriginalUser','OpsshCleanupMachine','OpsshCleanupUser','InstallFinalize'
    $last = 0
    foreach ($action in $sequence) {
        if (!$actions.ContainsKey($action) -or $actions[$action] -le $last) { throw "Missing or out-of-order MSI action $action." }
        $last = $actions[$action]
    }
    foreach ($row in Get-MsiRows 'CustomAction' 4) {
        $id = $row.Values[0]
        if ($id -cmatch '^Opssh(Commit|Cleanup)(OriginalUser|Machine|User)$' -and
            (([int]$row.Values[1] -band 0x40) -ne 0) -ne ($Matches[1] -ceq 'Cleanup')) {
            throw "Only cleanup after a successful commit can ignore a failure: $id."
        }
    }
    $ui = @{}
    foreach ($row in Get-MsiRows 'InstallUISequence' 3) { $ui.Add($row.Values[0], $row.Values) }
    if ($ui.OpsshLanguageDlg[1] -cne 'UILevel = 5 AND NOT Installed' -or
        $ui.OpsshRemoveDlg[1] -cne 'UILevel = 5 AND Installed AND NOT REINSTALL' -or
        [int]$ui.OpsshRemoveDlg[2] -ge [int]$ui.ExecuteAction[2] -or $ui.ExitDialog[2] -cne '-1') {
        throw 'Unexpected install or uninstall entry point.'
    }
    $dialogRows = @{}
    foreach ($row in Get-MsiRows 'Dialog' 10) { $dialogRows.Add($row.Values[0], $row.Values) }
    foreach ($id in 'OpsshLanguageDlg','LicenseAgreementDlg','InstallScopeDlg','InstallDirDlg','OpsshDirectoryErrorDlg','BrowseDlg','VerifyReadyDlg',
        'OpsshRemoveDlg','OpsshRepairDlg','OpsshRestoreError','CancelDlg','ExitDialog','UserExit','FatalError','OpsshLogDlg','FilesInUse','ErrorDlg') {
        if (!$dialogRows.ContainsKey($id)) { throw "Missing native dialog $id." }
    }
    if ($dialogRows.ExitDialog[7] -cne 'Finish' -or $dialogRows.OpsshRemoveDlg[7] -cne 'Cancel' -or
        $dialogRows.OpsshRepairDlg[7] -cne 'Cancel' -or $dialogRows.ErrorDlg[7] -cne 'ErrorText' -or
        $dialogRows.ContainsKey('MsiRMFilesInUse') -or ([int]$dialogRows.ErrorDlg[5] -band 0x10000) -eq 0) {
        throw 'Unexpected completion focus, automatic shutdown dialog or missing native error dialog attribute.'
    }
    $controls = @(Get-MsiRows 'Control' 9)
    $fileLists = @($controls | Where-Object { $_.Values[0] -ceq 'FilesInUse' -and $_.Values[2] -ceq 'ListBox' })
    if ($fileLists.Count -ne 1 -or $fileLists[0].Values[8] -cne 'FileInUseProcess') {
        throw 'Native in-use files must have a bound process list.'
    }
    $dialogEvents = @(Get-MsiRows 'ControlEvent' 6)
    if ($dialogEvents | Where-Object { $_.Values[2] -ceq 'NewDialog' -and $_.Values[3] -ceq $_.Values[0] }) {
        throw 'A validation failure must stay on the current page without creating a second copy of its dialog.'
    }
    $rejectedDirectory = @($dialogEvents | Where-Object {
        $_.Values[0] -ceq 'InstallDirDlg' -and $_.Values[1] -ceq 'Next' -and
        $_.Values[2] -ceq 'SpawnDialog' -and $_.Values[3] -ceq 'OpsshDirectoryErrorDlg' -and
        $_.Values[4] -ceq 'NOT OpsshValidDirectory'
    })
    $returnToDirectory = @($dialogEvents | Where-Object {
        $_.Values[0] -ceq 'OpsshDirectoryErrorDlg' -and $_.Values[1] -ceq 'OK' -and
        $_.Values[2] -ceq 'EndDialog' -and $_.Values[3] -ceq 'Return'
    })
    if ($rejectedDirectory.Count -ne 1 -or $returnToDirectory.Count -ne 1) {
        throw 'A rejected destination must explain the problem and return to the editable directory page.'
    }
    $inUseEvents = @($dialogEvents | Where-Object { $_.Values[0] -ceq 'FilesInUse' } | ForEach-Object { $_.Values[2] + '/' + $_.Values[3] })
    $errorResponses = @($dialogEvents | Where-Object { $_.Values[0] -ceq 'ErrorDlg' -and $_.Values[2] -ceq 'EndDialog' } |
        ForEach-Object { $_.Values[3] })
    if ((Compare-Object @('EndDialog/Retry','EndDialog/Exit') $inUseEvents -CaseSensitive) -or
        (Compare-Object @('ErrorYes','ErrorNo','ErrorAbort','ErrorCancel','ErrorIgnore','ErrorOk','ErrorRetry') $errorResponses -CaseSensitive)) {
        throw 'The native file-lock and error dialog responses do not match Windows Installer.'
    }
    foreach ($dialog in 'VerifyReadyDlg','OpsshRemoveDlg') {
        foreach ($control in 'Apply','ApplyNoShield') {
            $entry = @($controls | Where-Object { $_.Values[0] -ceq $dialog -and $_.Values[1] -ceq $control })
            if ($entry.Count -ne 1 -or $entry[0].Values[2] -cne 'PushButton' -or
                (([int]$entry[0].Values[7] -band 0x800000) -ne 0) -ne ($control -ceq 'Apply')) {
                throw "Unexpected Windows Installer shield in $dialog / $control."
            }
        }
    }
    $choices = @($controls | Where-Object { $_.Values[0] -ceq 'ExitDialog' -and $_.Values[2] -ceq 'CheckBox' } |
        ForEach-Object { $_.Values[8] })
    if (Compare-Object @('OpsshStartup','OpsshLaunch') $choices -CaseSensitive) { throw 'Unexpected Finish page options.' }
    foreach ($row in Get-MsiRows 'Media' 4) {
        if (!$row.Values[3].StartsWith('#', [StringComparison]::Ordinal)) { throw 'MSI uses external cabinet media.' }
    }

    $directories = @{}
    foreach ($row in Get-MsiRows 'Directory' 3) { $directories.Add($row.Values[0], $row.Values) }
    if (!$directories.ContainsKey('OPSSHINSTALLDIR') -or $directories.OPSSHINSTALLDIR[1] -cne 'ProgramFiles64Folder' -or
        $directories.OPSSHINSTALLDIR[2] -cne 'opssh') { throw 'Unexpected default x64 Programs folder.' }
    $registry = @{}
    $metadataNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $entryKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\opssh-51789fe4-b851-4225-8e02-b09e6e2c4696'
    $entryValues = @{}
    foreach ($row in Get-MsiRows 'Registry' 6) {
        $values = $row.Values
        if ($values[1] -cne '-1') { throw 'Registration must follow the actual installation scope.' }
        if ($values[2] -ceq 'Software\opssh\Installer' -and $values[5] -ceq 'OpsshShortcut') {
            if (!$metadataNames.Add($values[3])) { throw 'Duplicate installation metadata.' }
            continue
        }
        if ($values[2] -ceq $entryKey -and $values[5] -ceq 'OpsshInstalledApps') {
            $entryValues.Add($values[3], $values[4])
            if ($values[0] -ceq 'OpsshArpDisplayName') { $registry.Add($values[0], $values) }
            continue
        }
        if ($values[2] -cne 'Software\opssh\Installer\Components') { throw 'Unexpected registry destination.' }
        $registry.Add($values[0], $values)
    }
    if (!$metadataNames.SetEquals([string[]]@('InstallDirectory','Language','Instance'))) { throw 'Missing installation metadata.' }
    $components = @{}
    $componentGuids = [Collections.Generic.HashSet[Guid]]::new()
    foreach ($row in Get-MsiRows 'Component' 6) {
        $values = $row.Values
        $keyPath = $registry[$values[5]]
        if (([int]$values[3] -band 260) -ne 260 -or !$keyPath -or $keyPath[5] -cne $values[0] -or
            !$componentGuids.Add([Guid]$values[1])) {
            throw 'MSI components require unique identities and their own scope-aware x64 key paths.'
        }
        $components.Add($values[0], $values[2])
    }
    if ($components.Count -ne $registry.Count) { throw 'Unexpected additional MSI registry values.' }
    $msiPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $payloadDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$payloadDirectories.Add('OPSSHINSTALLDIR')
    $launcherFileId = $null
    foreach ($row in Get-MsiRows 'File' 4) {
        $values = $row.Values
        $path = $values[2].Split('|')[-1]
        $id = $components[$values[1]]
        $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        while ($id -cne 'OPSSHINSTALLDIR') {
            if (!$id -or !$directories.ContainsKey($id) -or !$visited.Add($id)) {
                throw 'MSI payload file is outside the application directory.'
            }
            [void]$payloadDirectories.Add($id)
            $directory = $directories[$id]
            $path = $directory[2].Split(':')[0].Split('|')[-1] + '/' + $path
            $id = $directory[1]
        }
        if (!$msiPaths.Add($path) -or !$files.ContainsKey($path) -or [int64]$values[3] -ne $files[$path].size) {
            throw "Unexpected MSI payload row for $path."
        }
        if ($path -ceq 'opssh.exe') { $launcherFileId = $values[0] }
        Assert-File (Join-Path $msiFiles ('File/' + $values[0])) $files[$path]
    }
    if ($msiPaths.Count -ne $files.Count -or
        @(Get-ChildItem -LiteralPath (Join-Path $msiFiles 'File') -File -Force).Count -ne $files.Count) {
        throw 'MSI file count differs from the payload manifest.'
    }
    $shortcuts = @(Get-MsiRows 'Shortcut' 12)
    if (!$launcherFileId -or $shortcuts.Count -ne 1 -or $shortcuts[0].Values[1] -cne 'ProgramMenuFolder' -or
        $shortcuts[0].Values[2] -cne 'opssh' -or $shortcuts[0].Values[4] -cne "[#$launcherFileId]") {
        throw 'The Start menu must launch the same executable as the portable application.'
    }
    $expectedEntry = @{
        DisplayName = '[ProductName]'; Publisher = '[Manufacturer]'; DisplayVersion = '[ProductVersion]'
        DisplayIcon = ('"[#{0}]",0' -f $launcherFileId); InstallLocation = '[OPSSHINSTALLDIR]'
        UninstallString = '"[System64Folder]msiexec.exe" /x [ProductCode] /qf'
        QuietUninstallString = '"[System64Folder]msiexec.exe" /x [ProductCode] /qn /norestart'
        NoModify = '#1'; NoRepair = '#1'
    }
    if ($entryValues.Count -ne $expectedEntry.Count -or !$directories.ContainsKey('System64Folder')) {
        throw 'The scoped Installed apps entry has unexpected values or an unbound Windows system directory.'
    }
    foreach ($name in $expectedEntry.Keys) {
        if ($entryValues[$name] -cne $expectedEntry[$name]) { throw "Unexpected Installed apps value $name." }
    }
    $launchEvents = @($dialogEvents | Where-Object { $_.Values[2] -ceq 'MsiLaunchApp' })
    $commands = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($event in $launchEvents) {
        if ($event.Values[0] -cne 'ExitDialog' -or $event.Values[1] -cne 'Finish' -or
            !$event.Values[4].StartsWith('OpsshFreshInstall AND ', [StringComparison]::Ordinal) -or
            !$commands.Add($event.Values[3])) { throw 'Unexpected launch outside the fresh-install Finish action.' }
    }
    $expectedCommands = foreach ($startup in 0,1) { foreach ($launch in 0,1) { "[#$launcherFileId] --finish-setup $startup $launch" } }
    if (!$commands.SetEquals([string[]]$expectedCommands)) { throw 'Finish must independently apply the two selected options.' }

    $createdDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($row in Get-MsiRows 'CreateFolder' 2) { [void]$createdDirectories.Add($row.Values[0]) }
    if (!$createdDirectories.SetEquals($payloadDirectories)) { throw 'Unexpected MSI directory ownership.' }
    $removedDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($row in Get-MsiRows 'RemoveFile' 5) {
        $values = $row.Values
        if ($values[2] -or $values[4] -cne '2' -or !$removedDirectories.Add($values[3])) {
            throw 'MSI cleanup must target empty directories only, at uninstall.'
        }
    }
    if (!$removedDirectories.SetEquals($payloadDirectories)) { throw 'Unexpected MSI directory cleanup scope.' }
} finally {
    if ($database) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}

# An administrative image contains a deployment MSI in addition to the application.
$image = [IO.Directory]::CreateDirectory((Join-Path $VerificationDirectory 'admin')).FullName
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path ([Environment]::SystemDirectory) 'msiexec.exe'))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
foreach ($arg in '/a',$msi,'/qn','/norestart',"TARGETDIR=$image") { $start.ArgumentList.Add($arg) }
$process = [Diagnostics.Process]::Start($start)
try {
    if (!$process.WaitForExit(180000) -or $process.ExitCode -ne 0) { throw 'Administrative extraction failed.' }
} finally { $process.Dispose() }
$launchers = @(Get-ChildItem -LiteralPath $image -Recurse -File -Filter 'opssh.exe')
if ($launchers.Count -ne 1) { throw 'Expected one extracted launcher.' }
$application = $launchers[0].DirectoryName
if ($application -ieq $image -or @(Get-ChildItem -LiteralPath $image -File -Filter '*.msi').Count -ne 1) {
    throw 'The administrative MSI and the application must have separate locations.'
}
$extracted = @(Get-ChildItem -LiteralPath $application -File -Recurse -Force)
if ($extracted.Count -ne $files.Count) { throw 'Unexpected administrative application files.' }
foreach ($file in $extracted) {
    $relative = [IO.Path]::GetRelativePath($application, $file.FullName).Replace('\','/')
    if (!$files.ContainsKey($relative)) { throw "Unexpected administrative image path $relative." }
    Assert-File $file.FullName $files[$relative]
}
Write-Host 'Verified dual-scope MSI, native dialogs, transaction ordering, shortcut, cabinets and administrative image.'
