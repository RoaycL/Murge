Unicode true
RequestExecutionLevel admin
ManifestDPIAware true
SetCompressor /SOLID lzma
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "${PAYLOAD}"
!ifdef SIGNING_THUMBPRINT
  ; Sign the finished uninstaller before NSIS embeds it in the installer.
  !uninstfinalize 'signtool.exe sign /fd SHA256 /sha1 ${SIGNING_THUMBPRINT} "%1"' = 0
!endif
!define MANUPRODUCTKEY "Software\${PUBLISHER}\${PRODUCTNAME}"
!define UNINSTALLKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCTNAME}"
!define NOTIFICATIONKEY "Software\Classes\AppUserModelId\${BUNDLEID}"
!define MUI_ICON "${ICONFILE}"
!define MUI_UNICON "${ICONFILE}"
Name "${PRODUCTNAME}"
OutFile "${SETUP}"
InstallDir "$PROGRAMFILES64\${PRODUCTNAME}"
ShowInstDetails show
ShowUninstDetails show
Var UpdateMode
Var Relaunch
Var PassiveMode
Var ExistingInstall

!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipDirectoryPage
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE ValidateDirectoryPage
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchAsUser
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipPassiveFinish
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

; The user may have just clicked Restart in the app. Give shutdown time
; to restore the proxy and stop the core. Never force-kill a running client.
!macro CheckIfAppIsRunning Binary Product
  checkRunning:
    nsExec::ExecToStack /TIMEOUT=25000 '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "Get-Process -Name ${MAINBINARYNAME} -ErrorAction SilentlyContinue | Wait-Process -Timeout 15 -ErrorAction SilentlyContinue; if (Get-Process -Name ${MAINBINARYNAME} -ErrorAction SilentlyContinue) { exit 1 }; exit 0"'
    Pop $R0
    Pop $R1
    StrCmp $R0 0 appClosed
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Please exit ${Product} and retry. 请退出 ${Product} 后重试。" /SD IDCANCEL IDRETRY checkRunning
    SetErrorLevel 1618
    Abort
  appClosed:
!macroend
!include "${HOOKS}"

!macro InitContext
  SetRegView 64
  SetShellVarContext all
  StrCpy $UpdateMode 0
  StrCpy $PassiveMode 0
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/UPDATE" $R1
  ${IfNot} ${Errors}
    StrCpy $UpdateMode 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/P" $R1
  ${IfNot} ${Errors}
    StrCpy $PassiveMode 1
    SetAutoClose true
  ${EndIf}
  ClearErrors
!macroend

Function LaunchAsUser
  Exec '"$WINDIR\explorer.exe" "$INSTDIR\${MAINBINARYNAME}.exe"'
FunctionEnd

Function SkipPassiveFinish
  StrCmp $PassiveMode 1 0 +2
    Abort
FunctionEnd

