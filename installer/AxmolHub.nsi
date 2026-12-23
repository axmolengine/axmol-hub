; Axmol Hub Windows installer (NSIS 3.13 Unicode / MUI2).
; Deploys the canonical Velopack directory layout (Update.exe, <PackTitle>.exe stub,
; current/* including sq.version, and packages/) so in-app updates and uninstallation
; continue to be managed by Velopack without embedding Velopack's Setup.exe.

Unicode true
ManifestDPIAware true
RequestExecutionLevel user

SetCompressor /SOLID lzma
SetCompressorDictSize 32

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "StrFunc.nsh"
!include "nsProcess.nsh"

${StrLoc}

!define UNINST_REG_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PACK_ID}"
!define SHCNE_ASSOCCHANGED 0x08000000
!define SHCNF_FLUSH 0x1000
!define FILE_ATTRIBUTE_DIRECTORY 0x0010
!define FILE_ATTRIBUTE_REPARSE_POINT 0x0400

; Version resource metadata (asserted by installer/Test.ps1).
VIProductVersion "${VI_VERSION}"
VIAddVersionKey "ProductName" "${PACK_TITLE}"
VIAddVersionKey "FileDescription" "${PACK_TITLE}"
VIAddVersionKey "CompanyName" "${PACK_AUTHORS}"
VIAddVersionKey "FileVersion" "${PACK_VERSION}"
VIAddVersionKey "ProductVersion" "${PACK_VERSION}"
VIAddVersionKey "LegalCopyright" "${LEGAL_COPYRIGHT}"

Name "${PACK_TITLE}"
OutFile "${OUT_FILE}"

; Compile-time InstallDir ends with ${PACK_TITLE} so clicking Browse on e.g. D:\Apps
; auto-appends "\Axmol Hub". .onInit sets the fresh-install default to $LOCALAPPDATA\${PACK_ID}.
InstallDir "$LOCALAPPDATA\${PACK_TITLE}"
ShowInstDetails nevershow

Var ExplicitDir
Var IsUpgrade
Var ExistingDir
Var WelcomeText
Var ValidationError
Var HalftoneResult
Var HeaderHalftoneBmp

; MUI2 settings.
!define MUI_ABORTWARNING
!define MUI_ICON "${APP_ICON}"
!define MUI_CUSTOMFUNCTION_GUIINIT OnGuiInit
!define MUI_WELCOMEFINISHPAGE_BITMAP "nsis-wizard.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH "FitControl"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "nsis-header.bmp"
!define MUI_HEADERIMAGE_BITMAP_STRETCH "AspectFitHeight"

!define MUI_WELCOMEPAGE_TEXT "$WelcomeText"
!define MUI_PAGE_CUSTOMFUNCTION_SHOW PageWelcomeShow
!insertmacro MUI_PAGE_WELCOME

!insertmacro MUI_PAGE_LICENSE $(MUILicense)

!define MUI_PAGE_CUSTOMFUNCTION_PRE PageDirectoryPre
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE PageDirectoryLeave
!insertmacro MUI_PAGE_DIRECTORY

!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_RUN "$INSTDIR\${PACK_TITLE}.exe"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchInstalledApp
!define MUI_PAGE_CUSTOMFUNCTION_SHOW PageFinishShow
!insertmacro MUI_PAGE_FINISH

; Languages (English default, Simplified Chinese on zh-CN Windows).
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

!ifndef EULA_DIR
  !define EULA_DIR "eula"
!endif
LicenseLangString MUILicense ${LANG_ENGLISH} "${EULA_DIR}\eula-en-us.rtf"
LicenseLangString MUILicense ${LANG_SIMPCHINESE} "${EULA_DIR}\eula-zh-cn.rtf"

LangString WelcomeFresh ${LANG_ENGLISH} "Setup will guide you through the installation of ${PACK_TITLE} ${PACK_VERSION}.$\r$\n$\r$\nYou can choose a user-writable installation folder on the next page. User data and settings remain outside the installation folder."
LangString WelcomeFresh ${LANG_SIMPCHINESE} "安装向导将引导您安装 ${PACK_TITLE} ${PACK_VERSION}。$\r$\n$\r$\n您可以在下一页选择当前用户可写的安装目录。用户数据与设置保存在安装目录之外。"

LangString WelcomeUpgrade ${LANG_ENGLISH} "An existing installation of ${PACK_TITLE} was detected at:$\r$\n$ExistingDir$\r$\n$\r$\nSetup will upgrade it in place to ${PACK_VERSION}. Your settings and data will be preserved."
LangString WelcomeUpgrade ${LANG_SIMPCHINESE} "检测到已安装的 ${PACK_TITLE}，位置如下：$\r$\n$ExistingDir$\r$\n$\r$\n安装程序将原位升级到 ${PACK_VERSION}，您的设置与用户数据会完整保留。"

LangString ErrWrongArchitecture ${LANG_ENGLISH} "This ${TARGET_RID} installer does not match your PC. Download the ${PACK_TITLE} installer for your processor."
LangString ErrWrongArchitecture ${LANG_SIMPCHINESE} "此 ${TARGET_RID} 安装包与当前设备不匹配。请下载与处理器架构对应的 ${PACK_TITLE} 安装包。"

LangString ErrUpgradePathMismatch ${LANG_ENGLISH} "An existing installation of ${PACK_TITLE} was found at:$\r$\n$ExistingDir$\r$\n$\r$\nUpgrading to a different directory is not supported. Uninstall the existing version first, or upgrade in place."
LangString ErrUpgradePathMismatch ${LANG_SIMPCHINESE} "检测到已安装的 ${PACK_TITLE} 位于：$\r$\n$ExistingDir$\r$\n$\r$\n不支持直接更换目录升级。请先卸载现有版本，或保持原目录升级。"

LangString ErrInvalidPath ${LANG_ENGLISH} "Please choose a valid local installation folder (for example, D:\Apps\${PACK_TITLE}). Drive roots and network paths are not allowed."
LangString ErrInvalidPath ${LANG_SIMPCHINESE} "请选择有效的本地安装目录（例如 D:\Apps\${PACK_TITLE}）。不支持盘符根目录或网络路径。"

LangString ErrReservedPath ${LANG_ENGLISH} "This folder is a reserved system, user root, or ${PACK_TITLE} data folder and cannot be used as the installation directory."
LangString ErrReservedPath ${LANG_SIMPCHINESE} "该目录属于系统目录、用户根目录或 ${PACK_TITLE} 用户数据目录，不能作为安装目录。"

LangString ErrReparsePath ${LANG_ENGLISH} "Symbolic links and directory junctions are not allowed in the installation path."
LangString ErrReparsePath ${LANG_SIMPCHINESE} "安装路径中不允许包含符号链接或目录联接。"

LangString ErrNotDirectory ${LANG_ENGLISH} "The selected path points to an existing file. Please choose a folder."
LangString ErrNotDirectory ${LANG_SIMPCHINESE} "所选路径已存在同名文件，请选择一个文件夹。"

LangString ErrNonEmptyDir ${LANG_ENGLISH} "The selected folder is not empty. Because uninstallation removes the entire installation folder, please choose an empty folder or a new subfolder (for example, D:\Apps\${PACK_TITLE})."
LangString ErrNonEmptyDir ${LANG_SIMPCHINESE} "所选目录非空。由于卸载会清理整个安装目录，请选择空目录或新建专用子目录（例如 D:\Apps\${PACK_TITLE}）。"

LangString ErrNotWritable ${LANG_ENGLISH} "The selected folder is not writable without administrator permissions. Please choose a folder writable by your user account."
LangString ErrNotWritable ${LANG_SIMPCHINESE} "当前用户对该目录没有写入权限（本安装器不要求管理员权限）。请选择当前用户可写的目录。"

LangString MsgAppRunning ${LANG_ENGLISH} "${PACK_TITLE} is currently running from the target folder.$\r$\n$\r$\nClick Retry to close it and continue, or Cancel to abort."
LangString MsgAppRunning ${LANG_SIMPCHINESE} "目标目录中的 ${PACK_TITLE} 正在运行。$\r$\n$\r$\n点击“重试”尝试关闭并继续安装，或点击“取消”中止安装。"

LangString ErrInstallHookStart ${LANG_ENGLISH} "Setup could not start ${PACK_TITLE} to complete registration."
LangString ErrInstallHookStart ${LANG_SIMPCHINESE} "安装程序无法启动 ${PACK_TITLE} 以完成注册。"

LangString ErrInstallHookFailed ${LANG_ENGLISH} "Post-install registration failed (exit code $0). Installation could not be completed."
LangString ErrInstallHookFailed ${LANG_SIMPCHINESE} "安装后注册失败（退出码 $0），未能完成安装。"

; Strip trailing backslashes from the string on top of stack (leaving e.g. "C:" for "C:\").
Function TrimTrailingBackslashes
  Exch $0
  Push $1
  Push $2
  ${Do}
    StrLen $1 $0
    ${If} $1 == 0
      ${ExitDo}
    ${EndIf}
    IntOp $1 $1 - 1
    StrCpy $2 $0 1 $1
    ${If} $2 != "\"
    ${AndIf} $2 != "/"
      ${ExitDo}
    ${EndIf}
    StrCpy $0 $0 $1
  ${Loop}
  Pop $2
  Pop $1
  Exch $0
FunctionEnd

; Return 1 on stack if $0 (candidate) equals, is inside, or is an ancestor of $1 (protected).
Function PathOverlapsProtected
  Exch $1 ; protected
  Exch
  Exch $0 ; candidate
  Push $2
  Push $3

  Push $0
  Call TrimTrailingBackslashes
  Pop $0
  Push $1
  Call TrimTrailingBackslashes
  Pop $1

  StrCmp $0 $1 0 +3
    StrCpy $2 1
    Goto done

  ; Check if candidate starts with protected + "\"
  StrCpy $3 "$1\"
  StrLen $2 $3
  StrCpy $2 $0 $2
  StrCmp $2 $3 0 +3
    StrCpy $2 1
    Goto done

  ; Check if protected starts with candidate + "\" (candidate is an ancestor of protected)
  StrCpy $3 "$0\"
  StrLen $2 $3
  StrCpy $2 $1 $2
  StrCmp $2 $3 0 +3
    StrCpy $2 1
    Goto done

  StrCpy $2 0
done:
  Pop $3
  Exch $2
  Exch
  Pop $0
  Exch
  Pop $1
FunctionEnd

; Return 1 on stack if $0\current\sq.version exists and belongs to ${PACK_ID}.
Function IsExistingHubInstallDir
  Exch $0
  Push $1
  Push $2
  Push $3

  StrCpy $3 0
  IfFileExists "$0\current\sq.version" 0 done
  ClearErrors
  FileOpen $1 "$0\current\sq.version" r
  IfErrors done
  ${Do}
    ClearErrors
    FileRead $1 $2
    IfErrors 0 +2
      ${ExitDo}
    ${StrLoc} $3 $2 "<id>${PACK_ID}</id>" ">"
    ${If} $3 != ""
      StrCpy $3 1
      ${ExitDo}
    ${EndIf}
    StrCpy $3 0
  ${Loop}
  FileClose $1
done:
  Exch $3
  Exch 3
  Pop $0
  Pop $2
  Pop $1
FunctionEnd

; Return 1 on stack if directory $0 contains any entry other than "." and "..".
Function IsDirectoryNonEmpty
  Exch $0
  Push $1
  Push $2
  Push $3

  StrCpy $3 0
  FindFirst $1 $2 "$0\*.*"
  ${DoWhile} $2 != ""
    ${If} $2 != "."
    ${AndIf} $2 != ".."
      StrCpy $3 1
      ${ExitDo}
    ${EndIf}
    FindNext $1 $2
  ${Loop}
  FindClose $1

  Exch $3
  Exch 3
  Pop $0
  Pop $2
  Pop $1
FunctionEnd

; Parse CLI flags using Win32 CommandLineToArgvW so Unicode paths and spaces are exact.
; Supports Velopack flags (-s, --silent, -t <dir>, --installto <dir>, --installto=<dir>)
; alongside native NSIS /S and /D=.
Function ParseCommandLineArgs
  Push $0
  Push $1
  Push $2
  Push $3
  Push $4
  Push $5
  Push $6
  Push $7
  Push $8

  System::Call 'kernel32::GetCommandLineW() w .r0'
  System::Call 'shell32::CommandLineToArgvW(w r0, *i .r1) p .r2'
  ${If} $2 == 0
    Goto done
  ${EndIf}

  StrCpy $3 1
  ${DoWhile} $3 < $1
    IntOp $4 $3 * ${NSIS_PTR_SIZE}
    IntOp $5 $2 + $4
    System::Call '*$5(p .r6)'
    System::Call 'kernel32::lstrcpynW(w .r7, p r6, i ${NSIS_MAX_STRLEN})'

    ${If} $7 == "-s"
    ${OrIf} $7 == "--silent"
      SetSilent silent
    ${ElseIf} $7 == "-t"
    ${OrIf} $7 == "--installto"
      IntOp $3 $3 + 1
      ${If} $3 < $1
        IntOp $4 $3 * ${NSIS_PTR_SIZE}
        IntOp $5 $2 + $4
        System::Call '*$5(p .r6)'
        System::Call 'kernel32::lstrcpynW(w .r7, p r6, i ${NSIS_MAX_STRLEN})'
        StrCpy $INSTDIR $7
        StrCpy $ExplicitDir 1
      ${EndIf}
    ${Else}
      StrCpy $8 $7 12
      ${If} $8 == "--installto="
        StrCpy $INSTDIR $7 "" 12
        StrCpy $ExplicitDir 1
      ${EndIf}
    ${EndIf}

    IntOp $3 $3 + 1
  ${Loop}

  System::Call 'kernel32::LocalFree(p r2)'
done:
  Pop $8
  Pop $7
  Pop $6
  Pop $5
  Pop $4
  Pop $3
  Pop $2
  Pop $1
  Pop $0
FunctionEnd

; Validate $INSTDIR. Sets $ValidationError to "" on success or a localized error message.
Function ValidateInstallDir
  Push $0
  Push $1
  Push $2
  Push $3
  Push $4
  Push $5

  StrCpy $ValidationError ""
  Push $INSTDIR
  Call TrimTrailingBackslashes
  Pop $0
  StrCpy $INSTDIR $0

  ; Reject empty, relative, UNC, and drive-root paths (must be at least "X:\a").
  StrLen $1 $0
  ${If} $1 < 4
    StrCpy $ValidationError "$(ErrInvalidPath)"
    Goto done
  ${EndIf}
  StrCpy $1 $0 2 1
  ${If} $1 != ":\"
    StrCpy $ValidationError "$(ErrInvalidPath)"
    Goto done
  ${EndIf}
  StrCpy $1 $0 1 0
  ${If} $1 == "\"
  ${OrIf} $1 == "/"
  ${OrIf} $1 == "."
    StrCpy $ValidationError "$(ErrInvalidPath)"
    Goto done
  ${EndIf}
  ${StrLoc} $1 $0 "\..\" ">"
  ${If} $1 != ""
    StrCpy $ValidationError "$(ErrInvalidPath)"
    Goto done
  ${EndIf}
  StrCpy $1 $0 3 -3
  ${If} $1 == "\.."
    StrCpy $ValidationError "$(ErrInvalidPath)"
    Goto done
  ${EndIf}

  ; Reject reserved system and user base directories.
  ${If} $0 == $WINDIR
  ${OrIf} $0 == $PROGRAMFILES
  ${OrIf} $0 == $PROGRAMFILES32
  ${OrIf} $0 == $PROGRAMFILES64
  ${OrIf} $0 == $PROFILE
  ${OrIf} $0 == $LOCALAPPDATA
  ${OrIf} $0 == $APPDATA
  ${OrIf} $0 == $TEMP
  ${OrIf} $0 == $DESKTOP
  ${OrIf} $0 == $DOCUMENTS
    StrCpy $ValidationError "$(ErrReservedPath)"
    Goto done
  ${EndIf}

  ; Reject Axmol Hub user-data and settings roots (and any parent/child overlapping them).
  Push $0
  Push "$LOCALAPPDATA\AxmolHub"
  Call PathOverlapsProtected
  Pop $1
  ${If} $1 == 1
    StrCpy $ValidationError "$(ErrReservedPath)"
    Goto done
  ${EndIf}

  Push $0
  Push "$PROFILE\.axmolhub"
  Call PathOverlapsProtected
  Pop $1
  ${If} $1 == 1
    StrCpy $ValidationError "$(ErrReservedPath)"
    Goto done
  ${EndIf}

  ; Walk target and existing ancestors: reject symlinks/junctions and find nearest existing dir.
  StrCpy $1 $0
  StrCpy $4 ""
  ${Do}
    System::Call 'kernel32::GetFileAttributesW(w r1) i .r2'
    ${If} $2 != -1
      IntOp $3 $2 & ${FILE_ATTRIBUTE_REPARSE_POINT}
      ${If} $3 != 0
        StrCpy $ValidationError "$(ErrReparsePath)"
        Goto done
      ${EndIf}
      ${If} $4 == ""
        StrCpy $4 $1
      ${EndIf}
    ${EndIf}
    ; Strip last path component.
    StrLen $3 $1
    ${If} $3 <= 3
      ${ExitDo}
    ${EndIf}
    IntOp $3 $3 - 1
    ${DoWhile} $3 > 0
      StrCpy $5 $1 1 $3
      ${If} $5 == "\"
        StrCpy $1 $1 $3
        ${ExitDo}
      ${EndIf}
      IntOp $3 $3 - 1
    ${Loop}
    ${If} $3 <= 0
      ${ExitDo}
    ${EndIf}
    ; Stop after checking drive root ("X:\").
    StrLen $3 $1
    ${If} $3 == 2
      StrCpy $1 "$1\"
      System::Call 'kernel32::GetFileAttributesW(w r1) i .r2'
      ${If} $2 != -1
        ${If} $4 == ""
          StrCpy $4 $1
        ${EndIf}
      ${EndIf}
      ${ExitDo}
    ${EndIf}
  ${Loop}

  ; Reject non-existent drive or unreachable root.
  ${If} $4 == ""
    StrCpy $ValidationError "$(ErrInvalidPath)"
    Goto done
  ${EndIf}

  ; If target itself exists, verify it is a directory and either empty or an existing install of PACK_ID.
  System::Call 'kernel32::GetFileAttributesW(w r0) i .r2'
  ${If} $2 != -1
    IntOp $3 $2 & ${FILE_ATTRIBUTE_DIRECTORY}
    ${If} $3 == 0
      StrCpy $ValidationError "$(ErrNotDirectory)"
      Goto done
    ${EndIf}
    Push $0
    Call IsDirectoryNonEmpty
    Pop $3
    ${If} $3 == 1
      Push $0
      Call IsExistingHubInstallDir
      Pop $3
      ${If} $3 != 1
        StrCpy $ValidationError "$(ErrNonEmptyDir)"
        Goto done
      ${EndIf}
    ${EndIf}
  ${EndIf}

  ; Verify current-user write permission on nearest existing directory.
  Push $4
  Call TrimTrailingBackslashes
  Pop $4
  System::Call 'kernel32::GetCurrentProcessId() i .r3'
  StrCpy $5 "$4\.axmolhub-write-probe-$3.tmp"
  ClearErrors
  FileOpen $2 $5 w
  IfErrors not_writable
  FileClose $2
  Delete $5
  Goto done

not_writable:
  StrCpy $ValidationError "$(ErrNotWritable)"
done:
  Pop $5
  Pop $4
  Pop $3
  Pop $2
  Pop $1
  Pop $0
FunctionEnd

; Return 1 on stack if $INSTDIR\current\${MAIN_EXE} exists and is locked by a running process.
Function IsTargetMainExeLocked
  Push $1
  Push $0
  StrCpy $0 0
  IfFileExists "$INSTDIR\current\${MAIN_EXE}" 0 done
  ; GENERIC_READ|GENERIC_WRITE (0xC0000000), share=0, OPEN_EXISTING (3).
  System::Call 'kernel32::CreateFileW(w "$INSTDIR\current\${MAIN_EXE}", i 0xC0000000, i 0, p 0, i 3, i 0x80, p 0) p .r1'
  ${If} $1 == -1
    StrCpy $0 1
  ${Else}
    System::Call 'kernel32::CloseHandle(p r1)'
    StrCpy $0 0
  ${EndIf}
done:
  Exch $0
  Exch
  Pop $1
FunctionEnd

Function EnsureTargetNotRunning
  Push $0
  Push $1
  StrCpy $1 0
  ${Do}
    Call IsTargetMainExeLocked
    Pop $0
    ${If} $0 == 0
      ${ExitDo}
    ${EndIf}
    ${If} ${Silent}
      IntOp $1 $1 + 1
      ${If} $1 > 6
        SetErrorLevel 3
        Abort
      ${EndIf}
      Sleep 500
    ${Else}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$(MsgAppRunning)" IDRETRY try_close
      SetErrorLevel 3
      Abort
try_close:
      ; Only invoked when this specific target installation's executable is locked.
      ${nsProcess::CloseProcess} "${MAIN_EXE}" $0
      ${nsProcess::Unload}
      Sleep 600
    ${EndIf}
  ${Loop}
  Pop $1
  Pop $0
FunctionEnd

Function .onInit
  StrCpy $ExplicitDir 0
  StrCpy $IsUpgrade 0
  StrCpy $ExistingDir ""

  ; Detect native NSIS /D= override before applying fresh-install default.
  ${If} $INSTDIR != "$LOCALAPPDATA\${PACK_TITLE}"
    StrCpy $ExplicitDir 1
  ${EndIf}

  Call ParseCommandLineArgs

!if "${TARGET_RID}" == "win-x64"
  ${IfNot} ${IsNativeAMD64}
!else if "${TARGET_RID}" == "win-arm64"
  ${IfNot} ${IsNativeARM64}
!else
  !error "Unsupported Windows target: ${TARGET_RID}"
!endif
    MessageBox MB_OK|MB_ICONSTOP "$(ErrWrongArchitecture)" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  SetRegView 64

  ; Detect existing installation for PACK_ID.
  ClearErrors
  ReadRegStr $ExistingDir HKCU "${UNINST_REG_KEY}" "InstallLocation"
  ${If} $ExistingDir != ""
    Push $ExistingDir
    Call TrimTrailingBackslashes
    Pop $ExistingDir
    Push $ExistingDir
    Call IsExistingHubInstallDir
    Pop $0
    ${If} $0 == 1
      StrCpy $IsUpgrade 1
    ${Else}
      StrCpy $ExistingDir ""
    ${EndIf}
  ${EndIf}

  ${If} $IsUpgrade == 1
    ${If} $ExplicitDir == 1
      Push $INSTDIR
      Call TrimTrailingBackslashes
      Pop $INSTDIR
      ${If} $INSTDIR != $ExistingDir
        MessageBox MB_OK|MB_ICONSTOP "$(ErrUpgradePathMismatch)" /SD IDOK
        SetErrorLevel 2
        Abort
      ${EndIf}
    ${Else}
      StrCpy $INSTDIR $ExistingDir
    ${EndIf}
    StrCpy $WelcomeText "$(WelcomeUpgrade)"
  ${Else}
    ${If} $ExplicitDir == 0
      StrCpy $INSTDIR "$LOCALAPPDATA\${PACK_ID}"
    ${EndIf}
    StrCpy $WelcomeText "$(WelcomeFresh)"
  ${EndIf}

  ${If} ${Silent}
  ${OrIf} $IsUpgrade == 1
    Call ValidateInstallDir
    ${If} $ValidationError != ""
      MessageBox MB_OK|MB_ICONSTOP "$ValidationError" /SD IDOK
      SetErrorLevel 2
      Abort
    ${EndIf}
  ${EndIf}
FunctionEnd

; Resample a BMP file to match the target static control's client size using GDI HALFTONE
; instead of LoadImageW's nearest-neighbor scaling, eliminating jagged edges at 125%/150% DPI.
; Stack input: [bmpPath, hwnd] -> Stack output: [hBitmap (or 0 on failure)].
Function CreateHalftoneBitmap
  Exch $1 ; bmpPath
  Exch
  Exch $0 ; hwnd
  Push $2
  Push $3
  Push $4
  Push $5
  Push $6
  Push $7
  Push $8
  Push $9
  Push $R0
  Push $R1
  Push $R2
  Push $R3
  Push $R4

  StrCpy $R2 0

  System::Call '*(i 0, i 0, i 0, i 0) p .r3'
  System::Call 'user32::GetClientRect(p r0, p r3) i .r4'
  System::Call '*$3(i, i, i .r4, i .r5)' ; r4=cw, r5=ch
  System::Free $3
  ${If} $4 <= 0
  ${OrIf} $5 <= 0
    Goto done
  ${EndIf}

  ; Load original unscaled BMP (IMAGE_BITMAP=0, LR_LOADFROMFILE=0x10).
  System::Call 'user32::LoadImageW(p 0, w r1, i 0, i 0, i 0, i 0x10) p .r6'
  ${If} $6 == 0
    Goto done
  ${EndIf}

  ; Query source dimensions via BITMAP struct (24 bytes on x86).
  System::Call '*(i 0, i 0, i 0, i 0, i 0, p 0) p .r3'
  System::Call 'gdi32::GetObjectW(p r6, i 24, p r3) i .r7'
  System::Call '*$3(i, i .r7, i .r8)' ; r7=sw, r8=sh
  System::Free $3
  ${If} $7 <= 0
  ${OrIf} $8 <= 0
    System::Call 'gdi32::DeleteObject(p r6)'
    Goto done
  ${EndIf}

  System::Call 'user32::GetDC(p r0) p .r9'
  System::Call 'gdi32::CreateCompatibleDC(p r9) p .R0'
  System::Call 'gdi32::CreateCompatibleDC(p r9) p .R1'
  System::Call 'gdi32::CreateCompatibleBitmap(p r9, i r4, i r5) p .R2'
  System::Call 'user32::ReleaseDC(p r0, p r9)'

  ${If} $R2 != 0
    System::Call 'gdi32::SelectObject(p R0, p r6) p .R3'
    System::Call 'gdi32::SelectObject(p R1, p R2) p .R4'
    System::Call 'gdi32::SetStretchBltMode(p R1, i 4)' ; HALFTONE
    System::Call 'gdi32::SetBrushOrgEx(p R1, i 0, i 0, p 0)'
    System::Call 'gdi32::StretchBlt(p R1, i 0, i 0, i r4, i r5, p R0, i 0, i 0, i r7, i r8, i 0x00CC0020)' ; SRCCOPY
    System::Call 'gdi32::SelectObject(p R0, p R3)'
    System::Call 'gdi32::SelectObject(p R1, p R4)'
  ${EndIf}

  System::Call 'gdi32::DeleteDC(p R0)'
  System::Call 'gdi32::DeleteDC(p R1)'
  System::Call 'gdi32::DeleteObject(p r6)'

done:
  StrCpy $HalftoneResult $R2
  Pop $R4
  Pop $R3
  Pop $R2
  Pop $R1
  Pop $R0
  Pop $9
  Pop $8
  Pop $7
  Pop $6
  Pop $5
  Pop $4
  Pop $3
  Pop $2
  Pop $0
  Pop $1
  Push $HalftoneResult
FunctionEnd

Function OnGuiInit
  StrCpy $HeaderHalftoneBmp 0
  GetDlgItem $0 $HWNDPARENT 1046
  ${If} $0 != 0
    Push $0
    Push "$PLUGINSDIR\modern-header.bmp"
    Call CreateHalftoneBitmap
    Pop $1
    ${If} $1 != 0
      SendMessage $0 0x0172 0 $1 $2
      ${If} $2 != 0
        System::Call 'gdi32::DeleteObject(p r2)'
      ${EndIf}
      StrCpy $HeaderHalftoneBmp $1
    ${EndIf}
  ${EndIf}
FunctionEnd

Function .onGUIEnd
  ${If} $HeaderHalftoneBmp != 0
    StrCpy $0 $HeaderHalftoneBmp
    System::Call 'gdi32::DeleteObject(p r0)'
    StrCpy $HeaderHalftoneBmp 0
  ${EndIf}
FunctionEnd

Function PageWelcomeShow
  Push $mui.WelcomePage.Image
  Push "$PLUGINSDIR\modern-wizard.bmp"
  Call CreateHalftoneBitmap
  Pop $0
  ${If} $0 != 0
    SendMessage $mui.WelcomePage.Image 0x0172 0 $0
    ${If} $mui.WelcomePage.Image.Bitmap != 0
      StrCpy $1 $mui.WelcomePage.Image.Bitmap
      System::Call 'gdi32::DeleteObject(p r1)'
    ${EndIf}
    StrCpy $mui.WelcomePage.Image.Bitmap $0
  ${EndIf}
FunctionEnd

Function PageFinishShow
  Push $mui.FinishPage.Image
  Push "$PLUGINSDIR\modern-wizard.bmp"
  Call CreateHalftoneBitmap
  Pop $0
  ${If} $0 != 0
    SendMessage $mui.FinishPage.Image 0x0172 0 $0
    ${If} $mui.FinishPage.Image.Bitmap != 0
      StrCpy $1 $mui.FinishPage.Image.Bitmap
      System::Call 'gdi32::DeleteObject(p r1)'
    ${EndIf}
    StrCpy $mui.FinishPage.Image.Bitmap $0
  ${EndIf}
FunctionEnd

; Launch the installed app without inheriting elevation when setup was started by an elevated
; parent (such as an app store client or an administrator shell). Launching via explorer.exe's
; primary token keeps Hub at the desktop user's integrity level so single-instance relaunch,
; drag-and-drop, and child processes behave normally. Falls back to Exec if not elevated or
; if token-based launch is unavailable.
Function LaunchInstalledApp
  Push $0
  Push $1
  Push $2
  Push $3
  Push $4
  Push $5
  Push $6
  Push $7
  Push $8
  Push $9

  ; Check whether this installer process is elevated (TokenElevation = 20).
  StrCpy $0 0
  System::Call 'kernel32::GetCurrentProcess() p .r1'
  System::Call 'advapi32::OpenProcessToken(p r1, i 0x0008, *p .r2) i .r3'
  ${If} $3 != 0
    System::Call '*(i 0) p .r4'
    System::Call 'advapi32::GetTokenInformation(p r2, i 20, p r4, i 4, *i .r5) i .r3'
    ${If} $3 != 0
      System::Call '*$4(i .r0)'
    ${EndIf}
    System::Free $4
    System::Call 'kernel32::CloseHandle(p r2)'
  ${EndIf}

  ${If} $0 == 0
    Goto fallback_exec
  ${EndIf}

  ; Elevated: duplicate explorer.exe's desktop shell token and launch Hub with it.
  System::Call 'user32::GetShellWindow() p .r1'
  ${If} $1 == 0
    Goto fallback_exec
  ${EndIf}
  StrCpy $2 0
  System::Call 'user32::GetWindowThreadProcessId(p r1, *i .r2)'
  ${If} $2 == 0
    Goto fallback_exec
  ${EndIf}

  ; PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
  System::Call 'kernel32::OpenProcess(i 0x1000, i 0, i r2) p .r3'
  ${If} $3 == 0
    Goto fallback_exec
  ${EndIf}

  ; TOKEN_DUPLICATE = 0x0002
  StrCpy $4 0
  System::Call 'advapi32::OpenProcessToken(p r3, i 0x0002, *p .r4) i .r5'
  System::Call 'kernel32::CloseHandle(p r3)'
  ${If} $5 == 0
  ${OrIf} $4 == 0
    Goto fallback_exec
  ${EndIf}

  ; TOKEN_ASSIGN_PRIMARY|TOKEN_DUPLICATE|TOKEN_QUERY|TOKEN_ADJUST_DEFAULT|TOKEN_ADJUST_SESSIONID = 0x018B
  ; SecurityImpersonation = 2, TokenPrimary = 1
  StrCpy $6 0
  System::Call 'advapi32::DuplicateTokenEx(p r4, i 0x018B, p 0, i 2, i 1, *p .r6) i .r5'
  System::Call 'kernel32::CloseHandle(p r4)'
  ${If} $5 == 0
  ${OrIf} $6 == 0
    Goto fallback_exec
  ${EndIf}

  ; Allocate STARTUPINFOW (68 bytes on x86, cb=68) and PROCESS_INFORMATION (16 bytes on x86).
  System::Call '*(i 68, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0, i 0) p .r7'
  System::Call '*(i 0, i 0, i 0, i 0) p .r8'
  StrCpy $9 '"$INSTDIR\${PACK_TITLE}.exe"'
  System::Call 'advapi32::CreateProcessWithTokenW(p r6, i 0, w "$INSTDIR\${PACK_TITLE}.exe", w r9, i 0, p 0, w "$INSTDIR\current", p r7, p r8) i .r5'
  ${If} $5 != 0
    System::Call '*$8(p .r0, p .r1)'
    ${If} $0 != 0
      System::Call 'kernel32::CloseHandle(p r0)'
    ${EndIf}
    ${If} $1 != 0
      System::Call 'kernel32::CloseHandle(p r1)'
    ${EndIf}
  ${EndIf}
  System::Free $7
  System::Free $8
  System::Call 'kernel32::CloseHandle(p r6)'
  ${If} $5 != 0
    Goto done
  ${EndIf}

fallback_exec:
  Exec '"$INSTDIR\${PACK_TITLE}.exe"'

done:
  Pop $9
  Pop $8
  Pop $7
  Pop $6
  Pop $5
  Pop $4
  Pop $3
  Pop $2
  Pop $1
  Pop $0
FunctionEnd

Function PageDirectoryPre
  ${If} $IsUpgrade == 1
    Abort
  ${EndIf}
FunctionEnd

Function PageDirectoryLeave
  Call ValidateInstallDir
  ${If} $ValidationError != ""
    MessageBox MB_OK|MB_ICONEXCLAMATION "$ValidationError"
    Abort
  ${EndIf}
FunctionEnd

Section "Install"
  Call EnsureTargetNotRunning

  ; Replace current\ wholesale on upgrade so removed files from older versions do not linger.
  ; packages\ is intentionally preserved so Velopack keeps its cached base .nupkg for deltas.
  ${If} ${FileExists} "$INSTDIR\current\*.*"
    RMDir /r "$INSTDIR\current"
  ${EndIf}

  SetOutPath "$INSTDIR"
  File "${STAGE_DIR}\Update.exe"
  File "${STAGE_DIR}\${PACK_TITLE}.exe"

  SetOutPath "$INSTDIR\current"
  File /r "${STAGE_DIR}\current\*"

  CreateDirectory "$INSTDIR\packages"

  ; Shortcuts match Velopack 1.3 conventions so Update.exe --uninstall removes them cleanly.
  SetOutPath "$INSTDIR\current"
  CreateShortCut "$SMPROGRAMS\${PACK_TITLE}.lnk" "$INSTDIR\current\${MAIN_EXE}" "" "$INSTDIR\current\${MAIN_EXE}" 0
  CreateShortCut "$DESKTOP\${PACK_TITLE}.lnk" "$INSTDIR\current\${MAIN_EXE}" "" "$INSTDIR\current\${MAIN_EXE}" 0

  ; Write Velopack-compatible per-user Uninstall registration (delegates uninstall to Update.exe).
  WriteRegStr HKCU "${UNINST_REG_KEY}" "DisplayName" "${PACK_TITLE}"
  WriteRegStr HKCU "${UNINST_REG_KEY}" "DisplayVersion" "${PACK_VERSION}"
  WriteRegStr HKCU "${UNINST_REG_KEY}" "Publisher" "${PACK_AUTHORS}"
  WriteRegStr HKCU "${UNINST_REG_KEY}" "DisplayIcon" "$INSTDIR\current\${MAIN_EXE}"
  WriteRegStr HKCU "${UNINST_REG_KEY}" "InstallLocation" "$INSTDIR"
  ; Omit InstallDate so Windows derives the installed date from this Uninstall key's LastWriteTime.
  ; Clear any stale value left by older installers or Velopack in-app updates.
  DeleteRegValue HKCU "${UNINST_REG_KEY}" "InstallDate"
  ClearErrors
  WriteRegDWORD HKCU "${UNINST_REG_KEY}" "EstimatedSize" ${ESTIMATED_SIZE_KB}
  WriteRegDWORD HKCU "${UNINST_REG_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_REG_KEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${UNINST_REG_KEY}" "Language" 1033
  WriteRegStr HKCU "${UNINST_REG_KEY}" "UninstallString" '"$INSTDIR\Update.exe" --uninstall'
  WriteRegStr HKCU "${UNINST_REG_KEY}" "QuietUninstallString" '"$INSTDIR\Update.exe" --uninstall --silent'

  ; Run Velopack install hook to register the axmolhub: URI scheme, stamp the Start Menu
  ; shortcut AppUserModelID for Windows toast notifications, and clear stale MuiCache entries.
  ClearErrors
  ExecWait '"$INSTDIR\current\${MAIN_EXE}" --veloapp-install ${PACK_VERSION}' $0
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "$(ErrInstallHookStart)" /SD IDOK
    SetErrorLevel 4
    Abort
  ${ElseIf} $0 != 0
    MessageBox MB_OK|MB_ICONSTOP "$(ErrInstallHookFailed)" /SD IDOK
    SetErrorLevel $0
    Abort
  ${EndIf}

  System::Call "shell32::SHChangeNotify(i,i,i,i) (${SHCNE_ASSOCCHANGED}, ${SHCNF_FLUSH}, 0, 0)"
SectionEnd
