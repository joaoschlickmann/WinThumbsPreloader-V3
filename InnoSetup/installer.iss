#define MyAppName "WinThumbsPreloader"
#define MyAppReleaseDirectory "..\WinThumbsPreloader\WinThumbsPreloader\bin\Release\net10.0-windows7.0\win-x64"
#define MyAppFilename MyAppName + ".exe"
#define MyAppFilepath MyAppReleaseDirectory + "\" + MyAppFilename
#define MyAppConfig  MyAppReleaseDirectory + "\" + MyAppName
#define MyCodecsDir  MyAppReleaseDirectory + "\Codecs"
#define MyWebUiDir   MyAppReleaseDirectory + "\wwwroot"
#dim Version[4]
#expr GetVersionComponents(MyAppFilepath, Version[0], Version[1], Version[2], Version[3])
#define MyAppVersion Str(Version[0]) + "." + Str(Version[1]) + "." + Str(Version[2])
#define MyAppPublisher1 "Dmitry Bruhov"
#define MyAppPublisher2 "Mutahar Farooq"
#define MyAppPublisher3 "João Schlickmann"
#define MyAppId "CF49DD18-AA76-4E79-97C2-4FEAED1AED5F"

[Setup]
AppCopyright=Copyright (c) 2018 {#MyAppPublisher1}, Copyright (c) 2026 {#MyAppPublisher2}, {#MyAppPublisher3}
AppId={#MyAppId}
AppMutex=Local\{#MyAppName}_SingleInstance_v3_{#MyAppId}_Mutex
AppName={#MyAppName}
AppPublisher={#MyAppPublisher1}, {#MyAppPublisher2}, {#MyAppPublisher3}
AppPublisherURL=https://github.com/joaoschlickmann/WinThumbsPreloader-V3
AppSupportURL=https://github.com/joaoschlickmann/WinThumbsPreloader-V3/issues
AppUpdatesURL=https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases
AppVerName={#MyAppName} {#MyAppVersion}
AppVersion={#MyAppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ChangesEnvironment=yes
DefaultDirName={commonpf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=admin
DisableDirPage=yes
UsePreviousAppDir=no
DirExistsWarning=no
DisableReadyPage=yes
DisableProgramGroupPage=yes
LicenseFile=license.txt
MinVersion=10.0
OutputBaseFilename={#MyAppName}-{#MyAppVersion}-setup
OutputDir=Output
ShowLanguageDialog=no
UninstallDisplayIcon={app}\{#MyAppFilename}
UninstallDisplayName={#MyAppName}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
WizardImageFile=WizardImageFile.bmp
WizardImageStretch=no
WizardSmallImageFile=WizardSmallImageFile.bmp
SolidCompression=yes
Compression=lzma2/max
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll

[Languages]
Name: en; MessagesFile: "compiler:Default.isl"
Name: ru; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
; Context menu items
en.PreloadThumbnails=Preload thumbnails
ru.PreloadThumbnails=Загрузить эскизы

en.PreloadThumbnailsRecursively=Preload thumbnails recursively
ru.PreloadThumbnailsRecursively=Загрузить эскизы включая подпапки

[InstallDelete]
Type: filesandordirs; Name: "{app}\wwwroot"

[Files]
; Core app files
Source: "{#MyAppFilepath}";               DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppConfig}.dll";             DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppConfig}.deps.json";       DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppConfig}.runtimeconfig.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppConfig}.dll.config";    DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppReleaseDirectory}\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppReleaseDirectory}\ru\*.resources.dll"; DestDir: "{app}\Languages\ru"; Flags: ignoreversion
Source: "{#MyAppReleaseDirectory}\Microsoft.Win32.TaskScheduler.dll"; DestDir: "{app}"; Flags: ignoreversion
; Built-in native thumbnail codecs (COM out-of-process surrogate DLLs)
Source: "{#MyCodecsDir}\WinThumbsCodecs.dll"; DestDir: "{app}\Codecs"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#MyCodecsDir}\pdfium.dll";         DestDir: "{app}\Codecs"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#MyCodecsDir}\PDFIUM-LICENSE.txt"; DestDir: "{app}\Codecs"; Flags: ignoreversion
; WebView2 bindings and embedded WebUI static assets
Source: "{#MyAppReleaseDirectory}\Microsoft.Web.WebView2.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppReleaseDirectory}\Microsoft.Web.WebView2.WinForms.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppReleaseDirectory}\Microsoft.Web.WebView2.Wpf.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MyAppReleaseDirectory}\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#MyAppReleaseDirectory}\runtimes\win-x64\native\WebView2Loader.dll"; DestDir: "{app}\runtimes\win-x64\native"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#MyWebUiDir}\*"; DestDir: "{app}\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{commonprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppFilename}"

[Run]
Filename: "{app}\{#MyAppFilename}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall runasoriginaluser skipifsilent
Filename: "{app}\{#MyAppFilename}"; Flags: nowait runasoriginaluser skipifnotsilent; Check: CmdLineParamExists('/AUTOLAUNCH')
Filename: "{app}\{#MyAppFilename}"; Parameters: "-startminimized"; Flags: nowait runasoriginaluser skipifnotsilent; Check: CmdLineParamExists('/AUTOLAUNCHMINIMIZED')

[UninstallRun]
Filename: "{app}\{#MyAppFilename}"; Parameters: "-uninstall-codecs"; Flags: runhidden waituntilterminated; RunOnceId: "UninstallCodecs"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""WinThumbsPreloaderTask"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "RemovePreloadTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""WinThumbsPreloaderOrphanCleanup"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveOrphanCleanupTask"

[Registry]
; ---- Directory context menu ----
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}"; Flags: uninsdeletekey
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{#MyAppName}"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}"; ValueType: string; ValueName: "ExtendedSubCommandsKey"; ValueData: "Directory\shell\{#MyAppName}"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell"

Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell\Preload"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:PreloadThumbnails}"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell\Preload"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell\Preload\command"; ValueType: string; ValueData: """{app}\{#MyAppFilename}"" -m ""%V"""

Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell\PreloadRecursively"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:PreloadThumbnailsRecursively}"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell\PreloadRecursively"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Directory\shell\{#MyAppName}\Shell\PreloadRecursively\command"; ValueType: string; ValueData: """{app}\{#MyAppFilename}"" -m -r ""%V"""

; ---- Directory background context menu ----
Root: "HKCR"; Subkey: "Directory\Background\shell\{#MyAppName}"; Flags: uninsdeletekey
Root: "HKCR"; Subkey: "Directory\Background\shell\{#MyAppName}"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{#MyAppName}"
Root: "HKCR"; Subkey: "Directory\Background\shell\{#MyAppName}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Directory\Background\shell\{#MyAppName}"; ValueType: string; ValueName: "ExtendedSubCommandsKey"; ValueData: "Directory\Background\ContextMenus\Menu{#MyAppName}"

Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}"; Flags: uninsdeletekey
Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}\shell\Preload"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:PreloadThumbnails}"
Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}\shell\Preload"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}\shell\Preload\command"; ValueType: string; ValueData: """{app}\{#MyAppFilename}"" -m ""%V"""

Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}\shell\PreloadRecursively"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:PreloadThumbnailsRecursively}"
Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}\shell\PreloadRecursively"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Directory\Background\ContextMenus\Menu{#MyAppName}\shell\PreloadRecursively\command"; ValueType: string; ValueData: """{app}\{#MyAppFilename}"" -m -r ""%V"""

; ---- Drive context menu ----
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}"; Flags: uninsdeletekey
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{#MyAppName}"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}"; ValueType: string; ValueName: "ExtendedSubCommandsKey"; ValueData: "Drive\shell\{#MyAppName}"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell"

Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell\Preload"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:PreloadThumbnails}"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell\Preload"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell\Preload\command"; ValueType: string; ValueData: """{app}\{#MyAppFilename}"" -m ""%V"""
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell\PreloadRecursively"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:PreloadThumbnailsRecursively}"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell\PreloadRecursively"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppFilename}"",0"
Root: "HKCR"; Subkey: "Drive\shell\{#MyAppName}\Shell\PreloadRecursively\command"; ValueType: string; ValueData: """{app}\{#MyAppFilename}"" -m -r ""%V"""

Root: "HKLM"; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; ValueType: expandsz; ValueName: "Path"; ValueData: "{olddata};{app}"; Check: not IsInPath(ExpandConstant('{app}'))

; ---- Prevent Windows Automatic Maintenance (SilentCleanup) from wiping the thumbnail cache ----
Root: "HKLM"; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache"; ValueType: dword; ValueName: "Autorun"; ValueData: "0"
Root: "HKLM"; Subkey: "SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache"; ValueType: dword; ValueName: "Autorun"; ValueData: "0"

; ---- Clean up any legacy HKLM Run entry (app manages per-user HKCU startup cleanly under the interactive user profile) ----
Root: "HKLM"; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "{#MyAppName}"; Flags: dontcreatekey deletevalue

[Code]
const
  EVENT_MODIFY_STATE = $0002;
  WTP_INVALID_FILE_ATTRIBUTES = $FFFFFFFF;
  WTP_FILE_ATTRIBUTE_DIRECTORY = $0010;
  WTP_FILE_ATTRIBUTE_REPARSE_POINT = $0400;

function OpenEventW(dwDesiredAccess: Cardinal; bInheritHandle: BOOL; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
function GetFileAttributesW(lpFileName: string): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

procedure SignalRunningInstanceShutdown();
var
  EventHandle: THandle;
  Retries: Integer;
begin
  EventHandle := OpenEventW(EVENT_MODIFY_STATE, False, 'Local\{#MyAppName}_SingleInstance_v3_{#MyAppId}_Shutdown');
  if EventHandle <> 0 then
  begin
    SetEvent(EventHandle);
    CloseHandle(EventHandle);
    for Retries := 1 to 40 do
    begin
      if not CheckForMutexes('Local\{#MyAppName}_SingleInstance_v3_{#MyAppId}_Mutex') then
        Break;
      Sleep(100);
    end;
  end;
end;

function CmdLineParamExists(const Value: string): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Value) = 0 then
    begin
      Result := True;
      Exit;
    end;
end;

function NormalizeDirPath(const DirPath: string): string;
begin
  Result := RemoveBackslashUnlessRoot(Trim(RemoveQuotes(DirPath)));
end;

function IsReparsePointPath(const PathValue: string): Boolean;
var
  Attr: Cardinal;
begin
  Attr := GetFileAttributesW(PathValue);
  Result := (Attr <> WTP_INVALID_FILE_ATTRIBUTES) and ((Attr and WTP_FILE_ATTRIBUTE_REPARSE_POINT) <> 0);
end;

function HasNoReparsePointInHierarchy(const TargetPath: string): Boolean;
var
  Current, ParentDir: string;
begin
  Current := NormalizeDirPath(TargetPath);
  if Current = '' then
  begin
    Result := False;
    Exit;
  end;

  Result := True;
  while Length(Current) > 3 do
  begin
    if IsReparsePointPath(Current) then
    begin
      Result := False;
      Exit;
    end;

    ParentDir := NormalizeDirPath(ExtractFileDir(Current));
    if (ParentDir = '') or (CompareText(ParentDir, Current) = 0) then
      Break;
    Current := ParentDir;
  end;
end;

procedure DeleteFileIfSafeRegular(const FilePath: string);
var
  Attr: Cardinal;
begin
  if (FilePath = '') or (not HasNoReparsePointInHierarchy(ExtractFileDir(FilePath))) then
    Exit;

  Attr := GetFileAttributesW(FilePath);
  if Attr = WTP_INVALID_FILE_ATTRIBUTES then
    Exit;

  if ((Attr and WTP_FILE_ATTRIBUTE_DIRECTORY) = 0) and ((Attr and WTP_FILE_ATTRIBUTE_REPARSE_POINT) = 0) then
    DeleteFile(FilePath);
end;

procedure DeleteUninstallerArtifactsIfSafe(const DirPath: string);
var
  FindRec: TFindRec;
  FullFilePath: string;
begin
  if FindFirst(AddBackslash(DirPath) + 'unins00*.*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and WTP_FILE_ATTRIBUTE_DIRECTORY) = 0) and
           ((FindRec.Attributes and WTP_FILE_ATTRIBUTE_REPARSE_POINT) = 0) then
        begin
          FullFilePath := AddBackslash(DirPath) + FindRec.Name;
          DeleteFileIfSafeRegular(FullFilePath);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function IsUnderMachineProgramFiles(const DirPath: string): Boolean;
var
  NormPath, Pf64, Pf32: string;
begin
  Result := False;
  NormPath := NormalizeDirPath(DirPath);
  if NormPath = '' then
    Exit;

  Pf64 := NormalizeDirPath(ExpandConstant('{commonpf}'));
  if (Pf64 <> '') and (CompareText(Copy(NormPath, 1, Length(Pf64) + 1), AddBackslash(Pf64)) = 0) then
  begin
    Result := True;
    Exit;
  end;

  Pf32 := NormalizeDirPath(ExpandConstant('{commonpf32}'));
  if (Pf32 <> '') and (CompareText(Copy(NormPath, 1, Length(Pf32) + 1), AddBackslash(Pf32)) = 0) then
    Result := True;
end;

procedure CleanupAlternateDirectory(const CandidateDir, CanonicalDir: string);
var
  NormCandidate, NormCanonical, LangDir, RuLangDir, CodecsDir: string;
  RuntimesDir, Win64Dir, NativeDir, WwwRootDir: string;
begin
  NormCandidate := NormalizeDirPath(CandidateDir);
  NormCanonical := NormalizeDirPath(CanonicalDir);

  if (NormCandidate = '') or (Length(NormCandidate) <= 3) or (CompareText(NormCandidate, NormCanonical) = 0) then
    Exit;

  if not IsUnderMachineProgramFiles(NormCandidate) then
    Exit;

  if CompareText(ExtractFileName(NormCandidate), '{#MyAppName}') <> 0 then
    Exit;

  if (not DirExists(NormCandidate)) or (not HasNoReparsePointInHierarchy(NormCandidate)) then
    Exit;

  { Delete only allowlisted application files without executing untrusted binaries or traversing reparse points }
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + '{#MyAppFilename}');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + '{#MyAppName}.dll');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + '{#MyAppName}.deps.json');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + '{#MyAppName}.runtimeconfig.json');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + '{#MyAppName}.dll.config');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + '{#MyAppName}.exe.config');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'Microsoft.Win32.TaskScheduler.dll');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'Microsoft.Web.WebView2.Core.dll');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'Microsoft.Web.WebView2.WinForms.dll');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'Microsoft.Web.WebView2.Wpf.dll');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'WebView2Loader.dll');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'LICENSE.txt');
  DeleteFileIfSafeRegular(AddBackslash(NormCandidate) + 'icon.ico');
  DeleteUninstallerArtifactsIfSafe(NormCandidate);

  LangDir := AddBackslash(NormCandidate) + 'Languages';
  RuLangDir := AddBackslash(LangDir) + 'ru';
  if DirExists(RuLangDir) and HasNoReparsePointInHierarchy(RuLangDir) then
  begin
    DeleteFileIfSafeRegular(AddBackslash(RuLangDir) + '{#MyAppName}.resources.dll');
    RemoveDir(RuLangDir);
  end;

  if DirExists(LangDir) and HasNoReparsePointInHierarchy(LangDir) then
    RemoveDir(LangDir);

  CodecsDir := AddBackslash(NormCandidate) + 'Codecs';
  if DirExists(CodecsDir) and HasNoReparsePointInHierarchy(CodecsDir) then
  begin
    DeleteFileIfSafeRegular(AddBackslash(CodecsDir) + 'WinThumbsCodecs.dll');
    DeleteFileIfSafeRegular(AddBackslash(CodecsDir) + 'pdfium.dll');
    DeleteFileIfSafeRegular(AddBackslash(CodecsDir) + 'PDFIUM-LICENSE.txt');
    RemoveDir(CodecsDir);
  end;

  RuntimesDir := AddBackslash(NormCandidate) + 'runtimes';
  Win64Dir := AddBackslash(RuntimesDir) + 'win-x64';
  NativeDir := AddBackslash(Win64Dir) + 'native';
  if DirExists(NativeDir) and HasNoReparsePointInHierarchy(NativeDir) then
  begin
    DeleteFileIfSafeRegular(AddBackslash(NativeDir) + 'WebView2Loader.dll');
    RemoveDir(NativeDir);
  end;

  if DirExists(Win64Dir) and HasNoReparsePointInHierarchy(Win64Dir) then
    RemoveDir(Win64Dir);

  if DirExists(RuntimesDir) and HasNoReparsePointInHierarchy(RuntimesDir) then
    RemoveDir(RuntimesDir);

  WwwRootDir := AddBackslash(NormCandidate) + 'wwwroot';
  if DirExists(WwwRootDir) and HasNoReparsePointInHierarchy(WwwRootDir) then
  begin
    DeleteFileIfSafeRegular(AddBackslash(WwwRootDir) + 'index.html');
    DeleteFileIfSafeRegular(AddBackslash(WwwRootDir) + 'theme-init.js');
    DeleteFileIfSafeRegular(AddBackslash(WwwRootDir) + 'favicon.svg');
    RemoveDir(WwwRootDir);
  end;

  RemoveDir(NormCandidate);