; Accept a destination only when no unprivileged principal can replace what the
; privileged TUN service trusts there. Program Files is protected already. Any
; other directory must be on a local NTFS volume, contain no reparse points,
; and sit under ancestors that only SYSTEM/Administrators/TrustedInstaller own
; and can delete from; the directory itself is locked down by HardenInstallDir.
; In: $R9 = full path. Out: $R8 = "" when accepted, otherwise a message.
!define MURGE_TRUSTED_SIDS "^S-1-5-(18|32-544|80-956008885-3418522649-1831038044-1853292631-2271478464)$$"
Function CheckInstallDir
  StrCpy $R8 ""
  StrLen $5 "$PROGRAMFILES64\"
  StrCpy $6 "$R9" $5
  StrCmp $6 "$PROGRAMFILES64\" checkReparse
  StrCpy $6 "$R9" 1 1
  StrCmp $6 ":" 0 badVolume
  StrCpy $6 "$R9" 1 2
  StrCmp $6 "\" 0 badVolume
  StrLen $5 "$R9"
  IntCmp $5 3 badVolume badVolume
  StrCpy $6 "$R9" 3
  System::Call 'kernel32::GetDriveTypeW(w r6) i.r7'
  IntCmp $7 3 0 badVolume badVolume
  System::Call 'kernel32::GetVolumeInformationW(w r6, i 0, i 0, i 0, i 0, i 0, w .r7, i ${NSIS_MAX_STRLEN}) i.r5'
  StrCmp $7 "NTFS" 0 badVolume
  checkReparse:
    StrCpy $6 "$R9"
  reparseLoop:
    System::Call 'kernel32::GetFileAttributesW(w r6) i.r7'
    IntCmp $7 -1 reparseNext
    IntOp $7 $7 & 0x400
    IntCmp $7 0 0 badReparse badReparse
  reparseNext:
    ${GetParent} "$6" $6
    StrLen $5 "$6"
    IntCmp $5 2 reparseDone reparseDone
    Goto reparseLoop
  reparseDone:
  StrLen $5 "$PROGRAMFILES64\"
  StrCpy $6 "$R9" $5
  StrCmp $6 "$PROGRAMFILES64\" accepted
  System::Call 'kernel32::SetEnvironmentVariableW(w "MURGE_INSTALL_DIR", w R9) i.r5'
  nsExec::ExecToStack '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$$p=$$env:MURGE_INSTALL_DIR;$$t=$\'${MURGE_TRUSTED_SIDS}$\';if((gci -LiteralPath $$p -Force -EA 0) -and !(Test-Path -LiteralPath (Join-Path $$p $\'${MAINBINARYNAME}.exe$\'))){exit 9};$$c=Split-Path $$p;if(!$$c -or !(Test-Path -LiteralPath $$c)){exit 5};while($$c){$$a=Get-Acl -LiteralPath $$c;if($$a.GetOwner([Security.Principal.SecurityIdentifier]).Value -notmatch $$t){exit 3};$$m=0x100C0040;if($$c.Length -gt 3){$$m+=0x10000};foreach($$e in $$a.GetAccessRules(1,1,[Security.Principal.SecurityIdentifier])){if(!$$e.AccessControlType -and !($$e.PropagationFlags -band 2) -and $$e.IdentityReference.Value -notmatch $$t -and ([int]$$e.FileSystemRights -band $$m)){exit 4}};$$c=Split-Path $$c};exit 0"'
  Pop $5
  Pop $6
  StrCmp $5 0 accepted
  StrCmp $5 9 notEmpty
  StrCmp $5 5 noParent
  StrCpy $R8 "Other users can modify or rename a parent folder of $R9. Choose a folder directly on a drive root, such as D:\${PRODUCTNAME}, or under Program Files.$\r$\n$R9 的上级文件夹可被普通用户修改或改名。请直接放在盘符根目录下（例如 D:\${PRODUCTNAME}）或 Program Files 中。"
  Return
  notEmpty:
    StrCpy $R8 "$R9 is not empty. Choose an empty or new folder.$\r$\n$R9 不是空文件夹，请选择空文件夹或新文件夹。"
    Return
  noParent:
    StrCpy $R8 "The parent folder of $R9 does not exist. Choose a folder directly on a drive root, such as D:\${PRODUCTNAME}.$\r$\n$R9 的上级文件夹不存在。请直接放在盘符根目录下，例如 D:\${PRODUCTNAME}。"
    Return
  badVolume:
    StrCpy $R8 "$R9 must be a folder on a local NTFS drive (not a drive root, removable, network or exFAT/FAT drive).$\r$\n$R9 必须位于本地 NTFS 磁盘上的文件夹中（不能是盘符根目录、移动硬盘、网络位置或 exFAT/FAT 分区）。"
    Return
  badReparse:
    StrCpy $R8 "$R9 contains a link or junction. Choose a regular folder.$\r$\n$R9 的路径中包含链接或目录联接，请选择普通文件夹。"
    Return
  accepted:
FunctionEnd

; Outside Program Files, give the directory a protected ACL owned by
; Administrators: SYSTEM and Administrators full control, Users read and
; execute, nothing inherited from the user-writable drive root. The directory
; is closed first, then ownership is taken, then children inherit from it.
Function HardenInstallDir
  StrLen $5 "$PROGRAMFILES64\"
  StrCpy $6 "$INSTDIR" $5
  StrCmp $6 "$PROGRAMFILES64\" done
  CreateDirectory "$INSTDIR"
  DetailPrint "Restricting write access to $INSTDIR..."
  nsExec::ExecToStack '"$SYSDIR\icacls.exe" "$INSTDIR" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX /Q'
  Pop $5
  Pop $6
  StrCmp $5 0 0 failed
  nsExec::ExecToStack '"$SYSDIR\icacls.exe" "$INSTDIR" /setowner *S-1-5-32-544 /T /C /Q'
  Pop $5
  Pop $6
  StrCmp $5 0 0 failed
  ; Fail if an explicit entry from an older ACL still lets someone else write.
  System::Call 'kernel32::SetEnvironmentVariableW(w "MURGE_INSTALL_DIR", t "$INSTDIR") i.r5'
  nsExec::ExecToStack '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$$t=$\'${MURGE_TRUSTED_SIDS}$\';$$a=Get-Acl -LiteralPath $$env:MURGE_INSTALL_DIR;if($$a.GetOwner([Security.Principal.SecurityIdentifier]).Value -notmatch $$t){exit 3};foreach($$e in $$a.GetAccessRules(1,1,[Security.Principal.SecurityIdentifier])){if(!$$e.AccessControlType -and $$e.IdentityReference.Value -notmatch $$t -and ([int]$$e.FileSystemRights -band 0x500D0156)){exit 4}};exit 0"'
  Pop $5
  Pop $6
  StrCmp $5 0 0 failed
  ; Children inherit from the directory; an empty directory has none.
  FindFirst $7 $8 "$INSTDIR\*"
  childLoop:
    StrCmp $8 "" noChildren
    StrCmp $8 "." nextChild
    StrCmp $8 ".." nextChild
    FindClose $7
    nsExec::ExecToStack '"$SYSDIR\icacls.exe" "$INSTDIR\*" /reset /T /C /Q'
    Pop $5
    Pop $6
    StrCmp $5 0 done failed
  nextChild:
    FindNext $7 $8
    Goto childLoop
  noChildren:
    FindClose $7
    Goto done
  failed:
    DetailPrint "access restriction exit code $5: $6"
    MessageBox MB_ICONSTOP|MB_OK "Could not restrict write access to $INSTDIR (exit code $5). Choose another folder and retry.$\r$\n无法限制 $INSTDIR 的写入权限（退出码 $5）。请换一个目录后重试。" /SD IDOK
    SetErrorLevel 1603
    Quit
  done:
