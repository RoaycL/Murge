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

; Only a machine-wide registration in the protected Program Files tree
; can override the destination. An update must not leave a second copy
; behind or run the service installer out of an arbitrary user directory.
Function ResolveInstallDir
  StrCpy $INSTDIR "$PROGRAMFILES64\${PRODUCTNAME}"
  ReadRegStr $0 HKLM "${MANUPRODUCTKEY}" ""
  ${If} $0 == ""
    ReadRegStr $0 HKLM "${UNINSTALLKEY}" "InstallLocation"
  ${EndIf}
  StrCmp $0 "" done
  GetFullPathName $1 "$0"
  StrCmp $1 "$INSTDIR" done
  StrLen $2 "$PROGRAMFILES64\"
  StrCpy $3 "$1" $2
  StrCmp $3 "$PROGRAMFILES64\" 0 unsupported
  IfFileExists "$1\${MAINBINARYNAME}.exe" 0 unsupported
  IfFileExists "$1\uninstall.exe" 0 unsupported
  StrCpy $3 "$1"
  checkParent:
    System::Call 'kernel32::GetFileAttributesW(w r3) i.r4'
    StrCmp $4 -1 unsupported
    IntOp $4 $4 & 0x400
    StrCmp $4 0 0 unsupported
    ${GetParent} "$3" $3
    StrCmp $3 "" unsupported
    StrCmp $3 "$PROGRAMFILES64" 0 checkParent
  StrCpy $INSTDIR "$1"
  Goto done
  unsupported:
    ; An older release let users pick any directory (for example D:\Murge).
    ; Offer to remove that copy with its own uninstaller and install into
    ; Program Files instead. User data lives in %APPDATA% and is kept; the
    ; old uninstaller saves the auto-start intent for the new install.
    IfFileExists "$1\${MAINBINARYNAME}.exe" 0 refuse
    IfFileExists "$1\uninstall.exe" 0 refuse
    MessageBox MB_ICONQUESTION|MB_YESNO "The existing installation at $1 is outside Program Files and cannot be updated in place. Uninstall it and install to $INSTDIR? Profiles and settings are kept.$\r$\n旧版安装在 $1，不在 Program Files 中，无法原地升级。是否卸载旧版并安装到 $INSTDIR？配置和设置会保留。" /SD IDNO IDNO refuse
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
    ; update resolves to Program Files even if it did not.
    DeleteRegKey HKLM "${MANUPRODUCTKEY}"
    DeleteRegValue HKLM "${UNINSTALLKEY}" "InstallLocation"
    Goto done
  refuse:
    MessageBox MB_ICONSTOP|MB_OK "Existing installation at $0 cannot be updated in place. Back up settings, uninstall the old version and retry.$\r$\n旧版安装路径 $0 无法原地升级。请先备份配置，卸载旧版后重新安装。" /SD IDOK
    SetErrorLevel 1603
    Abort
  done:
    ClearErrors
FunctionEnd

Function .onInit
  !insertmacro InitContext
  Call ResolveInstallDir
  StrCpy $Relaunch 0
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
