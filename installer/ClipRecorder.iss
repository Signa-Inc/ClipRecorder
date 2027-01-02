#ifndef AppVersion
  #define AppVersion "1.5.0"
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
const
  SearchLimit = 8000;   // мс: дольше не ищем, папку можно указать самому
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{39B66DC4-5946-4B3B-8254-E84A695CD6AF}_is1';

var
  AppDir: String;
  Installed: Boolean;
  ModePage: TInputOptionWizardPage;
  FoundPage: TWizardPage;
  FoundList: TNewComboBox;
  FoundNote: TNewStaticText;
  Searched: Boolean;
  SearchStarted: Cardinal;

function GetTickCount: Cardinal; external 'GetTickCount@kernel32.dll stdcall';

// Папка с программой: трей и рекордер рядом. Папка app из распакованного архива это ещё не установка.
function IsProgram(Dir: String): Boolean;
begin
  Result := FileExists(AddBackslash(Dir) + 'Ghostclip.exe') and FileExists(AddBackslash(Dir) + 'Ghostclip.Worker.exe')
    and not FileExists(AddBackslash(ExtractFileDir(Dir)) + 'install.bat');
end;

procedure Remember(Dir: String);
var
  I: Integer;
begin
  if Dir = '' then Exit;
  Dir := RemoveBackslashUnlessRoot(Dir);
  if not IsProgram(Dir) then Exit;
  for I := 0 to FoundList.Items.Count - 1 do
    if CompareText(FoundList.Items[I], Dir) = 0 then Exit;
  FoundList.Items.Add(Dir);
end;

// Запись автозапуска показывает, откуда программа запускается сейчас.
procedure RememberAutostart;
var
  Command: String;
  Quote: Integer;
begin
  if not RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Ghostclip', Command) then Exit;
  if Copy(Command, 1, 1) = '"' then
  begin
    Delete(Command, 1, 1);
    Quote := Pos('"', Command);
    if Quote > 0 then Command := Copy(Command, 1, Quote - 1);
  end;
  Remember(ExtractFileDir(Command));
end;

procedure Look(Dir: String; Depth: Integer);
var
  Found: TFindRec;