end;

procedure CheckAndRemoveMachineUninstallLocation(const RootKey: Integer; const SubKey, CanonicalDir: string);
var
  OldDir: string;
begin
  if (RootKey <> HKLM) and (RootKey <> HKLM32) then
    Exit;

  if RegQueryStringValue(RootKey, SubKey, 'InstallLocation', OldDir) then
    CleanupAlternateDirectory(OldDir, CanonicalDir);

  if RegQueryStringValue(RootKey, SubKey, 'Inno Setup: App Path', OldDir) then
    CleanupAlternateDirectory(OldDir, CanonicalDir);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  CanonicalDir: string;
begin
  CanonicalDir := ExpandConstant('{app}');

  { 1. Signal running v3.2.0+ GUI instance via named IPC event and wait up to 4 s for clean exit }
  SignalRunningInstanceShutdown();

  { 2. Force-terminate any remaining preloader/GUI processes (including legacy v3.1.x instances) }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM "{#MyAppFilename}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  { 3. Clean machine-owned previous installation paths (never touch user-writable directories or HKCU while elevated) }
  CheckAndRemoveMachineUninstallLocation(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#MyAppId}_is1', CanonicalDir);
  CheckAndRemoveMachineUninstallLocation(HKLM32, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#MyAppId}_is1', CanonicalDir);
  CleanupAlternateDirectory(ExpandConstant('{commonpf32}\{#MyAppName}'), CanonicalDir);

  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  SignalRunningInstanceShutdown();
  Result := True;
end;

function HasValidWebView2Version(const RootKey: Integer; const SubKey: string): Boolean;
var
  VersionValue: string;
begin
  Result := False;
  if RegQueryStringValue(RootKey, SubKey, 'pv', VersionValue) then
  begin
    VersionValue := Trim(VersionValue);
    Result := (VersionValue <> '') and (VersionValue <> '0.0.0.0');
  end;
end;

function IsWebView2RuntimeInstalled(): Boolean;
var
  WebView2RegKey: string;
begin
  WebView2RegKey := 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  Result :=
    HasValidWebView2Version(HKLM, WebView2RegKey) or
    HasValidWebView2Version(HKLM32, WebView2RegKey) or
    HasValidWebView2Version(HKCU, WebView2RegKey);
end;

procedure InitializeWizard();
begin
  if (not IsWebView2RuntimeInstalled()) and (not WizardSilent()) then
  begin
    SuppressibleMsgBox(
      'Microsoft Edge WebView2 Runtime was not detected on this system.' + #13#10#13#10 +
      'WinThumbsPreloader will install normally and automatically fall back to the classic desktop UI until the Microsoft Edge WebView2 Runtime is installed.',
      mbInformation,
      MB_OK,
      IDOK
    );
  end;
end;

function IsInPath(Dir: string): Boolean;
var
  CurrentPath, NormDir, Segment: string;
  P: Integer;
begin
  Result := False;
  NormDir := NormalizeDirPath(Dir);
  if NormDir = '' then
    Exit;

  if not RegQueryStringValue(HKLM,
     'SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
     'Path', CurrentPath) then
    Exit;

  while CurrentPath <> '' do
  begin
    P := Pos(';', CurrentPath);
    if P > 0 then
    begin
      Segment := NormalizeDirPath(Copy(CurrentPath, 1, P - 1));
      Delete(CurrentPath, 1, P);
    end
    else
    begin
      Segment := NormalizeDirPath(CurrentPath);
      CurrentPath := '';
    end;

    if (Segment <> '') and (CompareText(Segment, NormDir) = 0) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

procedure RemoveFromPath(const Dir: string);
var
  CurrentPath, NewPath, NormDir, RawSegment, NormSegment: string;
  P: Integer;
  Modified: Boolean;
begin
  NormDir := NormalizeDirPath(Dir);
  if NormDir = '' then
    Exit;

  if not RegQueryStringValue(HKLM,
     'SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
     'Path', CurrentPath) then
    Exit;

  NewPath := '';
  Modified := False;
  while CurrentPath <> '' do
  begin
    P := Pos(';', CurrentPath);
    if P > 0 then
    begin
      RawSegment := Copy(CurrentPath, 1, P - 1);
      Delete(CurrentPath, 1, P);
    end
    else
    begin
      RawSegment := CurrentPath;
      CurrentPath := '';
    end;

    NormSegment := NormalizeDirPath(RawSegment);
    if (NormSegment <> '') and (CompareText(NormSegment, NormDir) = 0) then
    begin
      Modified := True;
    end
    else if RawSegment <> '' then
    begin
      if NewPath <> '' then
        NewPath := NewPath + ';';
      NewPath := NewPath + RawSegment;
    end;
  end;

  if Modified then
  begin
    RegWriteExpandStringValue(HKLM,
      'SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
      'Path', NewPath);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveFromPath(ExpandConstant('{app}'));
end;
