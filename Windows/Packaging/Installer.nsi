; Compiled by Installer.py with an explicit, hashed list of portable files.
Unicode true
RequestExecutionLevel user
ManifestSupportedOS Win10
ManifestDPIAware true
CRCCheck force
SetDateSave off
SetCompressor /SOLID lzma
SetCompressorDictSize 16
!include "payload.nsh"
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\Fari"
!define SCHEME "Software\Classes\fari"
!define LOGIN "Software\Microsoft\Windows\CurrentVersion\Run"
!define MANIFEST ".fari-package.sha256"
!define MUI_ICON "Fari.ico"
!define MUI_UNICON "Fari.ico"

Name "Fari"
BrandingText "Fari ${FARI_VERSION} · ${FARI_ARCH}"
OutFile "FariPackage.exe"
InstallDir "$LOCALAPPDATA\Programs\Fari"
VIProductVersion "${FARI_VERSION}.0"
VIAddVersionKey "ProductName" "Fari"
VIAddVersionKey "ProductVersion" "${FARI_VERSION}"
VIAddVersionKey "FileVersion" "${FARI_VERSION}"
VIAddVersionKey "FileDescription" "Fari Setup"
VIAddVersionKey "LegalCopyright" "Fari contributors"
ShowInstDetails nevershow
ShowUninstDetails nevershow
!define MUI_WELCOMEPAGE_TEXT "$(Welcome)"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\Fari.exe"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_RESERVEFILE_LANGDLL

LangString Welcome ${LANG_ENGLISH} "Fari ${FARI_VERSION} will be installed for your account.$\r$\n$\r$\n$INSTDIR$\r$\n$\r$\nClose Fari before updating. Your recordings and settings will be kept."
LangString Welcome ${LANG_RUSSIAN} "Fari ${FARI_VERSION} будет установлен для твоей учетной записи.$\r$\n$\r$\n$INSTDIR$\r$\n$\r$\nПеред обновлением закрой Fari. Записи и настройки сохранятся."
LangString Busy ${LANG_ENGLISH} "Close Fari, including its tray icon, and retry. If another setup is running, wait for it to finish."
LangString Busy ${LANG_RUSSIAN} "Закрой Fari через значок в трее и повтори попытку. Если уже идет установка, дождись ее завершения."
!if "${FARI_ARCH}" == "x86"
LangString Platform ${LANG_ENGLISH} "Fari x86 requires Windows 10 version 1607 or later."
LangString Platform ${LANG_RUSSIAN} "Для Fari x86 нужна Windows 10 версии 1607 или новее."
!else
LangString Platform ${LANG_ENGLISH} "Fari requires 64-bit Windows 10 version 1607 or later."
LangString Platform ${LANG_RUSSIAN} "Для Fari нужна 64-разрядная Windows 10 версии 1607 или новее."
!endif
LangString NotOwned ${LANG_ENGLISH} "Fari could not verify the previous installation. Check $INSTDIR and try again. Your files have been kept."
LangString NotOwned ${LANG_RUSSIAN} "Не удалось проверить прежнюю установку Fari. Проверь папку $INSTDIR и повтори попытку. Твои файлы сохранены."
LangString Occupied ${LANG_ENGLISH} "The destination already contains files.$\r$\n$INSTDIR$\r$\n$\r$\nMove any files you want to keep to another folder before installing Fari."
LangString Occupied ${LANG_RUSSIAN} "В папке уже есть файлы.$\r$\n$INSTDIR$\r$\n$\r$\nПеренеси их в другую папку и повтори установку. Fari их не перезапишет."
LangString Conflict ${LANG_ENGLISH} "Could not update this file.$\r$\n$INSTDIR\$R9$\r$\n$\r$\nClose any programs using it. If you changed the file, move your copy elsewhere before trying again."
LangString Conflict ${LANG_RUSSIAN} "Не удалось обновить файл.$\r$\n$INSTDIR\$R9$\r$\n$\r$\nЗакрой программы, которые его используют. Если файл изменен, перенеси свою копию в другую папку и повтори установку."
LangString Failed ${LANG_ENGLISH} "Setup could not update the files. Close Fari and its command line tools. Check disk space and any conflicting files in $INSTDIR."
LangString Failed ${LANG_RUSSIAN} "Не удалось обновить файлы. Закрой Fari и утилиты командной строки. Проверь свободное место и посторонние файлы в папке $INSTDIR."
LangString NoSpace ${LANG_ENGLISH} "Setup needs at least ${FARI_NEED_MB} MB of free space. Clear some space and try again."
LangString NoSpace ${LANG_RUSSIAN} "Для установки нужно не менее ${FARI_NEED_MB} МБ свободного места. Освободи место и повтори попытку."
LangString RestoreFailed ${LANG_ENGLISH} "Could not restore every file. Backup files are in $Workspace."
LangString RestoreFailed ${LANG_RUSSIAN} "Не удалось восстановить все файлы. Резервные копии остались в папке $Workspace."

