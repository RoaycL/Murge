Unicode true
RequestExecutionLevel admin
ManifestDPIAware true
SetCompressor /SOLID lzma
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "${PAYLOAD}"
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

!insertmacro MUI_PAGE_INSTFILES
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
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/UPDATE" $R1
  ${IfNot} ${Errors}
    StrCpy $UpdateMode 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/P" $R1
  ${IfNot} ${Errors}
    SetSilent silent
  ${EndIf}
  ClearErrors
!macroend

Function .onInit
  !insertmacro InitContext
  StrCpy $INSTDIR "$PROGRAMFILES64\${PRODUCTNAME}"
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
  !insertmacro NSIS_HOOK_POSTINSTALL
  ${If} $Relaunch = 1
    Exec '"$WINDIR\explorer.exe" "$INSTDIR\${MAINBINARYNAME}.exe"'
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
  !insertmacro UninstallFiles
  Delete "$INSTDIR\uninstall.exe"
  SetOutPath "$TEMP"
  RMDir "$INSTDIR"
SectionEnd
