param([string]$NsisPath = (Join-Path $PSScriptRoot '../SnipStudio-WinUI3.nsi'))

$ErrorActionPreference = 'Stop'
$source = [IO.File]::ReadAllText([IO.Path]::GetFullPath($NsisPath))

function Get-InstallerBlock([string]$Text, [string]$Open, [string]$Close) {
    $options = '(?ms)^' + [regex]::Escape($Open) + '\s*\r?$\n(.*?)^' + [regex]::Escape($Close) + '\s*$'
    [regex]::Match($Text, $options).Groups[1].Value
}

function Test-Order([string]$Block, [string[]]$Parts) {
    $position = 0
    foreach ($part in $Parts) {
        $index = $Block.IndexOf($part, $position, [StringComparison]::Ordinal)
        if ($index -lt 0) { return $false }
        $position = $index + $part.Length
    }
    return $true
}

function Get-PolicyFailures([string]$Text) {
    $install = Get-InstallerBlock $Text 'Section "${APP_NAME} (required)" MainApplication' 'SectionEnd'
    $uninstall = Get-InstallerBlock $Text 'Section "Uninstall"' 'SectionEnd'
    $init = Get-InstallerBlock $Text 'Function .onInit' 'FunctionEnd'
    $success = Get-InstallerBlock $Text 'Function .onInstSuccess' 'FunctionEnd'
    $destination = Get-InstallerBlock $Text 'Function CheckPreviewDestination' 'FunctionEnd'
    $launcherOwner = Get-InstallerBlock $Text 'Function VerifyOwnedPreviewLauncher' 'FunctionEnd'
    $caption = Get-InstallerBlock $Text 'Function ReadStableLegacyBrokerCaption' 'FunctionEnd'
    $find = Get-InstallerBlock $Text 'Function FindInstalledPreviewWindow' 'FunctionEnd'
    $close = Get-InstallerBlock $Text 'Function CloseInstalledPreviewForUpdate' 'FunctionEnd'
    $publisher = Get-InstallerBlock $Text 'Function PublishPreviewStagedFile' 'FunctionEnd'
    $reinstall = Get-InstallerBlock $Text 'Function BackUpStableReinstallFile' 'FunctionEnd'
    $reinstallPaths = @([regex]::Matches($reinstall, '(?m)^\s*\$\{Case\} "([^"]+)"') |
        ForEach-Object { $_.Groups[1].Value })
    $launcherRetirement = [regex]::Match($install, '(?m)^\s*(Push "(\$\{STABLE_PREVIOUS_WINUI_APP_SHA256\}\|[^"\r\n]+)")\s*$')
    $launcherRetirementCommand = $launcherRetirement.Groups[1].Value
    $launcherRetirementHashes = $launcherRetirement.Groups[2].Value.Split('|')
    $retire = Get-InstallerBlock $Text 'Function RetirePreviewInstalledFile' 'FunctionEnd'
    $restore = Get-InstallerBlock $Text 'Function RestorePreviewOriginalFile' 'FunctionEnd'
    $owned = Get-InstallerBlock $Text 'Function un.VerifyStableUninstallOwnership' 'FunctionEnd'
    $retry = Get-InstallerBlock $Text 'Function un.WaitForStableUninstallRetry' 'FunctionEnd'
    $fileProbe = Get-InstallerBlock $Text 'Function ${Prefix}CheckInstalledFileAvailable' 'FunctionEnd'
    $remove = Get-InstallerBlock $Text 'Function un.RemoveStablePayloadFile' 'FunctionEnd'
    $removeSelf = Get-InstallerBlock $Text 'Function un.RemoveStableUninstaller' 'FunctionEnd'
    $removeMacro = Get-InstallerBlock $Text '!macro StableRemovePayloadFile RelativePath SHA256' '!macroend'
    $abortCleanup = Get-InstallerBlock $Text 'Function un.AbortPreviewCleanup' 'FunctionEnd'
    $openWith = Get-InstallerBlock $Text 'Function un.RemoveOwnedLegacyImageRegistration' 'FunctionEnd'
    $prepareRegistration = Get-InstallerBlock $Text 'Function PrepareStableRegistration' 'FunctionEnd'
    $writeRegistration = Get-InstallerBlock $Text 'Function WriteStableRegistration' 'FunctionEnd'
    $restoreValue = Get-InstallerBlock $Text 'Function RestoreStableRegistryValue' 'FunctionEnd'
    $restoreAbsentKey = Get-InstallerBlock $Text 'Function RestoreAbsentStableRegistryKey' 'FunctionEnd'
    $rollbackRegistration = Get-InstallerBlock $Text 'Function RollBackStableRegistration' 'FunctionEnd'
    $abortRegistration = Get-InstallerBlock $Text 'Function AbortStableRegistration' 'FunctionEnd'

    $checks = [ordered]@{
        'Refresh taskbar shortcuts after successful stable Setup' = (
            $success.Contains('Exec ''"$INSTDIR\${APP_EXE}" --refresh-taskbar''') -and
            -not $init.Contains('--refresh-taskbar') -and
            -not $install.Contains('--refresh-taskbar')
        )
        'Use the original stable install, startup and update identities' = (Test-Order $Text @(
            '!ifdef SNIP_STUDIO_STABLE', '!define APP_NAME "Snip Studio"', '!define APP_EXE "Snip Studio.exe"',
            '!define APP_KEY "Software\Automation Forge\Snip Studio"',
            '!define ARP_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\AutomationForge.SnipStudio"',
            '!define APP_SETUP_NAME "SnipStudio"',
            '!define APP_RELEASE_URL "https://github.com/jaydawg473/Snip-Studio"',
            '!define APP_STARTUP_VALUE "Snip Studio - Automation Forge"',
            '!define PREVIEW_EXIT_MESSAGE "AutomationForge.SnipStudio.RequestInstallerExit.v1"'
        ))
        'Reject other processor architectures before acquiring the deployment lock' = (Test-Order $init @(
            '!ifdef SNIP_STUDIO_STABLE', '${IfNot} ${IsNativeAMD64}', 'Abort', 'Call AcquirePreviewDeploymentLock'
        ))
        'Require the original installation path for an existing upgrade' = (Test-Order $destination @(
            'ReadRegStr $0 HKCU "${APP_KEY}" "InstallLocation"',
            'StrCmp $0 "" destination_registered_path_done',
            'Push "$0"', 'Call NormalizePreviewDestinationPath', 'Pop $0',
            'StrCmp $0 $INSTDIR destination_registered_path_done',
            'destination_registered_path_mismatch:', 'SetErrorLevel 2', 'Abort',
            'destination_registered_path_done:'
        ))
        'Recognize the verified public v0.6.21 launcher' = $Text.Contains(
            'StrCmp $5 "291BFEBCA716AC8811D2CBE09F0FEBC7D3531C4303F0E3B797108E110001B81E" 0 destination_owner_free'
        )
        'Recognize the exact public v0.7.1 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_071_APP_SHA256 "546DD80132EB0D291813DA96AD2C78B205334DC41C9FE9B7BBE156620446DC51"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_071_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_legacy:', 'StrCpy $StableLegacyUpgrade 1',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_071_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact deployed 0.7.5 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_075_APP_SHA256 "1926EC89DBA8A88E6374E26BEF45AC027D9D7827265EAB044C0B2D33B921ABCA"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_legacy:', 'StrCpy $StableLegacyUpgrade 1',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_075_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact refreshed 0.7.5 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256 "D7F2E9C57AAE5D02BAA33894E458093A2BB3CE23103F78007F08988CDAEBC173"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact published 0.7.5 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256 "84BA5D9893CDCF618C554CF8EE35C76B357392468360696948A3E6C7102327B6"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact published 0.7.6 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256 "66C3B70313DAD23FBA804DC98867184B6FF77BACA9E8E40D91AC24ACFA909C18"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact published 0.7.7 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256 "B4B9AD6CF3FA7C172933F2C5360660E39590AA27DECB76804DB43A97D48AA226"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact published 0.7.8 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256 "A1CE31B5ADBE002494B545395DBD49C3DE006566A0254A3AAFE7011D506CDDC7"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Recognize the exact published 0.7.9 launcher for WinUI migration and transactional retirement' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256 "92B5C47143261CF345AE71D448CF4CF0947EF13FA84771820D6610CC20676441"') -and
            (Test-Order $launcherOwner @(
                'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1'
            )) -and $launcherRetirementHashes -ccontains '${STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256}' -and
            (Test-Order $install @(
                '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', $launcherRetirementCommand,
                'Call RetirePreviewInstalledFile', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile'
            ))
        )
        'Accept the exact public 0.7.0 launcher for payload migration and keep WinUI shutdown' = (
            $Text.Contains('!define STABLE_PREVIOUS_WINUI_APP_SHA256 "3A6676711A8DCB47997BEC3F2899894D042365127196AFFFDF683204DB9C0A41"') -and
            (Test-Order $launcherOwner @(
                'StrCpy $StableLegacyUpgrade 0', 'StrCpy $StablePayloadUpgrade 0',
                'StrCmp $0 $INSTDIR 0 destination_owner_done', 'Call IsSafePreviewPath',
                'Call ReadPreviewRetiredSHA256', 'StrCmp $5 "${APP_SHA256}" destination_owner_verified',
                'StrCmp $5 "${STABLE_PREVIOUS_WINUI_APP_SHA256}" destination_owner_verified_upgrade',
                'StrCmp $5 "${PREVIOUS_APP_SHA256}" destination_owner_verified_legacy',
                '0 destination_owner_free ; stable 0.6.21',
                'destination_owner_verified_legacy:', 'StrCpy $StableLegacyUpgrade 1',
                'destination_owner_verified_upgrade:', 'StrCpy $StablePayloadUpgrade 1',
                'destination_owner_verified:', 'StrCpy $6 1'
            )) -and $launcherOwner -notmatch '(?m)^\s*Goto destination_owner_verified(?:_upgrade|_legacy)?\s*$' -and
            (Test-Order $find @('${If} $StableLegacyUpgrade == 1', 'FindWindowExW(p -3, p r0, p 0, w r1)',
                '${Else}', 'FindWindowExW(p r9, p r0, w "${PREVIEW_WINDOW_CLASS}", p 0)'))
        )
        'Resolve the exact current-account broker caption and reject unconfirmed discovery' = (
            (Test-Order $caption @('OpenProcessToken(p r0, i 0x0008', 'GetTokenInformation(p r1, i 1',
                'ConvertSidToStringSidW', 'AutomationForge.SnipStudio.ShortcutHost.v1.$6')) -and
            (Test-Order $find @('${If} $StableLegacyUpgrade == 1',
                'StrCmp $StableLegacyBrokerCaption "" preview_find_uncertain',
                'StrCpy $1 $StableLegacyBrokerCaption', 'FindWindowExW(p -3, p r0, p 0, w r1)',
                'StrCmp $0 "error" preview_find_uncertain', 'StrCmp $0 0 0 preview_find_pid',
                'StrCmp $4 1168 preview_find_done preview_find_uncertain')) -and
            (Test-Order $close @('preview_close_retry:', 'Call ReadStableLegacyBrokerCaption',
                'preview_close_find:', 'Call FindInstalledPreviewWindow'))
        )
        'Probe the original broker only after validating its process' = (Test-Order $find @(
            'FindWindowExW(p -3, p r0, p 0, w r1)', 'StrCmp $0 0 0 preview_find_pid',
            'GetWindowThreadProcessId', 'OpenProcess', 'QueryFullProcessImageNameW',
            'StrCmp $1 $PreviewClosePath', 'Call CheckPreviewCloseTarget', 'SendMessageTimeoutW'
        ))
        'Request interactive approval for the original broker and skip silent legacy closure' = (
            (Test-Order $close @('${If} $StableLegacyUpgrade == 1', 'IfSilent preview_close_done')) -and
            (Test-Order $close @('preview_close_cooperative:', 'MB_YESNO|MB_ICONQUESTION|MB_DEFBUTTON2',
                '/SD IDNO IDYES stable_exit_confirmed', 'Goto preview_close_cancel', 'preview_close_send:',
                'Call CheckPreviewCloseTarget', 'SendMessageTimeoutW'))
        )
        'Start the legacy shutdown deadline only after Yes' = (Test-Order $close @(
            'StrCmp $StableLegacyUpgrade 1 0 stable_close_deadline_ready',
            '/SD IDNO IDYES stable_exit_confirmed', 'Goto preview_close_cancel', 'stable_exit_confirmed:',
            'GetTickCount() i.r7', 'StrCpy $PreviewCloseStarted $7', 'stable_close_deadline_ready:',
            'Call CheckPreviewCloseTarget', 'SendMessageTimeoutW'
        ))
        'Wait for exact legacy process exit after an uncertain send and enforce the deadline' = (Test-Order $close @(
            'SendMessageTimeoutW', '${If} $StableLegacyUpgrade == 1',
            'StrCmp $R7 0 stable_close_wait_for_exit', 'StrCmp $R7 "error" stable_close_wait_for_exit',
            'StrCmp $R7 0 preview_close_release', 'stable_close_wait_for_exit:', 'preview_close_wait:',
            'WaitForSingleObject(p r3, i 0)', 'StrCmp $4 0 stable_close_exited', 'StrCmp $4 258 0 preview_close_release',
            'IntCmpU $7 ${PREVIEW_CLOSE_TIMEOUT_MS} preview_close_release 0 preview_close_release',
            'Goto preview_close_wait', 'stable_close_exited:', 'CloseHandle(p r3)', 'Goto preview_close_done',
            'preview_close_release:', 'preview_close_pending:'
        ))
        'Close, verify and stage exact predecessor overlaps while the launcher is withheld' = (Test-Order $install @(
            'Call CloseInstalledPreviewForUpdate', 'Call CheckInstalledPreviewFiles', 'Call CheckPreviewRetirementOwner',
            '${If} $StablePayloadUpgrade == 1', 'Push "${APP_EXE}"', 'Push "${STABLE_PREVIOUS_WINUI_APP_SHA256}|${PREVIOUS_APP_SHA256}|',
            'Call RetirePreviewInstalledFile', 'StrCpy $PreviewHoldExecutable 1', 'Call PublishPreviewStagedFile',
            '${If} $StablePayloadUpgrade == 1',
            '!include "${LEGACY_OVERLAP_INCLUDE}"', '!define PREVIEW_FILE_CHECK "PublishPreviewStagedFile"'
        ))
        'Reject a predecessor file still present at a replacement path' = (Test-Order $publisher @(
            'publish_file_exists:', 'StrCmp $PreviewDestinationOwned 1 0 publish_file_failed',
            'StrCmp $StablePayloadUpgrade 1 publish_file_failed', 'Call BackUpStableReinstallFile',
            'StrCmp $StableOriginalMoved 1 0 publish_file_failed', 'publish_staged:', 'Rename "$2" "$1"'
        ))
        'Limit reinstall compatibility to the five public packaging paths for the published 0.7.0 launcher' = (
            (Test-Order $reinstall @('Call ReadStableStagedSHA256', 'StrCmp $3 "" stable_reinstall_done',
                '!if "${APP_VERSION}" == "0.7.0"',
                '!if "${APP_SHA256}" == "3A6676711A8DCB47997BEC3F2899894D042365127196AFFFDF683204DB9C0A41"',
                '${Switch} $0', '${EndSwitch}', '!endif', '!endif', 'Push "$0"', 'Push "$3"',
                'Call RetirePreviewInstalledFile')) -and
            ($reinstallPaths -join ',') -ceq 'BUILD-SOURCE.json,SHA256SUMS.txt,SIGNATURES.json,SOURCE.json,Uninstall.exe' -and
            [regex]::Matches($reinstall, '(?m)^\s*StrCpy \$3 "\$3\|[A-F0-9]{64}\|[A-F0-9]{64}"\s*$').Count -eq 5 -and
            !$reinstall.Contains('${Default}')
        )
        'Bind previous-file identity and verify no alternate streams before moving' = (Test-Order $retire @(
            'CreateFileW(w r1, i 0x80010000, i 1', 'StrCmp $6 0 0 retirement_free_stream_info',
            'CompareStringOrdinal', 'Call ReadPreviewRetiredSHA256', 'retirement_hash_match:',
            'StrCmp $4 $5 retirement_backup_file', 'SetFileInformationByHandle'
        ))
        'Roll back only the exact file installed by Setup and retain previous backup on conflict' = (Test-Order $restore @(
            'StrCpy $PreviewBackupRoot "$PreviewStageRoot"', 'Push "$5"', 'Call RetirePreviewInstalledFile',
            'StrCmp $StableOriginalMoved 1 0 restore_file_failed', 'Rename "$3" "$1"',
            'restore_file_failed:', 'StrCpy $PreviewRollbackFailed 1'
        ))
        'Verify installed version and path before uninstaller file preflight' = (
            (Test-Order $uninstall @('Call un.VerifyStableUninstallOwnership', 'Call un.CheckInstalledPreviewFiles',
                '!include "${PAYLOAD_UNINSTALL_INCLUDE}"')) -and
            (Test-Order $owned @('Push "${ARP_KEY}"', 'Call un.PreviewRegistrationOwner', 'StrCmp $0 "ours"',
                'Push "DisplayVersion"', 'StrCmpS $1 "${APP_VERSION}"', 'Call un.ReadPreviewRetiredSHA256',
                'StrCmp $4 "${APP_SHA256}"'))
        )
        'Only stable uninstall preflight retries verified sharing violations within its phase deadline' = (
            $Text -match '(?m)^!define STABLE_UNINSTALL_RETRY_BUDGET_MS 6000\r?$' -and
            $Text -match '(?m)^!define STABLE_UNINSTALL_RETRY_POLL_MS 200\r?$' -and
            $Text.Contains('!insertmacro DefinePreviewFileCheck "" "0"') -and
            $Text -match '(?m)^!ifdef SNIP_STUDIO_STABLE\r?\n  !insertmacro DefinePreviewFileCheck "un\." "1"\r?\n!else\r?\n  !insertmacro DefinePreviewFileCheck "un\." "0"' -and
            (Test-Order $uninstall @('GetTickCount()', 'StrCpy $StableUninstallRetryStarted $0',
                'Call un.VerifyStableUninstallOwnership', 'Call un.CheckInstalledPreviewFiles',
                '!include "${PAYLOAD_UNINSTALL_INCLUDE}"')) -and
            (Test-Order $retry @('GetTickCount()', 'IntOp $0 $0 - $StableUninstallRetryStarted',
                'IntCmpU $0 ${STABLE_UNINSTALL_RETRY_BUDGET_MS} sharing_retry_done 0 sharing_retry_done',
                'IntOp $0 ${STABLE_UNINSTALL_RETRY_BUDGET_MS} - $0', 'Sleep $0', 'GetTickCount()',
                'IntCmpU $0 ${STABLE_UNINSTALL_RETRY_BUDGET_MS} sharing_retry_done 0 sharing_retry_done',
                'StrCpy $1 1')) -and
            (Test-Order $fileProbe @('retry_available:', 'Call ${Prefix}IsSafePreviewPath',
                'CreateFileW(w r0, i 0x80010000, i 1, p 0, i 3, i 0x00200000, p 0) p.r1 ?e', 'Pop $2',
                'StrCmp $1 -1 0 preflight_probe_failed', 'StrCmp $2 32 0 preflight_probe_failed',
                'Call un.WaitForStableUninstallRetry', 'StrCmp $1 1 retry_available', 'SetErrorLevel 2', 'Abort')) -and
            (Test-Order $owned @('stable_uninstall_verify_owner:', 'Push "${APP_KEY}"', 'Push "${ARP_KEY}"',
                'Push "DisplayVersion"', 'Call un.IsSafePreviewPath', 'CreateFileW', 'Pop $3',
                'StrCmp $3 32 0 stable_uninstall_launcher_open_failed',
                'Call un.WaitForStableUninstallRetry', 'StrCmp $1 1 stable_uninstall_verify_owner'))
        )
        'Uninstall deletes only matching manifest bytes through the checked handle' = (Test-Order $remove @(
            'Call un.IsSafePreviewPath', 'StrCmp $2 1 0 stable_remove_failed',
            'CreateFileW(w r1, i 0x80010000, i 1, p 0, i 3, i 0x00200000, p 0)',
            'IntOp $5 $5 & 0x410', 'StrCmp $5 0 0 stable_remove_free_kept',
            'StrCmp $6 0 0 stable_remove_free_kept', 'StrCmp $7 14 0 stable_remove_free_kept',
            'CompareStringOrdinal', 'StrCmp $5 2 0 stable_remove_free_kept', 'Call un.ReadPreviewRetiredSHA256',
            'StrCmp $5 "" stable_remove_free_failed', 'StrCmp $5 "$R0" 0 stable_remove_free_kept',
            'SetFileInformationByHandle(p r3, i 4, p r4, i 1)', 'stable_remove_kept:'
        ))
        'Stable payload cleanup retries transient errors then stops before dropping ownership' = (
            (Test-Order $uninstall @('Call un.CheckInstalledPreviewFiles', 'GetTickCount()',
                'StrCpy $StableUninstallRetryStarted $0', '!include "${PAYLOAD_UNINSTALL_INCLUDE}"',
                'Call un.RemoveOwnedPreviewRegistration', 'Call un.RemoveStableUninstaller')) -and
            $removeMacro.Contains('Call un.RemoveStablePayloadFile') -and
            -not $remove.Contains('$StableUninstallRetryStarted') -and
            (Test-Order $remove @('CreateFileW(w r1, i 0x80010000, i 1', 'Pop $2',
                'StrCmp $3 -1 stable_remove_open_failed', 'SetFileInformationByHandle(p r3, i 4, p r4, i 1) i.r5 ?e',
                'Pop $2', 'StrCmp $5 1 0 stable_remove_free_native_failed', 'stable_remove_free_native_failed:',
                'System::Free $4', 'CloseHandle(p r3)', 'Goto stable_remove_native_failed',
                'stable_remove_open_failed:', 'StrCmp $2 2 stable_remove_done', 'StrCmp $2 3 stable_remove_done',
                'stable_remove_native_failed:', 'StrCmp $2 5 stable_remove_wait', 'StrCmp $2 32 stable_remove_wait',
                'StrCmp $2 33 stable_remove_wait', 'StrCmp $2 303 stable_remove_wait', 'StrCmp $2 1224 stable_remove_wait',
                'Goto stable_remove_failed', 'stable_remove_wait:', 'Call un.WaitForStableUninstallRetry',
                'StrCmp $7 1 0 stable_remove_failed', 'StrCmp $9 "verify" stable_remove_verify stable_remove_retry',
                'stable_remove_failed:', 'DetailPrint "$8"', 'Call un.AbortPreviewCleanup')) -and
            (Test-Order $abortCleanup @('SetErrorLevel 2', 'Abort'))
        )
        'Stable payload cleanup checks absence after closing the delete handle' = (Test-Order $remove @(
            'SetFileInformationByHandle(p r3, i 4, p r4, i 1) i.r5 ?e', 'StrCmp $5 1 0 stable_remove_free_native_failed',
            'CloseHandle(p r3) i.r5 ?e', 'StrCmp $5 1 0 stable_remove_failed', 'StrCpy $9 "verify"',
            'stable_remove_verify:', 'GetFileAttributesW(w r1) i.r5 ?e', 'Pop $2',
            'StrCmp $5 -1 stable_remove_verify_missing', 'Goto stable_remove_wait', 'stable_remove_verify_missing:',
            'StrCmp $2 2 stable_remove_done', 'StrCmp $2 3 stable_remove_done', 'Goto stable_remove_native_failed'
        ))
        'Allow a self-removal retry only when both keys and the launcher are missing' = (Test-Order $owned @(
            'Push "${APP_KEY}"', 'Call un.PreviewRegistrationOwner', 'Pop $2',
            'Push "${ARP_KEY}"', 'Call un.PreviewRegistrationOwner', 'StrCmp $0 "ours" stable_uninstall_registered',
            'StrCmp $0 "absent" 0 stable_uninstall_wrong_release', 'StrCmp $2 "absent" 0 stable_uninstall_wrong_release',
            'StrCpy $0 "$INSTDIR\${APP_EXE}"', 'Call un.IsSafePreviewPath', 'StrCmp $1 1 0 stable_uninstall_wrong_release',
            'GetFileAttributesW', 'StrCmp $1 -1 0 stable_uninstall_wrong_release',
            'StrCmp $3 2 0 stable_uninstall_wrong_release', 'Push "self-only"', 'Return', 'stable_uninstall_registered:'
        ))
        'Retry removes only the uninstaller and leaves the installation directory and other files alone' = (
            $uninstall -match '(?m)^    \$\{If\} \$0 == "self-only"\r?\n      Call un\.RemoveStableUninstaller\r?\n      SetErrorLevel 0\r?\n      Return\r?\n    \$\{EndIf\}$' -and
            (Test-Order $uninstall @('Call un.VerifyStableUninstallOwnership', '${If} $0 == "self-only"',
                'Call un.RemoveStableUninstaller', 'Return', 'Call un.CheckInstalledPreviewFiles'))
        )
        'Remove only matching uninstaller bytes and confirm the installed copy disappeared' = (Test-Order $removeSelf @(
            'StrCpy $0 "$EXEPATH"', 'CreateFileW(w r0, i 0x80000000, i 1', 'Call un.ReadPreviewRetiredSHA256',
            'StrCmp $2 "" stable_self_not_removed', 'Push "Uninstall.exe"', 'Push "$2"', 'Call un.RemoveStablePayloadFile',
            'StrCpy $0 "$INSTDIR\Uninstall.exe"', 'GetFileAttributesW', 'StrCmp $1 -1 0 stable_self_not_removed',
            'StrCmp $2 2 stable_self_removed', 'StrCmp $2 3 stable_self_removed', 'Call un.AbortPreviewCleanup'
        ))
        'Use verified terminal self-removal after ordinary registration cleanup' = (Test-Order $uninstall @(
            'shortcuts_done:', 'Push "${APP_KEY}"', 'Call un.RemoveOwnedPreviewRegistration',
            'Push "${ARP_KEY}"', 'Call un.RemoveOwnedPreviewRegistration', '!ifdef SNIP_STUDIO_STABLE',
            'Call un.RemoveStableUninstaller', '!else', 'Call un.RemoveCheckedPreviewFile', 'RMDir "$INSTDIR"'
        ))
        'Only remove legacy Open With entries owned by this installation' = (Test-Order $openWith @(
            'Call un.ReadCheckedPreviewString', 'StrCmp $1 ''$\"$INSTDIR\${APP_EXE}$\" $\"%1$\"'' 0 stable_image_registration_done',
            'DeleteRegValue HKCU "Software\Classes\.png\OpenWithProgids" "AutomationForge.SnipStudio.Image"'
        ))
        'Keep the new stable launcher staged until registration succeeds' = (Test-Order $install @(
            '!ifndef SNIP_STUDIO_STABLE', 'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile',
            'Call WriteStableRegistration', 'IfErrors preview_registration_failed',
            'Push "${APP_EXE}"', 'Call PublishPreviewStagedFile', 'Call DiscardPreviewStage'
        ))
        'Snapshot the exact write set before moving installed files' = (
            (Test-Order $install @('Call CheckPreviewRetirementOwner', 'Call PrepareStableRegistration',
                'Call RetirePreviewInstalledFile', 'Call PublishPreviewStagedFile')) -and
            (Test-Order $prepareRegistration @('!insertmacro StableRegistrationValues CaptureStableRegistrationValue',
                'CreateShortcut "$PreviewStageRoot\.setup-start.lnk"', 'CreateShortcut "$PreviewStageRoot\.setup-remove.lnk"')) -and
            $writeRegistration.Contains('!insertmacro StableRegistrationValues WriteStableRegistrationValue') -and
            $Text.Contains('!insertmacro StableRegistrationValues RestoreStableRegistrationValue')
        )
        'Keep existing shortcuts and fail before overwriting an arriving link' = (
            (Test-Order (Get-InstallerBlock $Text 'Function CreateMissingStableLink' 'FunctionEnd') @(
                'stable_link_missing:', 'CopyFileW(w r1, w r0, i 1)'
            )) -and
            (Test-Order (Get-InstallerBlock $Text 'Function RollBackStableRegistration' 'FunctionEnd') @(
                '${If} $StableStartLinkCreated == 2', 'Push "$StableStartLinkSHA256"', 'Call RemoveCreatedStableLink',
                '${If} $StableRemoveLinkCreated == 2', 'Push "$StableRemoveLinkSHA256"', 'Call RemoveCreatedStableLink'
            ))
        )
        'Restore only verified Setup registry writes using the exact prior data' = (Test-Order $restoreValue @(
            'RegQueryValueExW', 'StrCmp $R4 $R3', 'StrCmp $R5 $R2',
            'RtlCompareMemory', 'StrCmp $R7 $R5 0 stable_restore_value_free', 'RegSetValueExW', 'RegDeleteValueW'
        ))
        'Verify originally absent registration keys without deleting external data' = (
            (Test-Order $restoreAbsentKey @('DeleteRegKey /ifempty HKCU "$0"',
                'RegOpenKeyExW(p 0x80000001, w r0, i 0, i 0x0101, *p 0 r1) i.r2',
                'StrCmp $2 2 stable_restore_key_absent', 'StrCmp $2 0 0 stable_restore_key_failed',
                'RegCloseKey(p r1)', 'stable_restore_key_failed:', 'StrCpy $StableRegistrationRecovered 0',
                'stable_restore_key_absent:')) -and
            (Test-Order $rollbackRegistration @('!insertmacro StableRegistrationValues RestoreStableRegistrationValue',
                'System::Call ''*$StableRegistryBackup(i .r0)''', '${If} $0 == 0',
                'Push "${APP_KEY}"', 'Call RestoreAbsentStableRegistryKey', '${EndIf}',
                'IntOp $0 $StableRegistryBackup + 16', 'System::Call ''*$0(i .r0)''', '${If} $0 == 0',
                'Push "${ARP_KEY}"', 'Call RestoreAbsentStableRegistryKey', '${EndIf}'))
        )
        'Require registration reversal before restoring the old launcher' = (
            (Test-Order $abortRegistration @('Call RollBackStableRegistration',
                'StrCmp $StableRegistrationRecovered 1 stable_restore_original_files',
                'Keep the transaction files', 'Abort', 'stable_restore_original_files:',
                'Call RollBackPreviewDeployment')) -and
            (Test-Order $publisher @('publish_file_failed:', 'StrCmp $StableRegistrationActive 1 0 +2',
                'Call AbortStableRegistration', 'Call RollBackPreviewDeployment'))
        )
    }
    @($checks.GetEnumerator() | Where-Object { !$_.Value } | ForEach-Object Key)
}