Var Workspace
Var Prior
Var OldDigest
Var OldUninstaller
Var NewUninstaller
Var HashPath
Var Digest
Var Action
Var Reader
Var CurrentList
Var Entry
Var Expected
Var Relative
Var Target
Var CheckRoot
Var Index
Var Moved
Var WalkFailed
Var Restored
Var Mutex
Var OldVersion
Var OldSize
Var OldLanguage

!macro StopWith CODE TEXT
  SetErrorLevel ${CODE}
  MessageBox MB_ICONSTOP|MB_OK "$(${TEXT})" /SD IDOK
  Abort
!macroend

Function .onInit
  SetShellVarContext current
  ${If} ${RunningX64}
    SetRegView 64
  ${EndIf}
  StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Fari"
  IfSilent done
  !insertmacro MUI_LANGDLL_DISPLAY
  done:
FunctionEnd

Function un.onInit
  SetShellVarContext current
  ${If} ${RunningX64}
    SetRegView 64
  ${EndIf}
  StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Fari"
  ReadRegStr $0 HKCU "${ARP}" "FariLanguage"
  ${If} $0 == "${LANG_RUSSIAN}"
  ${OrIf} $0 == "${LANG_ENGLISH}"
    StrCpy $LANGUAGE $0
  ${EndIf}
FunctionEnd

!macro Common PREFIX
; SHA-256 via the Windows CNG provider. No shell, scripting host, network
; access or third-party plug-in is required. An empty digest means failure.
Function ${PREFIX}HashFile
  StrCpy $Digest ""
  System::Call 'kernel32::GetFileAttributesW(w "$HashPath") i.r0'
  IntOp $0 $0 & 0x410
  StrCmp $0 0 0 done
  System::Call 'kernel32::CreateFileW(w "$HashPath", i 0x80000000, i 1, p 0, i 3, i 0x08200000, p 0) p.r0'
  StrCmp $0 -1 done
  System::Call 'bcrypt::BCryptOpenAlgorithmProvider(*p .r1, w "SHA256", p 0, i 0) i.r7'
  StrCmp $7 0 0 close
  System::Call 'bcrypt::BCryptCreateHash(p r1, *p .r2, p 0, i 0, p 0, i 0, i 0) i.r7'
  StrCmp $7 0 0 provider
  System::Alloc 262144
  Pop $3
  StrCmp $3 0 destroy
  read:
    System::Call 'kernel32::ReadFile(p r0, p r3, i 262144, *i .r4, p 0) i.r7'
    StrCmp $7 0 free
    StrCmp $4 0 hash
    System::Call 'bcrypt::BCryptHashData(p r2, p r3, i r4, i 0) i.r7'
    StrCmp $7 0 read free
  hash:
    System::Call 'bcrypt::BCryptFinishHash(p r2, p r3, i 32, i 0) i.r7'
    StrCmp $7 0 0 free
    ; CRYPT_STRING_HEXRAW | CRYPT_STRING_NOCRLF.
    System::Call 'crypt32::CryptBinaryToStringW(p r3, i 32, i 0x4000000C, w .r6, *i 65) i.r7'
    StrLen $4 $6
    ${If} $7 != 0
    ${AndIf} $4 == 64
      StrCpy $Digest "$6"
      Goto free
    ${EndIf}
    StrCpy $4 0
    hex:
      IntOp $5 $3 + $4
      System::Call '*$5(&i1 .r6)'
      IntOp $6 $6 & 255
      IntFmt $6 "%02x" $6
      StrCpy $Digest "$Digest$6"
      IntOp $4 $4 + 1
      IntCmp $4 32 free hex free
  free:
    System::Free $3
  destroy:
    System::Call 'bcrypt::BCryptDestroyHash(p r2)'
  provider:
    System::Call 'bcrypt::BCryptCloseAlgorithmProvider(p r1, i 0)'
  close:
    System::Call 'kernel32::CloseHandle(p r0)'
  done:
FunctionEnd

; Each file must be a canonical child of the fixed installation directory.
; In particular, do not follow a junction in an existing resources directory.
Function ${PREFIX}CheckPath
  StrCpy $CheckRoot "$INSTDIR"
  ; Rollback cleanup only touches the staged copy. An inaccessible or
  ; redirected installed path must not strand the rest of the payload.
  StrCmp $Action "clean" 0 +2
  StrCpy $CheckRoot "$Workspace\new"
  StrCpy $Target "$CheckRoot\$Relative"
  System::Call 'kernel32::GetFullPathNameW(w "$Target", i ${NSIS_MAX_STRLEN}, w .r0, p 0) i.r1'
  StrCmp $0 $Target 0 bad
  System::Call 'shlwapi::StrPBrkW(w "$Relative", w ":*?/") p.r1'
  StrCmp $1 0 0 bad
  StrCpy $0 "$Target"
  check:
    System::Call 'kernel32::GetFileAttributesW(w r0) i.r1'
    ${If} $1 != -1
      IntOp $1 $1 & 0x400
      StrCmp $1 0 0 bad
    ${EndIf}
    StrCmp $0 "$CheckRoot" good
    ${GetParent} "$0" $0
    StrCmp $0 "" bad check
  bad:
    SetErrors
    Return
  good:
    ClearErrors
FunctionEnd

Function ${PREFIX}Prepare
  ; An explicit /D switch never changes the installation or removal root.
  StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Fari"
  ${IfNot} ${AtLeastBuild} 14393
    !insertmacro StopWith 4 Platform
  ${EndIf}
!if "${FARI_ARCH}" == "x64"
  ${IfNot} ${IsNativeAMD64}
    ; Windows 11 on Arm may expose an x64 user-mode emulator. Require
    ; explicit OS support for running this particular x64 payload.
    ${IfNot} ${AtLeastBuild} 22000
      !insertmacro StopWith 4 Platform
    ${EndIf}
    System::Call 'kernel32::GetMachineTypeAttributes(i 0x8664, *i .r0) i.r1'
    IntOp $0 $0 & 1
    ${If} $1 != 0
    ${OrIf} $0 == 0
      !insertmacro StopWith 4 Platform
    ${EndIf}
  ${EndIf}