begin
  if GetTickCount - SearchStarted > SearchLimit then Exit;
  if IsProgram(Dir) then
  begin
    Remember(Dir);
    Exit;
  end;
  if Depth = 0 then Exit;
  if not FindFirst(AddBackslash(Dir) + '*', Found) then Exit;
  try
    repeat
      // Только обычные папки: скрытые, системные и ссылки пропускаем, как и заведомо чужие.
      if (Found.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and (Found.Attributes and ($2 or $4 or $400) = 0)
        and (Found.Name <> '.') and (Found.Name <> '..') and (CompareText(Found.Name, 'Windows') <> 0)
        and (CompareText(Found.Name, 'AppData') <> 0) and (CompareText(Found.Name, 'node_modules') <> 0) then
        Look(AddBackslash(Dir) + Found.Name, Depth - 1);
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

// "1.4.0.0" из файла показываем как "1.4.0".
function VersionIn(Dir: String): String;
begin
  if not GetVersionNumbersString(AddBackslash(Dir) + 'Ghostclip.exe', Result) then Result := '';
  if Copy(Result, Length(Result) - 1, 2) = '.0' then Delete(Result, Length(Result) - 1, 2);
end;

procedure Describe;
begin
  if FoundList.ItemIndex < 0 then
    FoundNote.Caption := 'Программа сама не нашлась. Укажите папку, где лежит Ghostclip.exe, или вернитесь назад и выберите «Установить».'
  else
    FoundNote.Caption := 'Стоит версия ' + VersionIn(FoundList.Items[FoundList.ItemIndex]) + ', поставится {#AppVersion}. Если нужна другая папка, выберите её из списка или укажите сами.';
end;

procedure Picked(Sender: TObject);
begin
  Describe;
end;

procedure Search;
var
  Previous: String;
  Letter: Integer;
  Progress: TOutputProgressWizardPage;
begin
  if Searched then Exit;
  Searched := True;
  Progress := CreateOutputProgressPage('Ищу программу', 'Смотрю, где она уже стоит. Это несколько секунд.');
  Progress.Show;
  try
    SearchStarted := GetTickCount;
    if RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', Previous) then Remember(Previous);
    RememberAutostart;
    Progress.SetProgress(1, 5);
    Look(ExpandConstant('{localappdata}\Programs'), 2);
    Look(ExpandConstant('{userdesktop}'), 3);
    Progress.SetProgress(2, 5);
    Look(ExpandConstant('{%USERPROFILE}\Downloads'), 3);
    Look(ExpandConstant('{userdocs}'), 3);
    Progress.SetProgress(3, 5);
    for Letter := Ord('C') to Ord('Z') do
      if DirExists(Chr(Letter) + ':\') then Look(Chr(Letter) + ':\', 3);
    Progress.SetProgress(5, 5);
  finally
    Progress.Hide;
  end;
  if FoundList.Items.Count > 0 then FoundList.ItemIndex := 0;
  Describe;
end;

procedure Browse(Sender: TObject);
var
  Dir: String;
begin
  Dir := FoundList.Text;
  if not BrowseForFolder('Папка с программой', Dir, False) then Exit;
  if not IsProgram(Dir) then
  begin
    MsgBox('В этой папке нет программы: нужна та, где лежит Ghostclip.exe.', mbError, MB_OK);
    Exit;
  end;
  Remember(Dir);
  FoundList.ItemIndex := FoundList.Items.IndexOf(RemoveBackslashUnlessRoot(Dir));
  Describe;
end;

procedure InitializeWizard;
var
  Button: TNewButton;
begin
  ModePage := CreateInputOptionPage(wpWelcome, 'Что сделать', 'Поставить программу или обновить ту, что уже есть', '', True, False);
  ModePage.Add('Установить программу');
  ModePage.Add('Обновить уже установленную');
  ModePage.SelectedValueIndex := 0;
  if RegKeyExists(HKCU, UninstallKey) or IsProgram(ExpandConstant('{localappdata}\Programs\Ghostclip')) then
    ModePage.SelectedValueIndex := 1;

  FoundPage := CreateCustomPage(ModePage.ID, 'Где стоит программа', 'Обновление заменит файлы в этой папке, записи и настройки останутся');
  FoundNote := TNewStaticText.Create(FoundPage);
  FoundNote.Parent := FoundPage.Surface;
  FoundNote.AutoSize := False;
  FoundNote.WordWrap := True;
  FoundNote.Width := FoundPage.SurfaceWidth;
  FoundNote.Height := ScaleY(48);
  FoundList := TNewComboBox.Create(FoundPage);
  FoundList.Parent := FoundPage.Surface;
  FoundList.Style := csDropDownList;
  FoundList.Top := ScaleY(56);
  FoundList.Width := FoundPage.SurfaceWidth;
  FoundList.OnChange := @Picked;
  Button := TNewButton.Create(FoundPage);
  Button.Parent := FoundPage.Surface;
  Button.Caption := 'Указать папку…';
  Button.Top := ScaleY(92);
  Button.Width := ScaleX(140);
  Button.Height := ScaleY(26);
  Button.OnClick := @Browse;
end;

function Updating: Boolean;
begin
  Result := ModePage.SelectedValueIndex = 1;
end;

// Тихое обновление из самой программы берёт папку из /DIR: искать и спрашивать некого.
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  if WizardSilent then Result := (PageID = ModePage.ID) or (PageID = FoundPage.ID)
  else Result := ((PageID = FoundPage.ID) and not Updating) or ((PageID = wpSelectDir) and Updating);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if not WizardSilent and (CurPageID = FoundPage.ID) then Search;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if WizardSilent or (CurPageID <> FoundPage.ID) then Exit;
  if FoundList.ItemIndex < 0 then
  begin
    MsgBox('Укажите папку с программой или вернитесь назад и выберите «Установить».', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  WizardForm.DirEdit.Text := FoundList.Items[FoundList.ItemIndex];
end;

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