FunctionEnd

; Updates stay where the registered installation is, after CheckInstallDir
; accepts it, so no second copy is left behind. A registered copy that fails
; the check (for example under a user-writable parent) can be uninstalled
; with its own uninstaller; user data lives in %APPDATA% and is kept, and the
; old uninstaller saves the auto-start intent for the new install.
Function ResolveInstallDir
  StrCpy $ExistingInstall 0
  ReadRegStr $0 HKLM "${MANUPRODUCTKEY}" ""
  ${If} $0 == ""
    ReadRegStr $0 HKLM "${UNINSTALLKEY}" "InstallLocation"
  ${EndIf}
  StrCmp $0 "" done
  GetFullPathName $1 "$0"
  StrCmp $1 "" done
  ; A registration without its files is stale: install as new.
  IfFileExists "$1\${MAINBINARYNAME}.exe" 0 done
  StrCpy $R9 "$1"
  Call CheckInstallDir
  StrCmp $R8 "" 0 unsupported
  StrCpy $INSTDIR "$1"
  StrCpy $ExistingInstall 1
  Goto done
  unsupported:
    IfFileExists "$1\uninstall.exe" 0 refuse
    MessageBox MB_ICONQUESTION|MB_YESNO "The existing installation at $1 cannot be updated in place:$\r$\n$R8$\r$\n$\r$\nUninstall it and choose a new location? Profiles and settings are kept.$\r$\n旧版安装位置 $1 无法原地升级。是否卸载旧版并重新选择安装位置？配置和设置会保留。" /SD IDNO IDNO refuse
    !insertmacro CheckIfAppIsRunning "${MAINBINARYNAME}.exe" "${PRODUCTNAME}"
    ExecWait '"$1\uninstall.exe" /S _?=$1' $2
    ; With _?= the uninstaller runs in place and cannot delete itself.
    Delete "$1\uninstall.exe"
    RMDir "$1"
    IfFileExists "$1\${MAINBINARYNAME}.exe" 0 migrated
      MessageBox MB_ICONSTOP|MB_OK "Could not uninstall the old version at $1 (exit code $2). Uninstall it from Windows Settings and retry.$\r$\n未能卸载 $1 中的旧版（退出码 $2）。请在 Windows 设置的「应用」中卸载旧版后重试。" /SD IDOK
      SetErrorLevel 1603
      Abort
  migrated:
    ; The old uninstaller normally removes these; clear them so the next
    ; update does not resolve to the old directory even if it did not.
    DeleteRegKey HKLM "${MANUPRODUCTKEY}"
    DeleteRegValue HKLM "${UNINSTALLKEY}" "InstallLocation"
    StrCpy $INSTDIR "$PROGRAMFILES64\${PRODUCTNAME}"
    Goto done
  refuse:
    MessageBox MB_ICONSTOP|MB_OK "Existing installation at $1 cannot be updated in place. Back up settings, uninstall the old version and retry.$\r$\n$R8" /SD IDOK
    SetErrorLevel 1603
    Abort
  done:
    ClearErrors
FunctionEnd

Function SkipDirectoryPage
  StrCmp $ExistingInstall 1 0 +2
    Abort
  StrCmp $PassiveMode 1 0 +2
    Abort
FunctionEnd