!endif
  ; Hold the name for the entire transaction so Fari cannot start midway.
  lock:
    System::Call 'kernel32::CreateMutexW(p 0, i 1, w "Local\Fari.Desktop.Instance") p.r0 ?e'
    Pop $1
    ${If} $0 == 0
    ${OrIf} $1 == 183
      System::Call 'kernel32::CloseHandle(p r0)'
      MessageBox MB_ICONEXCLAMATION|MB_RETRYCANCEL "$(Busy)" /SD IDCANCEL IDRETRY lock
      SetErrorLevel 5
      Abort
    ${EndIf}
    StrCpy $Mutex $0

  System::Call 'kernel32::GetFileAttributesW(w "$LOCALAPPDATA\Programs") i.r0'
  ${If} $0 != -1
    IntOp $0 $0 & 0x400
    StrCmp $0 0 0 unsafe
  ${EndIf}
  StrCpy $Relative "${MANIFEST}"
  Call ${PREFIX}CheckPath
  IfErrors unsafe

  StrCpy $Prior 0
  ReadRegStr $0 HKCU "${ARP}" "InstallLocation"
  ${If} $0 == "$INSTDIR"
    ReadRegStr $0 HKCU "${ARP}" "UninstallString"
    StrCmp $0 '$\"$INSTDIR\Uninstall.exe$\"' 0 unsafe
    ReadRegStr $OldDigest HKCU "${ARP}" "FariManifest"
    ReadRegStr $OldUninstaller HKCU "${ARP}" "FariUninstaller"
    StrCmp $OldDigest "" unsafe
    StrCmp $OldUninstaller "" unsafe
    !if "${PREFIX}" == "un."
      StrCmp $OldDigest "${FARI_DIGEST}" 0 unsafe
    !endif
    StrCpy $HashPath "$INSTDIR\${MANIFEST}"
    Call ${PREFIX}HashFile
    StrCmp $Digest $OldDigest 0 unsafe
    StrCpy $HashPath "$INSTDIR\Uninstall.exe"
    Call ${PREFIX}HashFile
    StrCmp $Digest $OldUninstaller 0 unsafe
    ReadRegStr $OldVersion HKCU "${ARP}" "DisplayVersion"
    ReadRegDWORD $OldSize HKCU "${ARP}" "EstimatedSize"
    ReadRegStr $OldLanguage HKCU "${ARP}" "FariLanguage"
    StrCpy $Prior 1
  ${Else}
    !if "${PREFIX}" == "un."
      Goto unsafe
    !else
      StrCmp $0 "" 0 unsafe
      ClearErrors
      EnumRegValue $0 HKCU "${ARP}" 0
      IfErrors +2
      Goto unsafe
      IfFileExists "$INSTDIR\*.*" 0 fresh
      System::Call 'shlwapi::PathIsDirectoryEmptyW(w "$INSTDIR") i.r0'
      ${If} $0 == 0
        !insertmacro StopWith 6 Occupied
      ${EndIf}
      fresh:
    !endif
  ${EndIf}

  ClearErrors
  CreateDirectory "$LOCALAPPDATA\Programs"
  !if "${PREFIX}" == ""
    System::Call 'kernel32::GetDiskFreeSpaceExW(w "$LOCALAPPDATA\Programs", *l .r0, p 0, p 0) i.r1'
    StrCmp $1 0 failed
    System::Int64Op $0 / 1048576
    Pop $0
    ${If} $0 < ${FARI_NEED_MB}
      !insertmacro StopWith 9 NoSpace
    ${EndIf}
  !endif
  GetTempFileName $Workspace "$LOCALAPPDATA\Programs"
  IfErrors failed
  Delete "$Workspace"
  System::Call 'kernel32::CreateDirectoryW(w "$Workspace", p 0) i.r0'
  StrCmp $0 0 failed
  CreateDirectory "$Workspace\old"
  IfErrors failed
  Return
  unsafe:
    !insertmacro StopWith 6 NotOwned
  failed:
    !insertmacro StopWith 7 Failed
FunctionEnd

; Movements use Rename without /REBOOTOK. It cannot replace an existing file.
; Only a digest match grants ownership. New or modified user files stay put.
Function ${PREFIX}Walk
  StrCpy $Index 0
  StrCpy $WalkFailed 1
  ClearErrors
  FileOpen $Reader "$CurrentList" r
  IfErrors done
  next:
    ClearErrors
    FileReadUTF16LE $Reader $Entry
    IfErrors eof
    StrCpy $Expected $Entry 64
    StrCpy $Relative $Entry -2 65
    StrCpy $0 $Entry 1 64
    StrCmp $0 "$\t" 0 stop
    StrCmp $Relative "" stop
    IntOp $Index $Index + 1
    ; Rollback must not re-check entries never moved. One of those paths
    ; may be exactly why the transaction failed in the first place.
    ${If} $Action == "restore"
      IfFileExists "$Workspace\old\$Index" 0 next
    ${ElseIf} $Action == "undo"
      IntCmp $Index $Moved 0 0 eof
    ${EndIf}
    Call ${PREFIX}CheckPath
    IfErrors stop

    ${If} $Action == "retire"
      IfFileExists "$Target" 0 next
      StrCpy $HashPath "$Target"
      Call ${PREFIX}HashFile
      StrCmp $Digest "" stop
      StrCmp $Digest $Expected 0 next
      ClearErrors
      Rename "$Target" "$Workspace\old\$Index"
      IfErrors stop
    ${ElseIf} $Action == "restore"
      ClearErrors
      Rename "$Workspace\old\$Index" "$Target"
      IfErrors stop
    ${ElseIf} $Action == "discard"
      Delete "$Workspace\old\$Index"
      ; Remove empty application directories only. No recursive removal.
      Goto trim
    !if "${PREFIX}" == ""
    ${ElseIf} $Action == "publish"
      StrCpy $HashPath "$Workspace\new\$Relative"
      Call HashFile
      StrCmp $Digest $Expected 0 stop
      ${GetParent} "$Target" $0
      ClearErrors
      CreateDirectory "$0"
      IfErrors stop
      Rename "$HashPath" "$Target"
      IfErrors stop
      StrCpy $Moved $Index
    ${ElseIf} $Action == "undo"
      StrCpy $HashPath "$Target"
      Call HashFile
      StrCmp $Digest $Expected 0 stop
      ClearErrors
      Rename "$Target" "$Workspace\new\$Relative"
      IfErrors stop
    ${ElseIf} $Action == "clean"
      Delete "$Target"
      Goto trim
    !endif
    ${EndIf}
    Goto next
  trim:
    ${GetParent} "$Target" $Target
    StrCmp $Target "$Workspace\new" next
    StrCmp $Target "$INSTDIR" next
    StrCmp $Target "" stop
    ClearErrors
    RMDir "$Target"
    IfErrors next trim
  eof:
    StrCpy $WalkFailed 0
  stop:
    FileClose $Reader
  done:
FunctionEnd

Function ${PREFIX}Retire
  StrCpy $WalkFailed 0
  StrCmp $Prior 0 done
  StrCpy $WalkFailed 1
  ; Extraction can take time. Recheck ownership immediately before
  ; releasing the old package, including on an in-place upgrade.
  StrCpy $HashPath "$INSTDIR\${MANIFEST}"
  Call ${PREFIX}HashFile
  StrCmp $Digest $OldDigest 0 done
  StrCpy $HashPath "$INSTDIR\Uninstall.exe"
  Call ${PREFIX}HashFile
  StrCmp $Digest $OldUninstaller 0 done
  ; Validate all existing installation paths before removing its metadata.
  ; Walk checks again at the actual move to catch subsequent changes.
  StrCpy $Action "preflight"
  StrCpy $CurrentList "$INSTDIR\${MANIFEST}"
  Call ${PREFIX}Walk
  StrCmp $WalkFailed 0 0 done
  StrCpy $WalkFailed 1
  StrCpy $CurrentList "$Workspace\before.sha256"
  ClearErrors
  Rename "$INSTDIR\${MANIFEST}" "$CurrentList"
  IfErrors done
  Rename "$INSTDIR\Uninstall.exe" "$Workspace\before.exe"
  IfErrors done
  StrCpy $Action "retire"
  Call ${PREFIX}Walk
  done:
FunctionEnd

Function ${PREFIX}Restore
  IfFileExists "$Workspace\before.sha256" 0 done
  StrCpy $CurrentList "$Workspace\before.sha256"
  StrCpy $Action "restore"
  Call ${PREFIX}Walk
  StrCmp $WalkFailed 0 0 bad
  ClearErrors
  IfFileExists "$Workspace\before.exe" 0 +2
  Rename "$Workspace\before.exe" "$INSTDIR\Uninstall.exe"
  Rename "$CurrentList" "$INSTDIR\${MANIFEST}"
  IfErrors bad done
  bad:
    StrCpy $Restored 0
  done:
FunctionEnd

Function ${PREFIX}Discard
  StrCmp $Prior 0 done
  StrCpy $CurrentList "$Workspace\before.sha256"
  StrCpy $Action "discard"
  Call ${PREFIX}Walk
  Delete "$CurrentList"
  Delete "$Workspace\before.exe"
  done:
  RMDir "$Workspace\old"
  RMDir "$Workspace"
FunctionEnd
!macroend

!insertmacro Common ""
!insertmacro Common "un."

!macro NewShortcut PATH KEY
  IfFileExists "${PATH}" done_${KEY}
  ClearErrors
  CreateShortcut "${PATH}" "$INSTDIR\Fari.exe" "" "$INSTDIR\Fari.exe" 0 SW_SHOWNORMAL "" "Fari"
  IfErrors done_${KEY}
  StrCpy $HashPath "${PATH}"
  Call HashFile
  WriteRegStr HKCU "${ARP}" "${KEY}" "$Digest"
  done_${KEY}:
!macroend

!macro DropShortcut PATH KEY
  ReadRegStr $Expected HKCU "${ARP}" "${KEY}"
  StrCmp $Expected "" done_${KEY}
  StrCpy $HashPath "${PATH}"
  Call un.HashFile
  StrCmp $Expected $Digest 0 done_${KEY}
  Delete "${PATH}"
  done_${KEY}:
  DeleteRegValue HKCU "${ARP}" "${KEY}"
!macroend

