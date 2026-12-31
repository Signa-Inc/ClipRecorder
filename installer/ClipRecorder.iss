#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

[Setup]
AppId={{39B66DC4-5946-4B3B-8254-E84A695CD6AF}
AppName=ClipRecorder
AppVersion={#AppVersion}
AppPublisher=Signa Inc
VersionInfoVersion={#AppVersion}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={localappdata}\Programs\Ghostclip
UsePreviousAppDir=yes
DisableDirPage=no
DisableProgramGroupPage=yes
DisableStartupPrompt=yes
DirExistsWarning=no
WizardStyle=modern
SetupIconFile=..\assets\ghostclip.ico
UninstallDisplayIcon={app}\Ghostclip.exe
; Закрываем только свою копию через prepare.ps1.
CloseApplications=no
RestartApplications=no
OutputDir=..\artifacts
OutputBaseFilename=ClipRecorder_Setup
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
; Первым в архиве, чтобы извлечение перед установкой не требовало распаковки программы.
Source: "prepare.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\artifacts\package\app\*"; DestDir: "{app}"; Excludes: "ffmpeg\*,ffmpeg.exe,ffprobe.exe"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\artifacts\package\LICENSE-Ghostclip.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\artifacts\package\report.bat"; DestDir: "{app}"; Flags: ignoreversion
; Эти файлы появляются только при установке. Inno учитывает их при удалении.
Source: "{tmp}\ffmpeg.exe"; DestDir: "{app}\ffmpeg"; ExternalSize: 0; Flags: external ignoreversion
Source: "{tmp}\ffprobe.exe"; DestDir: "{app}\ffmpeg"; ExternalSize: 0; Flags: external ignoreversion

[InstallDelete]
; Убираем старый ярлык install.bat и библиотеку прежнего механизма обновлений.
Type: files; Name: "{userprograms}\Ghostclip.lnk"
Type: files; Name: "{app}\Velopack.dll"

[Icons]
Name: "{userprograms}\ClipRecorder"; Filename: "{app}\Ghostclip.exe"; WorkingDir: "{app}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "Ghostclip"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\Ghostclip.exe"; WorkingDir: "{app}"; Flags: nowait

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\prepare.ps1"" -Target ""{app}"" -StopOnly"; Flags: runhidden waituntilterminated; RunOnceId: "StopRecorder"

[UninstallDelete]
; Временные куски записи экрана. Настройки и готовые видео остаются.
Type: filesandordirs; Name: "{localappdata}\GhostclipData\Buffer"

[Code]
var
  AppDir: String;
  Installed: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Params: String;
begin
  Result := '';
  AppDir := ExpandConstant('{app}');
  ExtractTemporaryFile('prepare.ps1');
  Params := ExpandConstant('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{tmp}\prepare.ps1" -Target "{app}" -Stage "{tmp}"');
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params,
    ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
  begin
    Result := 'Не удалось подготовить ClipRecorder. Проверьте доступность winget, .NET 10 Desktop Runtime и FFmpeg и повторите установку.';
    Log(Result + ' Код: ' + IntToStr(Code));
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssDone then Installed := True;
end;

// Тихое обновление не удалось, а программа уже вышла ради него: запускаем прежнюю и говорим об этом.
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  if Installed or not WizardSilent or (AppDir = '') then Exit;
  if not FileExists(AppDir + '\Ghostclip.exe') then Exit;
  Exec(AppDir + '\Ghostclip.exe', '', AppDir, SW_SHOWNORMAL, ewNoWait, Code);
  MsgBox('ClipRecorder не удалось обновить. Запущена прежняя версия, попробуйте позже.', mbError, MB_OK);
end;
