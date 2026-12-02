#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][guid]$ProductCode,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][pscredential]$TestUser,
    [string]$DisposableComputerName
)

$ErrorActionPreference = 'Stop'
$hosted = $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and
    $env:RUNNER_OS -ceq 'Windows' -and $env:RUNNER_ARCH -ceq 'X64'
$namedVm = $DisposableComputerName -and $DisposableComputerName -ieq [Environment]::MachineName -and
    @(Get-CimInstance Win32_ComputerSystem | Where-Object { $_.HypervisorPresent -and $_.Model -match 'Virtual|VMware|KVM|QEMU' }).Count -eq 1
if (!$IsWindows -or ![Environment]::Is64BitProcess -or !($hosted -or $namedVm)) {
    throw 'Machine Installed apps verification requires the disposable Windows x64 runner or named test VM.'
}
$code = $ProductCode.ToString('B').ToUpperInvariant()
$family = '{51789FE4-B851-4225-8E02-B09E6E2C4696}'
$entry = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\opssh-51789fe4-b851-4225-8e02-b09e6e2c4696'
$native = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$code"
$systemMsi = Join-Path ([Environment]::SystemDirectory) 'msiexec.exe'
$destination = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) ('opssh-arp-fixture-' + [Guid]::NewGuid().ToString('N'))
$taskFolder = '\opssh-51789fe4-b851-4225-8e02-b09e6e2c4696'
$api = New-Object -ComObject WindowsInstaller.Installer

function Invoke-FixtureMsi([string[]]$Arguments, [string]$CommandLine) {
    $start = [Diagnostics.ProcessStartInfo]::new($systemMsi)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    if ($CommandLine) { $start.Arguments = $CommandLine }
    else { foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) } }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(180000)) {
            $process.Kill($true)
            if (!$process.WaitForExit(10000)) { throw 'The owned machine MSI process did not exit.' }
            throw 'The machine MSI exceeded its deadline.'
        }
        if ($process.ExitCode -ne 0) { throw 'The machine MSI did not complete successfully.' }
    } finally { $process.Dispose() }
}

function Get-MachineLocations {
    $products = $api.ProductsEx($code, '', 4)
    try {
        foreach ($product in $products) {
            try { $product.InstallProperty('InstallLocation').TrimEnd('\') }
            finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($product) }
        }
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($products) }
}

function Test-StartupFolder {
    $scheduler = New-Object -ComObject Schedule.Service
    try {
        $scheduler.Connect()
        try { $folder = $scheduler.GetFolder($taskFolder) }
        catch {
            $failure = $_.Exception.GetBaseException()
            if ($failure.HResult -in -2147024894,-2147024893) { return $false }
            throw
        }
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($folder)
        return $true
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($scheduler) }
}

function Enable-InstalledStartup([pscredential]$Account) {
    $runtime = Join-Path $destination 'opssh-runtime'
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $runtime 'opssh-tray.exe'))
    $start.WorkingDirectory = $runtime
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in '--finish-setup','1','0') { $start.ArgumentList.Add($argument) }
    if ($Account) {
        $start.UserName = $Account.UserName
        $start.Domain = [Environment]::MachineName
        $start.Password = $Account.Password
        $start.LoadUserProfile = $true
    }
    $child = [Diagnostics.Process]::Start($start)
    try {
        if (!$child.WaitForExit(45000)) {
            $child.Kill()
            if (!$child.WaitForExit(5000)) { throw 'The test Finish process did not exit.' }
            throw 'The installed program could not enable login startup in time.'
        }
        if ($child.ExitCode -ne 0) { throw 'The installed program could not enable login startup.' }
    } finally { $child.Dispose() }
}

try {
    # Only the disposable provisioning harness calls this check. Protect the current
    # user's installation and each preexisting machine registration on failure.
    $related = $api.RelatedProducts($family)
    try {
        if ($related.Count -or (Test-Path -LiteralPath $destination) -or
            (Test-Path -LiteralPath "HKLM:\$entry") -or (Test-Path -LiteralPath "HKCU:\$entry") -or
            (Test-Path -LiteralPath 'HKLM:\Software\opssh\Installer')) {
            throw 'Machine Installed apps verification requires an unused machine and provisioning profile.'
        }
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($related) }
    if (Test-StartupFolder) { throw 'The package task folder already exists.' }

    try {
        # The custom path is under Program Files. Quote the property value in the MSI command line.
        $install = '/i "{0}" /qn /norestart ALLUSERS=1 MSIINSTALLPERUSER="" OPSSHINSTALLDIR="{1}"' -f $Msi, $destination
        Invoke-FixtureMsi -CommandLine $install
        $locations = @(Get-MachineLocations)
        $visible = Get-ItemProperty -LiteralPath "HKLM:\$entry"
        $hidden = Get-ItemProperty -LiteralPath $native -ErrorAction SilentlyContinue
        $prefix = '"' + $systemMsi + '" '
        if ($locations.Count -ne 1 -or $locations[0] -ine $destination -or (Test-Path -LiteralPath "HKCU:\$entry") -or
            ($hidden -and ($hidden.SystemComponent -ne 1 -or $hidden.WindowsInstaller -ne 1)) -or
            $visible.DisplayName -cne 'opssh' -or $visible.DisplayVersion -cne $Version -or $visible.SystemComponent -eq 1 -or
            $visible.WindowsInstaller -eq 1 -or $visible.UninstallString -ine ($prefix + "/x $code /qf") -or
            $visible.QuietUninstallString -ine ($prefix + "/x $code /qn /norestart")) {
            throw 'Machine registration did not expose exactly the scoped full and quiet MSI commands.'
        }
        Enable-InstalledStartup $null
        Enable-InstalledStartup $TestUser
        # Repair must reuse the protected folder, preserving both accounts' tasks.
        Invoke-FixtureMsi @('/famus', $code, '/qn', '/norestart')
        $other = [Security.Principal.NTAccount]::new([Environment]::MachineName, $TestUser.UserName)
        $otherSid = $other.Translate([Security.Principal.SecurityIdentifier]).Value
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try { $ownerSid = $identity.User.Value } finally { $identity.Dispose() }
        $tasks = @(Get-ScheduledTask -TaskPath ($taskFolder + '\'))
        if ($ownerSid -eq $otherSid -or $tasks.Count -ne 2 -or
            (Compare-Object @($ownerSid, $otherSid) @($tasks.TaskName))) {
            throw 'The installed Finish action did not register a separate login task for each Windows account.'
        }
        foreach ($task in $tasks) {
            if (!$task.Settings.Enabled -or $task.Actions.Count -ne 1 -or
                $task.Actions[0].Execute -ine (Join-Path $destination 'opssh.exe')) {
                throw 'A login task did not target the enabled machine installation.'
            }
        }
        Invoke-FixtureMsi ($visible.QuietUninstallString.Substring($prefix.Length).Split(' '))
    } finally {
        $locations = @(Get-MachineLocations)
        if ($locations.Count -eq 1 -and $locations[0] -ieq $destination) {
            Invoke-FixtureMsi @('/x', $code, '/qn', '/norestart')
        }
    }
    if (@(Get-MachineLocations).Count -or (Test-Path -LiteralPath "HKLM:\$entry") -or
        (Test-Path -LiteralPath $native) -or (Test-Path -LiteralPath $destination) -or (Test-StartupFolder)) {
        throw 'The machine fixture left application or uninstall registration behind.'
    }
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($api) }