$failures = @(Get-PolicyFailures $source)
if ($failures.Count) { throw "Stable installer policy failed: $($failures -join '; ')" }

$mutations = @{
    'Function .onInstSuccess' = 'Function .onInstFailed'
    '!define STABLE_UNINSTALL_RETRY_BUDGET_MS 6000' = '!define STABLE_UNINSTALL_RETRY_BUDGET_MS 60000'
    '!insertmacro DefinePreviewFileCheck "" "0"' = '!insertmacro DefinePreviewFileCheck "" "1"'
    'StrCmp $2 32 0 preflight_probe_failed' = 'StrCmp $2 5 0 preflight_probe_failed'
    'StrCmp $3 32 0 stable_uninstall_launcher_open_failed' = 'StrCmp $3 5 0 stable_uninstall_launcher_open_failed'
    'StrCmp $1 1 stable_uninstall_verify_owner' = 'StrCmp $1 1 stable_uninstall_owned'
    'StrCpy $StableUninstallRetryStarted $0' = 'StrCpy $StableUninstallRetryStarted 0'
    '${IfNot} ${IsNativeAMD64}' = '${IfNot} ${RunningX64}'
    'Call NormalizePreviewDestinationPath' = 'GetFullPathName $0 "$0"'
    'StrCmp $0 $INSTDIR destination_registered_path_done' = 'Goto destination_registered_path_done'
    '0 destination_owner_free ; stable 0.6.21' = '0 destination_owner_verified ; stable 0.6.21'
    '!define STABLE_PREVIOUS_WINUI_071_APP_SHA256 "546DD80132EB0D291813DA96AD2C78B205334DC41C9FE9B7BBE156620446DC51"' = '!define STABLE_PREVIOUS_WINUI_071_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_071_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_071_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_071_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_075_APP_SHA256 "1926EC89DBA8A88E6374E26BEF45AC027D9D7827265EAB044C0B2D33B921ABCA"' = '!define STABLE_PREVIOUS_WINUI_075_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_075_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256 "D7F2E9C57AAE5D02BAA33894E458093A2BB3CE23103F78007F08988CDAEBC173"' = '!define STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_075_REFRESH_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256 "84BA5D9893CDCF618C554CF8EE35C76B357392468360696948A3E6C7102327B6"' = '!define STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_075_PUBLIC_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256 "66C3B70313DAD23FBA804DC98867184B6FF77BACA9E8E40D91AC24ACFA909C18"' = '!define STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_076_PUBLIC_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256 "B4B9AD6CF3FA7C172933F2C5360660E39590AA27DECB76804DB43A97D48AA226"' = '!define STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_077_PUBLIC_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256 "A1CE31B5ADBE002494B545395DBD49C3DE006566A0254A3AAFE7011D506CDDC7"' = '!define STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_078_PUBLIC_APP_SHA256}' = ''
    '!define STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256 "92B5C47143261CF345AE71D448CF4CF0947EF13FA84771820D6610CC20676441"' = '!define STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256 "*"'
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256}" destination_owner_verified_legacy'
    '|${STABLE_PREVIOUS_WINUI_079_PUBLIC_APP_SHA256}' = ''
    'StrCmp $5 "${STABLE_PREVIOUS_WINUI_APP_SHA256}" destination_owner_verified_upgrade' = 'StrCmp $5 "${STABLE_PREVIOUS_WINUI_APP_SHA256}" destination_owner_verified_legacy'
    '!define STABLE_PREVIOUS_WINUI_APP_SHA256 "3A6676711A8DCB47997BEC3F2899894D042365127196AFFFDF683204DB9C0A41"' = '!define STABLE_PREVIOUS_WINUI_APP_SHA256 "*"'
    '"${STABLE_PREVIOUS_WINUI_APP_SHA256}|${PREVIOUS_APP_SHA256}|' = '"${PREVIOUS_APP_SHA256}|'
    'StrCpy $StablePayloadUpgrade 1' = 'StrCpy $StablePayloadUpgrade 0'
    '/SD IDNO IDYES stable_exit_confirmed' = '/SD IDYES IDYES stable_exit_confirmed'
    'FindWindowExW(p -3, p r0, p 0, w r1)' = 'FindWindowExW(p -3, p r0, p 0, p 0)'
    'StrCmp $4 1168 preview_find_done preview_find_uncertain' = 'Goto preview_find_done'
    '    StrCpy $PreviewCloseStarted $7' = '    ; leave the deadline measured from before Yes'
    'StrCmp $R7 0 stable_close_wait_for_exit' = 'StrCmp $R7 0 preview_close_release'
    'StrCmp $4 0 stable_close_exited' = 'StrCmp $4 0 preview_close_again'
    'StrCmp $StablePayloadUpgrade 1 publish_file_failed' = 'StrCmp $StablePayloadUpgrade 1 publish_staged'
    '!if "${APP_VERSION}" == "0.7.0"' = '!if 1'
    '${Case} "Uninstall.exe"' = '${Case} "user-settings.json"'
    'StrCpy $3 "$3|C8FE331DFFB6DD76C58FE3AD020D1AF8F2982C1630B1DFE81D54FA1DF4071DF3|39DB8FA39AB40FF9D267A1E31A646C87A731D7703352D71317BD09B309C20ED8"' = 'StrCpy $3 "$3|*"'
    'StrCmp $4 $5 retirement_backup_file' = 'Goto retirement_backup_file'
    'StrCmp $5 "$R0" 0 stable_remove_free_kept' = 'StrCmp $5 "$R0" 0 stable_remove_done'
    'StrCmp $3 -1 stable_remove_open_failed' = 'StrCmp $3 -1 stable_remove_kept'
    'SetFileInformationByHandle(p r3, i 4, p r4, i 1) i.r5 ?e' = 'SetFileInformationByHandle(p r3, i 4, p r4, i 1) i.r5'
    'StrCmp $5 -1 stable_remove_verify_missing' = 'StrCmp $5 -1 stable_remove_done'
    'StrCmp $7 1 0 stable_remove_failed' = 'StrCmp $7 1 0 stable_remove_kept'
    'DetailPrint "$8"' = 'Return'
    'StrCmp $0 "absent" 0 stable_uninstall_wrong_release' = 'Goto stable_uninstall_registered'
    'StrCmp $2 "absent" 0 stable_uninstall_wrong_release' = 'StrCpy $2 "absent"'
    'StrCmp $3 2 0 stable_uninstall_wrong_release' = 'StrCpy $3 2'
    '      SetErrorLevel 0' = '      RMDir "$INSTDIR"'
    'StrCpy $0 "$EXEPATH"' = 'StrCpy $0 "$INSTDIR\Uninstall.exe"'
    'StrCmp $2 "" stable_self_not_removed' = 'StrCpy $2 ""'
    'StrCmp $1 -1 0 stable_self_not_removed' = 'Goto stable_self_removed'
    'CopyFileW(w r1, w r0, i 1)' = 'CopyFileW(w r1, w r0, i 0)'
    'StrCmp $R7 $R5 0 stable_restore_value_free' = 'Goto stable_restore_value_write'
    'DeleteRegKey /ifempty HKCU "$0"' = 'DeleteRegKey HKCU "$0"'
    'StrCmp $2 2 stable_restore_key_absent' = 'Goto stable_restore_key_absent'
    'StrCmp $StableRegistrationRecovered 1 stable_restore_original_files' = 'Goto stable_restore_original_files'
}
foreach ($before in $mutations.Keys) {
    $mutated = $source.Replace($before, $mutations[$before])
    if ($mutated -eq $source -or @(Get-PolicyFailures $mutated).Count -eq 0) {
        throw "Stable installer policy failed to reject mutation: $before"
    }
}

"PASS: 37 stable installer source-policy checks and $($mutations.Count) negative mutations. No native execution."
