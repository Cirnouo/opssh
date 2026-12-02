# opssh user guide

**English** · [简体中文](README.zh-Hans.md) · [Project overview](../../README.md)

Use opssh to sign with SSH keys from 1Password Desktop in the built-in Windows x64 OpenSSH client. Start with [installation](#install), then [connect 1Password](#connect), [select the agent](#select-agent), and [approve your first request](#approve-signing).

<a name="install"></a>

## Install and launch opssh

You need Windows x64 with the built-in OpenSSH client, PowerShell, and a signed-in 1Password desktop app with an SSH Key item. For your first connection, use an SSH host that already accepts the item's public key.

When a stable release is available, download the Windows x64 MSI. The installer and opssh binaries are unsigned. [GitHub Releases](https://github.com/Cirnouo/opssh/releases)

1. Open the MSI. Setup starts in your Windows display language if it supports it. Choose **English** or **简体中文**. On the next page, read the Apache License 2.0 and select the agreement checkbox to continue. Both languages display the original English license, which you can print. The installed folder also contains `LICENSE`, `THIRD-PARTY-NOTICES.md`, and the component licenses under `licenses`. [opssh license](../../LICENSE) · [Third-party notices](../../THIRD-PARTY-NOTICES.md)
2. Choose **Install just for you** for a current-user installation under `%LOCALAPPDATA%\Programs\opssh`, or **Install for all users of this machine** for a shared installation under `%ProgramFiles%\opssh`. Select **Change** to browse for a different folder. Your account needs write access for a current-user installation. For all users, choose an administrator-controlled folder.
3. Review the scope and folder and select **Install**. If Windows asks for administrator approval, approve the request to begin installation. Declining closes the operation before the progress page. When your account already has the required access, setup proceeds directly to progress.
4. On the first installation, **Start opssh when I sign in to Windows** is selected and **Launch opssh now** is clear. Choose each independently, then select **Finish**. Both apply to your Windows account even for an all-users installation. You can open **opssh** from the Start menu later. To make it the default SSH agent, use **Settings → SSH integration**.

**Upgrade or repair.** Open the newer MSI to upgrade. Windows Installer asks the registered tray and core to close before replacing files. An upgrade, repair, or quiet installation preserves your sign-in and launch choices. If you need to keep an active signing session, finish it before continuing.

Older MSIs that installed `opssh-tray.exe` directly in the application folder check all opssh processes by name. If setup reports that another copy is running, quit that copy (including a portable tray), retry the upgrade, then reopen it. Installations with the new `opssh-runtime` layout check the registered files.

**Uninstall.** Choose **Uninstall** for opssh in Windows **Installed apps**, or reopen the installed version's MSI. A current-user installation appears in that user's list. An all-users installation appears for everyone. The entry opens the opssh removal confirmation. Review what will happen to the default SSH agent, select **Remove**, and approve the Windows prompt if it appears. When this installation owns the default agent, removal releases its pipe and restores the installed Windows OpenSSH service to automatic startup and running. An absent service is skipped. With another owner, its agent remains available. The completion page offers **Show action log** to review the result.

After you confirm, setup asks the tray from this installation to exit and waits for its core and helper. If another application has a file from the installation open, save your work there and release the file before retrying. An independent portable copy can keep running.

For unattended deployment, use the installation entry's `QuietUninstallString`. It uses the same MSI product code in quiet mode and suppresses automatic restarts. If restoring the default agent requires administrator consent, use the interactive entry or start quiet removal with the required rights.

Removal cleans up the application files, Start menu shortcut and this installation's startup registrations. Its default SSH agent choice expires with the installation. You can choose the agent again after reinstalling. Account settings, the public key index and logs stay in `%LOCALAPPDATA%\opssh`. If setup reports an incomplete rollback, review the action log and repair the installation before retrying.

If setup cannot remove a Windows notification registration, sign in to the account that used notifications and retry from **Installed apps** with normal user privileges. If the program files were removed separately, repair the MSI first.

For a source checkout, see [development and contributions](../../CONTRIBUTING.md).

<a name="connect"></a>

## Connect 1Password and list keys

1. Sign in to 1Password Desktop. Install the official 1Password CLI. Turn on Windows Hello and enable **Integrate with 1Password CLI** and **Integrate with 1Password SDKs** in **Settings → Developer**. [CLI desktop integration](https://www.1password.dev/cli/app-integration) · [Desktop SDK integration](https://www.1password.dev/sdks/desktop-app-integrations)
2. Open opssh from the tray and choose **Connect 1Password**. The picker selects the first available account and displays its email, with the user name when available. Choose **Continue in 1Password** and complete any authorization prompt.
3. On **1Password**, select the vaults allowed for discovery. Then open **SSH keys** and choose **Discover SSH keys**. In a narrow window, use the navigation button in the title bar to switch pages.

opssh saves the selected account and its public index. The 1Password page shows the outcome and local time of the last Desktop SDK request. 1Password may ask for authorization again on the next request. Switching accounts or choosing **Remove account** clears the previous account’s scope, index, cached keys, approvals, and activity.

<a name="select-agent"></a>

## Select or restore the SSH agent

When opssh is the default SSH agent, use Windows OpenSSH directly. For a per-session selection, follow these steps.

1. In the PowerShell window where you want to use opssh, save the current agent selection.

   ```powershell
   $previousSshAuthSock = $env:SSH_AUTH_SOCK
   ```

2. In opssh, open **Settings → SSH integration → Current PowerShell session**. Choose **Copy command**, then paste the displayed command into that shell and run it.
3. Run `ssh-add -L` with the built-in OpenSSH client and check that it lists the expected public key. If SSH uses a different agent, check your SSH configuration for `IdentityAgent`, which can override `SSH_AUTH_SOCK`.

The command affects the current PowerShell process and processes it starts. To restore the previous selection, close that shell or run the following in the same shell.

```powershell
$env:SSH_AUTH_SOCK = $previousSshAuthSock
```

With **Start at Windows sign-in** enabled, turn on **Use as the system default SSH agent** in **Settings → SSH integration**. The PowerShell card disappears when the default pipe is active. The dialog shows the steps as they run. A Windows shield marks a change that needs administrator approval. Confirm it once for all service steps, including recovery if a step fails. You can enter another administrator’s credentials while keeping the tray and SSH session in your own account. If a change is interrupted, choose **Retry pending change**. Quitting opssh leaves the default selection in place and releases the pipe. To restore the Windows service, turn off the switch and choose **Restore OpenSSH**. Turning off sign-in startup also asks to restore OpenSSH when needed.

In **Settings → Startup**, **Wait for 1Password to start** shows a Windows notification when 1Password is ready. Open it, select an account, and choose **Continue in 1Password** to request authorization. Selecting your current account keeps its scope, keys, approvals, and activity.

<a name="approve-signing"></a>

## Approve an SSH signature

Connect to a host that accepts one of the listed public keys with your usual `ssh` command. Check the application, PID and key fingerprint in the opssh Windows notification. SSH agent requests provide no verified remote destination.

| Choice | What you approve |
| --- | --- |
| **Allow this app** | Reuse the displayed key for the running app and its verified descendants. If opssh finds no eligible window owner, reuse covers only the verified requester process. |
| **Allow once** | The pending signature. |
| **Deny** | Reject the pending signature. |

Turn approval caching off to show only the request and deny options. To revoke an app approval, expand that key in **SSH keys**. If Windows disables or rejects the notification, opssh refuses the request and records the outcome in Activity. A notification that you dismiss expires at the request deadline.

If the approved request needs a private key, opssh fetches it from 1Password. Complete a separate authorization in the 1Password window if prompted. Closing the opssh Settings window leaves the tray and agent running. **Quit opssh** stops both.

<a name="key-scope"></a>

## Choose and refresh keys

Allow or exclude each vault on **1Password**. Changes take effect immediately. Excluding a vault withdraws its public keys and clears their cached private keys and approvals. Including a vault makes it eligible for the next manual **Discover SSH keys**. Existing item rules apply until you explicitly change the containing vault's choice. 1Password manages account-wide read permission separately.

After adding, rotating, archiving, or deleting a key in 1Password, run **Discover SSH keys** again. If the scope is too broad, narrow it to at most 64 keys.

<a name="caches-and-lock"></a>

## Manage cached keys and approvals

In **Settings → Cache policy**, expand either card to configure the private key and process approval caches independently. Choose **Do not cache**, **Fixed duration**, **Idle timeout**, or **Until opssh exits**. The defaults are five minutes for loaded private keys and ten minutes for process approvals. Idle time renews after successful signing. A process approval expires when its process ends.

Use **SSH keys** to preload or clear one or all private keys. If a preload fails, check the reason beside the key and retry after resolving it. Bulk preload keeps keys that loaded successfully. To diagnose a failed request, enable logs at **DEBUG** before retrying. Expand a public key to view the process name, PID and local expiry of each approval. Revoke an individual approval, all approvals for that key, or all approvals from the toolbar. Locking 1Password ends its permission for new reads. Cached private keys follow the opssh policy.

## Review activity

The **Activity** page displays recent signing outcomes in this opssh session. Select multiple values for application, key, result or local date. Values within a filter group are alternatives. All active groups must match. Hold Shift while wheeling over a long command to scroll it horizontally, then continue at its edge to move the table. Command lines can contain sensitive values and only appear in the local activity window. **Clear activity** discards the session history.

<a name="diagnostic-logs"></a>

## Inspect diagnostic logs

Open **Settings → Logs** to turn on local diagnostics. Logging starts off and uses **INFO** by default. Signing and preload completions can show the steps the request reached, with a duration and outcome for each. For a timed-out signing request, check whether the last step was approval or waiting for private key material. The log excludes private keys, account details, process details and SSH inputs. Use **Open directory** to open the log folder directly in Windows File Explorer. The folder can contain the current log and up to two rotated files. Each file is capped at 1 MiB. **Clear logs** removes the existing files after confirmation. Turn logging off to stop new entries.

<a name="appearance-and-updates"></a>

## Set appearance and check for updates

In **Settings → Preferences**, choose English, Simplified Chinese, or **Follow system**. The default follows the Windows display language when the tray starts and uses English for other languages. Choose a light, dark, or system theme. Preferences survive a restart. The window reloads when the language changes.

In **About**, choose **Check for updates** to look for a newer stable release. **Automatically check for updates** is on by default. It checks once per tray launch and shows a Windows notification when a newer version is available. Use **Open GitHub Releases** in About to view the release, then follow the [installation steps](#install) to upgrade.

<a name="troubleshooting"></a>

## Troubleshoot

| Symptom | What to do |
| --- | --- |
| The tray opens but the core is unavailable | Use **Restart core** from the tray if available. If the core still fails to start, repair the MSI installation. |
| Connect, refresh, or key loading is denied or times out | Check the account, unlock 1Password Desktop, check SDK integration, and complete any prompt there. Retry the affected action. If reads keep timing out after those checks, quit and reopen opssh to restart the core. |
| The expected key is missing or fails after rotation | Confirm it is an active SSH Key item, check the vault selection, then discover keys again. opssh supports Ed25519 and 2048–4096 bit RSA keys with SHA-2 signing. |
| SSH uses another agent or cannot reach opssh | Check that the tray is running, then use the PowerShell card if it is visible in SSH integration. Check whether the host's SSH configuration has an `IdentityAgent` override. |
| SSH lists the key but cannot sign | Retry SSH and complete the signing approval and any separate 1Password prompt. |
| SSH still rejects the login after signing | Check the username and the public key authorized by that host. |

For help, include the opssh version, Windows version, the affected step and sanitized feedback. Keep private keys, credentials, account and vault IDs, personal paths, SSH destinations, full configuration files, and raw provider errors private. [Support](../../SUPPORT.md) · [Private vulnerability reporting](../../SECURITY.md)
