#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExpectedSid,
    [Parameter(Mandatory)][string]$ResultDirectory,
    [string]$DotnetPath
)

$ErrorActionPreference = 'Stop'
$steps = [Collections.Generic.List[object]]::new()
$stage = 'verify standard-user token'
$installer = $null
$verifiedToken = $false
$startedCases = $false
$failed = $false
$cleanupFailed = $false
$failureKind = $null
$failureCheck = $null
$cleanupFailureCheck = $null
$checkpoint = $null
$msiexec = Join-Path ([Environment]::SystemDirectory) 'msiexec.exe'
$logDirectory = Join-Path $ResultDirectory 'installer-logs'
$arpPath = 'Software\Microsoft\Windows\CurrentVersion\Uninstall'
$entryName = 'opssh-51789fe4-b851-4225-8e02-b09e6e2c4696'
$installerRegistry = 'HKCU:\Software\opssh\Installer\Components'

function Get-Digest([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Start-OwnedProcess([string]$Path, [string[]]$Arguments, [hashtable]$Environment) {
    $start = [Diagnostics.ProcessStartInfo]::new($Path)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($name in $Environment.Keys) { $start.Environment[$name] = $Environment[$name] }
    [Diagnostics.Process]::Start($start)
}

function Stop-OwnedProcess([Diagnostics.Process]$Process) {
    try {
        if (!$Process.HasExited) {
            $Process.Kill($true)
            if (!$Process.WaitForExit(10000)) { throw 'A lifecycle process did not exit.' }
        }
    } finally {
        $Process.Dispose()
    }
}

function Invoke-Setup($Package, [string]$Operation, [string]$Expected, [string]$Directory) {
    $log = Join-Path $logDirectory "$($steps.Count).log"
    $command = switch ($Operation) {
        install { @('/i', $Package.Msi) }
        repair { @('/fav', $Package.Msi) }
        uninstall { @('/x', $Package.ProductCode) }
        'registered-uninstall' {
            $value = Get-ItemPropertyValue -LiteralPath (Join-Path 'HKCU:\' "$arpPath\$entryName") -Name QuietUninstallString
            $prefix = '"' + $msiexec + '" '
            if ($value -ine ($prefix + "/x $($Package.ProductCode) /qn /norestart")) { throw 'Unexpected registered quiet command.' }
            $value.Substring($prefix.Length).Split(' ')
        }
    }
    $arguments = @($command)
    if ($Operation -ne 'registered-uninstall') { $arguments += @('/qn', '/norestart') }
    $arguments += @('/l*v', $log)
    if ($Directory) {
        if ($Operation -cne 'install') { throw 'A destination applies only to installation.' }
        # Windows Installer parses the raw property assignment with quotes around its value.
        $start = [Diagnostics.ProcessStartInfo]::new($msiexec)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.Arguments = '/i "{0}" /qn /norestart /l*v "{1}" OPSSHINSTALLDIR="{2}"' -f $Package.Msi, $log, $Directory
        $process = [Diagnostics.Process]::Start($start)
    } else {
        $process = Start-OwnedProcess $msiexec $arguments
    }
    try {
        if (!$process.WaitForExit(180000)) { throw 'Installer exceeded its deadline.' }
        $code = $process.ExitCode
    } finally {
        Stop-OwnedProcess $process
    }
    $step = [ordered]@{ phase = $script:stage; entryPoint = 'msi'; operation = $Operation; exitCode = $code }
    $steps.Add($step)
    $win32Code = $code -band 0xffff
    if ($win32Code -eq 1625) {
        # Report only the effective values from Windows Installer, never its private log text.
        $step.policy = [ordered]@{}
        foreach ($name in @('DisableMsi', 'DisableUserInstalls')) {
            $step.policy[$name] = @(if (Test-Path -LiteralPath $log -PathType Leaf) {
                Select-String -LiteralPath $log -Pattern "Machine policy value '$name' is ([0-9]{1,2})\s*$" |
                    ForEach-Object { [int]$_.Matches[0].Groups[1].Value } | Sort-Object -Unique
            })
        }
    }
    if ($Expected -eq 'success') {
        if ($code -ne 0) { throw 'Installer did not return success without a restart.' }
        return
    }
    $message = switch ($Expected) {
        downgrade { 'A newer version of opssh is already installed\.' }
        legacy { 'The previous opssh installer requires every running copy of opssh to close\.|旧版 opssh 安装程序要求关闭所有正在运行的 opssh 副本' }
        locked { 'Another process is using files from this opssh installation\.|另一个进程正在使用此次安装的 opssh 文件' }
    }
    $expectedCode = ($Expected -in 'downgrade','legacy' -and $win32Code -in 1603,1638) -or
        ($Expected -eq 'locked' -and $win32Code -eq 1603)
    if (!$expectedCode -or !(Test-Path -LiteralPath $log -PathType Leaf) -or
        !(Select-String -LiteralPath $log -Pattern $message -Quiet)) {
        throw 'Installer refusal did not establish the expected reason.'
    }
}

function Read-Package($Details, [string]$Name) {
    if ($Details.version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z' -or $Details.productCode -cnotmatch
        '\A\{[0-9A-Fa-f-]{36}\}\z') {
        throw 'Invalid staged package identity.'
    }
    $folder = Join-Path $PSScriptRoot $Name
    $stem = "opssh-$($Details.version)-windows-x64"
    $msi = Join-Path $folder "$stem.msi"
    $manifestPath = Join-Path $folder 'payload-manifest.json'
    if ((Get-Digest $msi) -cne $Details.msiSha256 -or (Get-Digest $manifestPath) -cne $Details.manifestSha256) {
        throw 'Staged package inputs changed.'
    }
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    if ($manifest.version -cne $Details.version -or $manifest.architecture -cne 'x64') {
        throw 'Staged payload manifest identity mismatch.'
    }
    [PSCustomObject]@{ Msi = $msi; Version = $Details.version; ProductCode = $Details.productCode; Files = $manifest.files }
}

function Get-Registration([string]$Hive) {
    $registry = Join-Path $Hive $arpPath
    if (!(Test-Path -LiteralPath $registry)) { return }
    foreach ($key in Get-ChildItem -LiteralPath $registry) {
        $entry = Get-ItemProperty -LiteralPath $key.PSPath
        if ($entry.PSChildName -in @($entryName, $previous.ProductCode, $candidate.ProductCode) -or $entry.DisplayName -eq 'opssh' -or
            $entry.BundleUpgradeCode -contains '{93B28357-F0AD-4D07-8959-F18BFDE560E9}') {
            $entry
        }
    }
}

function Get-MsiInstallations($Package, [switch]$VerifyIdentity) {
    # Windows Installer's product context identifies ownership independently of
    # the hive that contains the Add/Remove Programs metadata.
    # MSIINSTALLCONTEXT_ALL queries machine and current-user contexts with an empty SID.
    $products = $installer.ProductsEx($Package.ProductCode, '', 7)
    $getProperty = [Reflection.BindingFlags]'Public, Instance, GetProperty'
    try {
        foreach ($product in $products) {
            try {
                $type = $product.GetType()
                $code = $type.InvokeMember('ProductCode', $getProperty, $null, $product, @())
                if ($code -ine $Package.ProductCode) { throw 'Unexpected MSI product identity.' }
                $context = $type.InvokeMember('Context', $getProperty, $null, $product, @())
                $sid = $type.InvokeMember('UserSID', $getProperty, $null, $product, @())
                $installed = $product.InstallProperty('State') -ceq '5'
                [PSCustomObject]@{
                    owned = [int]$context -eq 2 -and $sid -ceq $ExpectedSid
                    installed = $installed
                    expectedIdentity = $VerifyIdentity -and $installed -and $product.InstallProperty('InstalledProductName') -ceq 'opssh' -and
                        $product.InstallProperty('VersionString') -ceq $Package.Version
                }
            } finally {
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($product)
            }
        }
    } finally {
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($products)
    }
}

function Get-ProtectedState {
    $keys = @(
        'HKCU:\Environment', 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run',
        'HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce',
        'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\RunOnce'
    )
    $state = [ordered]@{}
    foreach ($name in $keys) {
        $values = [ordered]@{}
        $key = Get-Item -LiteralPath $name -ErrorAction SilentlyContinue
        if ($key) {
            try {
                foreach ($valueName in $key.GetValueNames() | Sort-Object) {
                    $values[$valueName] = $key.GetValue($valueName, $null, 'DoNotExpandEnvironmentNames')
                }
            } finally {
                $key.Dispose()
            }
        }
        $state[$name] = $values
    }
    foreach ($folder in @($startup, $commonStartup)) {
        $state[$folder] = @(Get-ChildItem -LiteralPath $folder -Force -ErrorAction SilentlyContinue |
            Sort-Object Name | ForEach-Object {
                if ($_.PSIsContainer) { $_.Name + '/' } else { $_.Name + ':' + (Get-Digest $_.FullName) }
            })
    }
    $state['services'] = @(Get-Service | Where-Object { $_.Name -match 'opssh|ssh-agent' } |
        Sort-Object Name | ForEach-Object { "$($_.Name) $($_.StartType)" })
    $state | ConvertTo-Json -Depth 5 -Compress
}

function Assert-ProtectedState {
    $script:checkpoint = 'shared Programs directory'
    if (!(Test-Path -LiteralPath $sharedPrograms -PathType Container) -or
        @(Get-ChildItem -LiteralPath $sharedPrograms -Force |
            Where-Object { $_.FullName -ine $installDirectory -and $_.FullName -ine $commonFilesDirectory }).Count) {
        throw 'Installer changed the shared Programs directory outside the application directory.'
    }
    $script:checkpoint = 'shared Common Files canary'
    $commonFiles = Get-Item -LiteralPath $commonFilesDirectory -Force
    if (!$commonFiles.PSIsContainer -or ($commonFiles.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Installer changed the user Common Files directory.'
    }
    $entries = @(Get-ChildItem -LiteralPath $commonFilesDirectory -Force)
    if ($entries.Count -ne 1 -or $entries[0].FullName -ine $commonFilesCanary -or $entries[0].PSIsContainer -or
        ($entries[0].Attributes -band [IO.FileAttributes]::ReparsePoint) -or (Get-Digest $commonFilesCanary) -cne $commonFilesHash) {
        throw 'Installer changed files in the user Common Files directory.'
    }
    $script:checkpoint = 'settings and system state'
    if ((Get-Digest $sentinel) -cne $sentinelHash -or (Get-ProtectedState) -cne $protectedState) {
        throw 'Installer changed the preserved settings, PATH, startup, or SSH service state.'
    }
    $script:checkpoint = $null
}

function Assert-Uninstalled {
    $script:checkpoint = 'removed files and MSI registrations'
    if ((Test-Path -LiteralPath $installDirectory) -or (Test-Path -LiteralPath $shortcut) -or
        (Test-Path -LiteralPath $machineShortcut) -or @(Get-Registration 'HKCU:\').Count -or @(Get-Registration 'HKLM:\').Count -or
        @(Get-MsiInstallations $previous).Count -or @(Get-MsiInstallations $candidate).Count) {
        throw 'Installed files, shortcut, or registration remain.'
    }
    $script:checkpoint = 'removed MSI components'
    if ((Test-Path -LiteralPath $installerRegistry) -and @(Get-ItemProperty -LiteralPath $installerRegistry |
        ForEach-Object { $_.PSObject.Properties.Name | Where-Object { $_ -notin 'PSPath','PSParentPath','PSChildName','PSDrive','PSProvider' } }).Count) {
        throw 'An owned MSI component registration remains.'
    }
    $script:checkpoint = $null
}

function Assert-Installed($Package, $Other) {
    $script:checkpoint = 'per-user MSI inventory'
    $products = @(Get-MsiInstallations $Package -VerifyIdentity)
    if ($products.Count -ne 1 -or !$products[0].owned -or !$products[0].expectedIdentity -or
        @(Get-MsiInstallations $Other).Count) {
        throw 'Expected one installed MSI of this version in the current user context.'
    }
    $script:checkpoint = 'visible MSI uninstall entry'
    $currentUser = @(Get-Registration 'HKCU:\')
    $machine = @(Get-Registration 'HKLM:\')
    $visible = @($currentUser | Where-Object { $_.SystemComponent -ne 1 })
    $hidden = @(@($currentUser + $machine) | Where-Object { $_.SystemComponent -eq 1 })
    $command = '"' + $msiexec + '" /x ' + $Package.ProductCode
    if ($visible.Count -ne 1 -or @($machine | Where-Object { $_.SystemComponent -ne 1 }).Count -or
        $hidden.Count -gt 1 -or @($hidden | Where-Object { $_.PSChildName -ine $Package.ProductCode -or $_.WindowsInstaller -ne 1 }).Count -or
        $visible[0].PSChildName -cne $entryName -or $visible[0].WindowsInstaller -eq 1 -or
        $visible[0].UninstallString -ine "$command /qf" -or $visible[0].QuietUninstallString -ine "$command /qn /norestart" -or
        $visible[0].DisplayName -cne 'opssh' -or $visible[0].DisplayVersion -cne $Package.Version -or
        $visible[0].Publisher -cne 'opssh contributors' -or $visible[0].InstallLocation.TrimEnd('\') -ine $installDirectory) {
        throw 'Expected one current-user Installed apps entry with full and quiet MSI commands.'
    }
    $script:checkpoint = 'per-user Start menu shortcut'
    if (!(Test-Path -LiteralPath $shortcut -PathType Leaf) -or (Test-Path -LiteralPath $machineShortcut)) {
        throw 'Expected only a per-user Start menu shortcut.'
    }
    $shell = New-Object -ComObject WScript.Shell
    try {
        $link = $shell.CreateShortcut($shortcut)
        try {
            if ($link.TargetPath -ine (Join-Path $installDirectory 'opssh.exe')) { throw 'The Start menu shortcut target differs.' }
        } finally {
            [void][Runtime.InteropServices.Marshal]::ReleaseComObject($link)
        }
    } finally {
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }
    $script:checkpoint = 'installed payload bytes'
    $actual = @(Get-ChildItem -LiteralPath $installDirectory -Recurse -Force -File)
    if ($actual.Count -ne $Package.Files.Count) { throw 'Installed file count differs from the payload.' }
    foreach ($file in $Package.Files) {
        $path = Join-Path $installDirectory $file.path
        if ((Get-Digest $path) -ine $file.sha256 -or [IO.FileInfo]::new($path).Length -ne $file.size) {
            throw 'Installed bytes differ from the package manifest.'
        }
    }
    Assert-ProtectedState
}

function Invoke-WithUnrelatedProcess([string]$Name, $Package, [string]$Operation, [string]$Expected = 'success') {
    $stub = Join-Path $PSScriptRoot "process-stubs/$Name.exe"
    $process = Start-OwnedProcess $stub @('-n', '600', '127.0.0.1')
    try {
        if ($process.HasExited -or $process.ProcessName -cne $Name) { throw 'The named process test fixture did not start.' }
        Invoke-Setup $Package $Operation $Expected
        if ($process.HasExited) { throw 'The installer stopped the running process.' }
    } finally {
        Stop-OwnedProcess $process
    }
}

function Move-InstalledFixtureAside([string]$Name) {
    $installed = Get-Item -LiteralPath $installDirectory
    $results = (Get-Item -LiteralPath $ResultDirectory).FullName
    $backup = [IO.Path]::GetFullPath((Join-Path $results $Name))
    if (!$installed.PSIsContainer -or ($installed.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $installed.FullName -ine $installDirectory -or $installed.Parent.FullName -ine $sharedPrograms -or
        [IO.Path]::GetDirectoryName($backup) -ine $results -or (Test-Path -LiteralPath $backup)) {
        throw 'Unexpected disposable installation or backup directory.'
    }
    Move-Item -LiteralPath $installed.FullName -Destination $backup
}

function Assert-InstalledCore($Package, $DriverFiles) {
    $interop = Join-Path $ResultDirectory 'core-smoke'
    $isolatedLocalData = Join-Path $interop 'local-data'
    [void][IO.Directory]::CreateDirectory($isolatedLocalData)
    foreach ($driver in $DriverFiles) {
        $source = Join-Path $PSScriptRoot "interop/$($driver.name)"
        $target = Join-Path $interop $driver.name
        [IO.File]::Copy($source, $target)
        if ((Get-Digest $target) -cne $driver.sha256) { throw 'The staged production core test driver changed.' }
    }
    $core = Join-Path $interop 'opssh-core.exe'
    [IO.File]::Copy((Join-Path $installDirectory 'opssh-runtime/opssh-core.exe'), $core)
    if ((Get-Digest $core) -ine ($Package.Files | Where-Object path -ceq 'opssh-runtime/opssh-core.exe').sha256) {
        throw 'The production core copy differs from the installed artifact.'
    }
    $process = Start-OwnedProcess $DotnetPath @((Join-Path $interop 'opssh-core.dll'), '--production-version', $Package.Version) @{
        LOCALAPPDATA = $isolatedLocalData
        DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    }
    try {
        if (!$process.WaitForExit(30000)) { throw 'Production core smoke exceeded its deadline.' }
        $code = $process.ExitCode
    } finally {
        Stop-OwnedProcess $process
    }
    $steps.Add([ordered]@{ phase = $script:stage; entryPoint = 'installed-core'; operation = 'smoke'; exitCode = $code })
    if ($code -ne 0) { throw 'Production core did not pass the isolated hello, status, and shutdown smoke.' }
    Assert-ProtectedState
}

try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $adminSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        $usersSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
        $groups = & (Join-Path ([Environment]::SystemDirectory) 'whoami.exe') /groups /fo csv /nh
        if ($LASTEXITCODE -ne 0 -or $identity.User.Value -cne $ExpectedSid -or
            $identity.Groups.Contains($adminSid) -or !$identity.Groups.Contains($usersSid) -or
            ($groups -join ' ') -notmatch '\bS-1-16-8192\b' -or ($groups -join ' ') -match '\bS-1-5-32-544\b') {
            throw 'Expected the disposable standard-user medium integrity token.'
        }
    } finally {
        $identity.Dispose()
    }
    $verifiedToken = $true

    $stage = 'verify staged packages and fresh profile'
    [void][IO.Directory]::CreateDirectory($logDirectory)
    $metadata = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'inputs.json') -Raw | ConvertFrom-Json
    $previous = Read-Package $metadata.previous 'previous'
    $candidate = Read-Package $metadata.candidate 'candidate'
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $local = [Environment]::GetFolderPath('LocalApplicationData')
    $programs = [Environment]::GetFolderPath('Programs', 'DoNotVerify')
    $commonPrograms = [Environment]::GetFolderPath('CommonPrograms', 'DoNotVerify')
    $startup = [Environment]::GetFolderPath('Startup', 'DoNotVerify')
    $commonStartup = [Environment]::GetFolderPath('CommonStartup', 'DoNotVerify')
    if (!$local -or !$programs -or !$commonPrograms -or !$startup -or !$commonStartup) { throw 'User profile is unavailable.' }
    $sharedPrograms = Join-Path $local 'Programs'
    $installDirectory = Join-Path $sharedPrograms 'opssh'
    $shortcut = Join-Path $programs 'opssh.lnk'
    $machineShortcut = Join-Path $commonPrograms 'opssh.lnk'
    $settings = Join-Path $local 'opssh'
    if (Test-Path -LiteralPath $settings) { throw 'Lifecycle verification requires an unused opssh profile.' }
    Assert-Uninstalled
    [void][IO.Directory]::CreateDirectory($sharedPrograms)
    if (@(Get-ChildItem -LiteralPath $sharedPrograms -Force).Count) {
        throw 'Lifecycle verification requires an empty preexisting Programs directory.'
    }
    # Dual-scope MSI initializes the per-user CommonFiles64Folder at Programs\Common.
    # Give that known folder private fixture data to verify the installer leaves it alone.
    $commonFilesDirectory = Join-Path $sharedPrograms 'Common'
    [void][IO.Directory]::CreateDirectory($commonFilesDirectory)
    $commonFilesCanary = Join-Path $commonFilesDirectory 'opssh-common-files-verification.txt'
    [IO.File]::WriteAllText($commonFilesCanary, 'opssh Common Files verification sentinel')
    $commonFilesHash = Get-Digest $commonFilesCanary
    [void][IO.Directory]::CreateDirectory($settings)
    $sentinel = Join-Path $settings 'installer-verification.txt'
    [IO.File]::WriteAllText($sentinel, 'opssh installer verification sentinel')
    $sentinelHash = Get-Digest $sentinel
    $protectedState = Get-ProtectedState
    $startedCases = $true

    $stage = 'verify original-user compensation and retry committed cleanup'
    $fixture = Start-OwnedProcess (Join-Path $PSScriptRoot 'IntegrationRollback.exe') @($ExpectedSid, $ResultDirectory)
    try {
        if (!$fixture.WaitForExit(30000) -or $fixture.ExitCode -ne 0) { throw 'The original-user integration rollback fixture failed.' }
    } finally { Stop-OwnedProcess $fixture }

    $stage = 'prior MSI install with an unrelated tray running'
    Invoke-WithUnrelatedProcess 'opssh-tray' $previous 'install'
    Assert-Installed $previous $candidate
    $instanceKey = 'HKCU:\Software\opssh\Installer'
    $instance = Get-ItemPropertyValue -LiteralPath $instanceKey -Name Instance
    if ($instance -cnotmatch '\A[0-9a-f]{32}\z') { throw 'Missing scoped installation lifetime.' }
    $choiceFile = Join-Path $settings "system-agent-$instance.json"
    [IO.File]::WriteAllText($choiceFile, '{"version":2,"enabled":false}')
    $choiceHash = Get-Digest $choiceFile
    if ($DotnetPath -and $metadata.productionVersion -ceq $previous.Version) {
        $stage = 'isolated installed production core smoke'
        Assert-InstalledCore $previous $metadata.interop
    }

    Move-InstalledFixtureAside 'payload-before-repair'
    $stage = 'MSI repair with an unrelated core running'
    Invoke-WithUnrelatedProcess 'opssh-core' $previous 'repair'
    Assert-Installed $previous $candidate

    $stage = 'MSI major upgrade with an unrelated core running'
    Invoke-WithUnrelatedProcess 'opssh-core' $candidate 'install'
    Assert-Installed $candidate $previous
    if ((Get-ItemPropertyValue -LiteralPath $instanceKey -Name Instance) -cne $instance -or
        (Get-Digest $choiceFile) -cne $choiceHash) { throw 'An upgrade replaced the saved agent choice.' }
    if ($DotnetPath -and $metadata.productionVersion -ceq $candidate.Version) {
        $stage = 'isolated installed production core smoke'
        Assert-InstalledCore $candidate $metadata.interop
    }

    $stage = 'MSI downgrade refusal'
    Invoke-Setup $previous 'install' 'downgrade'
    Assert-Installed $candidate $previous

    $stage = 'registered uninstall with a real lock on an installed file'
    $held = [IO.File]::Open((Join-Path $installDirectory 'opssh-runtime/opssh-core.exe'), 'Open', 'Read', 'Read')
    try { Invoke-Setup $candidate 'registered-uninstall' 'locked' }
    finally { $held.Dispose() }
    Assert-Installed $candidate $previous
    if ((Get-Digest $choiceFile) -cne $choiceHash) { throw 'A refused uninstall changed the saved agent choice.' }

    $stage = 'MSI uninstall with an unrelated tray running'
    Invoke-WithUnrelatedProcess 'opssh-tray' $candidate 'registered-uninstall'
    Assert-Uninstalled
    if ((Test-Path -LiteralPath $choiceFile) -or @(Get-ChildItem -LiteralPath $settings -Filter '.agent-remove-*.tmp').Count) {
        throw 'Uninstall did not retire the completed agent choice.'
    }
    Assert-ProtectedState

    $stage = 'reinstall to a custom current-user directory'
    $installDirectory = Join-Path $sharedPrograms 'opssh custom folder'
    Invoke-Setup $candidate 'install' 'success' $installDirectory
    Assert-Installed $candidate $previous
    $freshInstance = Get-ItemPropertyValue -LiteralPath $instanceKey -Name Instance
    if ($freshInstance -cnotmatch '\A[0-9a-f]{32}\z' -or $freshInstance -ceq $instance) {
        throw 'Reinstall must establish a new installation lifetime.'
    }
    $stage = 'uninstall after loss of the registered payload'
    Move-InstalledFixtureAside 'missing-payload'
    Invoke-Setup $candidate 'uninstall' 'success'
    Assert-Uninstalled
    Assert-ProtectedState
    if ($metadata.legacySha256) {
        $stage = 'install the frozen flat-layout package'
        $old = Join-Path $PSScriptRoot 'legacy-flat-fixture.msi'
        if ((Get-Digest $old) -cne $metadata.legacySha256) { throw 'The legacy fixture changed.' }
        $legacy = [PSCustomObject]@{ Msi = $old; ProductCode = '{5968A535-6409-4A0B-86E3-A08D46D2274F}' }
        $installDirectory = Join-Path $sharedPrograms 'opssh'
        Invoke-Setup $legacy 'install' 'success'
        $stage = 'detect the legacy process guard before disturbing either copy'
        Invoke-WithUnrelatedProcess 'opssh-tray' $candidate 'install' 'legacy'
        if (!(Test-Path -LiteralPath (Join-Path $installDirectory 'opssh-legacy-fixture.txt'))) { throw 'The previous payload changed.' }
        $stage = 'retry the flat-layout upgrade after the other copy exits'
        Invoke-Setup $candidate 'install' 'success'
        Assert-Installed $candidate $previous
        $stage = 'remove upgraded legacy fixture'
        Invoke-Setup $candidate 'uninstall' 'success'
        Assert-Uninstalled
        Assert-ProtectedState
    }
    $stage = 'passed'
} catch {
    # Keep installer log paths and raw host errors inside the disposable job.
    $failed = $true
    $failureKind = $_.Exception.GetType().Name
    $failureCheck = $checkpoint
} finally {
    if ($failed -and $startedCases) {
        $failedStage = $stage
        $stage = 'remove any remaining owned lifecycle MSI'
        try {
            $checkpoint = 'owned MSI cleanup inventory'
            foreach ($package in @($candidate, $previous, $legacy)) {
                if (!$package) { continue }
                $owned = @(Get-MsiInstallations $package)
                if (!$owned.Count) { continue }
                if ($owned.Count -ne 1 -or !$owned[0].owned -or !$owned[0].installed) {
                    throw 'The remaining product is not a verified per-user lifecycle MSI.'
                }
                $checkpoint = 'owned MSI cleanup transaction'
                Invoke-Setup $package 'uninstall' 'success'
                $checkpoint = 'owned MSI cleanup inventory'
            }
            Assert-Uninstalled
        } catch {
            $cleanupFailed = $true
            $cleanupFailureCheck = $checkpoint
        } finally {
            $stage = $failedStage
        }
    }
    if ($installer) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }
    $report = [ordered]@{
        passed = !$failed
        phase = $stage
        verifiedStandardUser = $verifiedToken
        installerCleanupPassed = !$cleanupFailed
        failureKind = $failureKind
        failureCheck = $failureCheck
        cleanupFailureCheck = $cleanupFailureCheck
        steps = $steps
    }
    $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $ResultDirectory 'lifecycle-report.json') -Encoding utf8
}
if ($failed) { exit 1 }