!macro Register VERSION SIZE LANGID HASH UNHASH
  WriteRegStr HKCU "${ARP}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${ARP}" "DisplayName" "Fari"
  WriteRegStr HKCU "${ARP}" "Publisher" "Fari"
  WriteRegStr HKCU "${ARP}" "DisplayIcon" "$INSTDIR\Fari.exe"
  WriteRegStr HKCU "${ARP}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${ARP}" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
  WriteRegStr HKCU "${ARP}" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
  WriteRegDWORD HKCU "${ARP}" "NoModify" 1
  WriteRegDWORD HKCU "${ARP}" "NoRepair" 1
  WriteRegDWORD HKCU "${ARP}" "EstimatedSize" ${SIZE}
  WriteRegStr HKCU "${ARP}" "FariLanguage" "${LANGID}"
  WriteRegStr HKCU "${ARP}" "FariManifest" "${HASH}"
  WriteRegStr HKCU "${ARP}" "FariUninstaller" "${UNHASH}"
!macroend

!macro RemoveRegistration
  DeleteRegValue HKCU "${ARP}" "FariLanguage"
  DeleteRegValue HKCU "${ARP}" "FariManifest"
  DeleteRegValue HKCU "${ARP}" "FariUninstaller"
  DeleteRegValue HKCU "${ARP}" "InstallLocation"
  DeleteRegValue HKCU "${ARP}" "DisplayName"
  DeleteRegValue HKCU "${ARP}" "Publisher"
  DeleteRegValue HKCU "${ARP}" "DisplayIcon"
  DeleteRegValue HKCU "${ARP}" "DisplayVersion"
  DeleteRegValue HKCU "${ARP}" "UninstallString"
  DeleteRegValue HKCU "${ARP}" "QuietUninstallString"
  DeleteRegValue HKCU "${ARP}" "NoModify"
  DeleteRegValue HKCU "${ARP}" "NoRepair"
  DeleteRegValue HKCU "${ARP}" "EstimatedSize"
  DeleteRegKey /ifempty HKCU "${ARP}"
!macroend

Section "Fari"
  Call Prepare
  StrCpy $Restored 1
  StrCpy $Moved 0
  StrLen $0 "$Workspace\new\"
  IntOp $0 $0 + ${FARI_LONGEST}
  IntCmp $0 259 0 0 failed
  ClearErrors
  SetOverwrite off
  SetOutPath "$Workspace"
  File "/oname=after.sha256" "package.sha256"
  WriteUninstaller "$Workspace\after.exe"
  IfErrors failed
  StrCpy $HashPath "$Workspace\after.sha256"
  Call HashFile
  StrCmp $Digest "${FARI_DIGEST}" 0 failed
  StrCpy $HashPath "$Workspace\after.exe"
  Call HashFile
  StrCmp $Digest "" failed
  StrCpy $NewUninstaller $Digest
  ClearErrors
  !insertmacro ExtractPayload
  SetOutPath "$LOCALAPPDATA\Programs"
  IfErrors failed

  ; New versions can add paths that do not appear in the old manifest.
  StrCpy $Action "preflight"
  StrCpy $CurrentList "$Workspace\after.sha256"
  Call Walk
  StrCmp $WalkFailed 0 0 failed
  Call Retire
  StrCmp $WalkFailed 0 0 failed
  StrCpy $Action "publish"
  StrCpy $CurrentList "$Workspace\after.sha256"
  Call Walk
  StrCmp $WalkFailed 0 0 failed
  ClearErrors
  Rename "$Workspace\after.exe" "$INSTDIR\Uninstall.exe"
  IfErrors failed
  Rename "$Workspace\after.sha256" "$INSTDIR\${MANIFEST}"
  IfErrors uninstall_back

  ; The application owns its login and protocol preferences. Setup only
  ; registers an entry in the current user's Installed apps list.
  !insertmacro Register "${FARI_VERSION}" "${FARI_SIZE}" "$LANGUAGE" "${FARI_DIGEST}" "$NewUninstaller"
  IfErrors manifest_back
  ${If} $Prior == 0
    SetOutPath "$INSTDIR"
    !insertmacro NewShortcut "$SMPROGRAMS\Fari.lnk" "FariMenuLink"
    !insertmacro NewShortcut "$DESKTOP\Fari.lnk" "FariDesktopLink"
  ${EndIf}
  SetOutPath "$LOCALAPPDATA\Programs"
  StrCpy $Action "clean"
  StrCpy $CurrentList "$INSTDIR\${MANIFEST}"
  Call Walk
  RMDir "$Workspace\new"
  Call Discard
  Goto done

  manifest_back:
    ClearErrors
    ${If} $Prior == 1
      !insertmacro Register "$OldVersion" "$OldSize" "$OldLanguage" "$OldDigest" "$OldUninstaller"
    ${Else}
      !insertmacro RemoveRegistration
    ${EndIf}
    ClearErrors
    Rename "$INSTDIR\${MANIFEST}" "$Workspace\after.sha256"
  uninstall_back:
    Rename "$INSTDIR\Uninstall.exe" "$Workspace\after.exe"
  failed:
    StrCpy $R9 "$Relative"
    SetOutPath "$LOCALAPPDATA\Programs"
    IfFileExists "$Workspace\after.sha256" 0 restore
    StrCpy $Action "undo"
    StrCpy $CurrentList "$Workspace\after.sha256"
    Call Walk
    StrCmp $WalkFailed 0 +2
    StrCpy $Restored 0
  restore:
    Call Restore
    StrCmp $Restored 1 0 partial
    StrCpy $Action "clean"
    StrCpy $CurrentList "$Workspace\after.sha256"
    Call Walk
    Delete "$Workspace\after.sha256"
    Delete "$Workspace\after.exe"
    RMDir "$Workspace\new"
    RMDir "$Workspace\old"
    RMDir "$Workspace"
    RMDir "$INSTDIR"
    ${If} $R9 != ""
    ${AndIf} $R9 != "${MANIFEST}"
      !insertmacro StopWith 7 Conflict
    ${EndIf}
    !insertmacro StopWith 7 Failed
  partial:
    !insertmacro StopWith 8 RestoreFailed
  done:
    ; The Finish page may stay open while the user launches the new app.
    System::Call 'kernel32::ReleaseMutex(p $Mutex)'
    System::Call 'kernel32::CloseHandle(p $Mutex)'