Function ValidateDirectoryPage
  GetFullPathName $R9 "$INSTDIR"
  StrCmp $R9 "" 0 +2
    StrCpy $R9 "$INSTDIR"
  Call CheckInstallDir
  StrCmp $R8 "" valid
  MessageBox MB_ICONEXCLAMATION|MB_OK "$R8"
  Abort
  valid:
    StrCpy $INSTDIR "$R9"
FunctionEnd

Function .onInit
  !insertmacro InitContext
  ; A silent or passive install skips the directory page: honor /D= only
  ; after the same check the page runs.
  Call ResolveInstallDir
  ${If} $ExistingInstall = 0
    GetFullPathName $R9 "$INSTDIR"
    StrCmp $R9 "" 0 +2
      StrCpy $R9 "$INSTDIR"
    Call CheckInstallDir
    ${If} $R8 != ""
      ${If} ${Silent}
      ${OrIf} $PassiveMode = 1
        MessageBox MB_ICONSTOP|MB_OK "$R8" /SD IDOK
        SetErrorLevel 1603
        Abort
      ${EndIf}
      StrCpy $R9 "$PROGRAMFILES64\${PRODUCTNAME}"
    ${EndIf}
    StrCpy $INSTDIR "$R9"
  ${EndIf}
  ; The helpers above use $R0/$R1, so read the command line again.
  ${GetParameters} $R0
  StrCpy $Relaunch 0
  ClearErrors
  ${GetOptions} $R0 "/R" $R1
  ${IfNot} ${Errors}
    StrCpy $Relaunch 1
  ${EndIf}
  ClearErrors
FunctionEnd

Function un.onInit
  !insertmacro InitContext
FunctionEnd

Section "Install"
  Call HardenInstallDir
  !insertmacro NSIS_HOOK_PREINSTALL
  !insertmacro InstallFiles
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\uninstall.exe"
  WriteRegStr HKLM "${MANUPRODUCTKEY}" "" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALLKEY}" "DisplayName" "${PRODUCTNAME}"
  WriteRegStr HKLM "${UNINSTALLKEY}" "DisplayVersion" "${APPVERSION}"
  WriteRegStr HKLM "${UNINSTALLKEY}" "DisplayIcon" "$INSTDIR\${MAINBINARYNAME}.exe"
  WriteRegStr HKLM "${UNINSTALLKEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "${UNINSTALLKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALLKEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKLM "${UNINSTALLKEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINSTALLKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTALLKEY}" "NoRepair" 1
  WriteRegStr HKLM "${NOTIFICATIONKEY}" "DisplayName" "${PRODUCTNAME}"
  WriteRegStr HKLM "${NOTIFICATIONKEY}" "IconUri" "$INSTDIR\${MAINBINARYNAME}.exe"
  CreateShortCut "$SMPROGRAMS\${PRODUCTNAME}.lnk" "$INSTDIR\${MAINBINARYNAME}.exe"
  ${If} $UpdateMode = 0
    CreateShortCut "$DESKTOP\${PRODUCTNAME}.lnk" "$INSTDIR\${MAINBINARYNAME}.exe"
  ${EndIf}
  SetErrorLevel 0
  !insertmacro NSIS_HOOK_POSTINSTALL
  GetErrorLevel $R0
  ${If} $R0 != 0
    SetAutoClose false
    Return
  ${EndIf}
  ${If} $Relaunch = 1
    Call LaunchAsUser
  ${EndIf}
SectionEnd

Section "Uninstall"
  !insertmacro NSIS_HOOK_PREUNINSTALL
  SetShellVarContext all
  Delete "$SMPROGRAMS\${PRODUCTNAME}.lnk"
  Delete "$DESKTOP\${PRODUCTNAME}.lnk"
  DeleteRegKey HKLM "${NOTIFICATIONKEY}"
  DeleteRegKey HKLM "${UNINSTALLKEY}"
  DeleteRegKey HKLM "${MANUPRODUCTKEY}"
  ; Only remove a per-user association owned by this installation.
  ReadRegDWORD $0 HKCU "Software\Classes\murge" "MurgeSubscriptionHandler"
  ReadRegStr $1 HKCU "Software\Classes\murge\shell\open\command" ""
  ${If} $0 == 1
  ${AndIf} $1 == '"$INSTDIR\${MAINBINARYNAME}.exe" --open-subscription "%1"'
    DeleteRegKey HKCU "Software\Classes\murge"
  ${EndIf}
  !insertmacro UninstallFiles
  Delete "$INSTDIR\uninstall.exe"
  SetOutPath "$TEMP"
  RMDir "$INSTDIR"
SectionEnd