SectionEnd

Section "Uninstall"
  Call un.Prepare
  SetOutPath "$LOCALAPPDATA\Programs"
  StrCpy $Restored 1
  Call un.Retire
  ${If} $WalkFailed != 0
    Call un.Restore
    ${If} $Restored == 0
      !insertmacro StopWith 8 RestoreFailed
    ${EndIf}
    RMDir "$Workspace\old"
    RMDir "$Workspace"
    !insertmacro StopWith 7 Failed
  ${EndIf}

  ; Match UserRegistration.cs exactly and never unregister a different copy.
  ReadRegStr $0 HKCU "${LOGIN}" "Fari"
  ${If} $0 == '$\"$INSTDIR\Fari.exe$\" --background'
    DeleteRegValue HKCU "${LOGIN}" "Fari"
  ${EndIf}
  ReadRegStr $0 HKCU "${SCHEME}\shell\open\command" ""
  ${If} $0 == '$\"$INSTDIR\Fari.exe$\" $\"%1$\"'
    DeleteRegValue HKCU "${SCHEME}\shell\open\command" ""
    ReadRegStr $0 HKCU "${SCHEME}" "URL Protocol"
    StrCmp $0 "" 0 +2
    DeleteRegValue HKCU "${SCHEME}" "URL Protocol"
    ReadRegStr $0 HKCU "${SCHEME}" ""
    StrCmp $0 "URL:Fari" 0 +2
    DeleteRegValue HKCU "${SCHEME}" ""
    DeleteRegKey /ifempty HKCU "${SCHEME}\shell\open\command"
    DeleteRegKey /ifempty HKCU "${SCHEME}\shell\open"
    DeleteRegKey /ifempty HKCU "${SCHEME}\shell"
    DeleteRegKey /ifempty HKCU "${SCHEME}"
  ${EndIf}
  !insertmacro DropShortcut "$SMPROGRAMS\Fari.lnk" "FariMenuLink"
  !insertmacro DropShortcut "$DESKTOP\Fari.lnk" "FariDesktopLink"
  !insertmacro RemoveRegistration
  Call un.Discard
  RMDir "$INSTDIR"
  System::Call 'kernel32::ReleaseMutex(p $Mutex)'
  System::Call 'kernel32::CloseHandle(p $Mutex)'
SectionEnd
