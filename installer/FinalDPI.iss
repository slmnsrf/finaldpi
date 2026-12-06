; FinalDPI installer (Inno Setup 7). Built by build/publish.ps1:
;   ISCC /DAppVersion=x.y.z /DStageDir=<out/stage> installer/FinalDPI.iss
; Installs files + the FinalDPI service, hands the owner claim to the app (A17).
; It never stops or removes other bypass tools: the app asks for consent (A16).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef StageDir
  #define StageDir "..\out\stage"
#endif

[Setup]
AppId={{6B0F3C1E-4E0B-4D5B-9C1E-F1A1D0DB1A2C}
AppName=FinalDPI
AppVersion={#AppVersion}
AppPublisher=FinalDPI contributors
DefaultDirName={autopf}\FinalDPI
DisableProgramGroupPage=yes
DisableDirPage=auto
OutputBaseFilename=FinalDPI-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.17763
WizardStyle=modern
UninstallDisplayName=FinalDPI
UninstallDisplayIcon={app}\FinalDPI.exe
CloseApplications=no
#ifexist "..\src\FinalDPI.App\Assets\FinalDPI.ico"
SetupIconFile=..\src\FinalDPI.App\Assets\FinalDPI.ico
#endif

[Languages]
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
tr.LaunchApp=FinalDPI'yi aç
en.LaunchApp=Open FinalDPI
tr.OtherTools=Bu bilgisayarda başka bir bağlantı aracı çalışıyor (%1). Kurulum ona dokunmaz; FinalDPI açıldığında onu geçici olarak durdurmak için izin ister.
en.OtherTools=Another connection tool is running on this computer (%1). Setup won't touch it; FinalDPI will ask before pausing it.
tr.KeepLists=Sitelerin ve ayarların saklansın mı?%n%nEvet: yeniden kurarsan aynen geri gelir.%nHayır: hepsi silinir.
en.KeepLists=Keep your sites and settings?%n%nYes: they come back if you reinstall.%nNo: everything is deleted.
tr.Desc=Discord ve Roblox'u açar.
en.Desc=Unblocks Discord and Roblox.

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "*.sys"; Flags: ignoreversion recursesubdirs createallsubdirs
; The WinDivert driver stays loaded after our engine exits (field finding). PrepareToInstall unloads our own copy;
; the same driver version is skipped silently (no ignoreversion); a newer one that is still locked is replaced at the next restart.
Source: "{#StageDir}\*.sys"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs restartreplace uninsrestartdelete

[Dirs]
Name: "{commonappdata}\FinalDPI"; Flags: uninsneveruninstall

[Icons]
Name: "{autoprograms}\FinalDPI"; Filename: "{app}\FinalDPI.exe"

[Run]
; ProgramData: SYSTEM + Administrators only (A17). The service grants the owner read on lists\ after the claim.
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\FinalDPI"" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "create FinalDPI binPath= ""\""{app}\FinalDPI.Service.exe\"""" start= auto obj= LocalSystem DisplayName= FinalDPI"; Flags: runhidden waituntilterminated; Check: not ServiceExists
Filename: "{sys}\sc.exe"; Parameters: "config FinalDPI binPath= ""\""{app}\FinalDPI.Service.exe\"""" start= auto"; Flags: runhidden waituntilterminated; Check: ServiceExists
Filename: "{sys}\sc.exe"; Parameters: "description FinalDPI ""{cm:Desc}"""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "failure FinalDPI reset= 86400 actions= restart/5000/restart/15000/restart/60000"; Flags: runhidden waituntilterminated
Filename: "{app}\FinalDPI.Service.exe"; Parameters: "--install-claim {code:ClaimToken}"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "start FinalDPI"; Flags: runhidden waituntilterminated
Filename: "{app}\FinalDPI.exe"; Parameters: "--claim {code:ClaimToken}"; Description: "{cm:LaunchApp}"; Flags: postinstall nowait runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im FinalDPI.exe"; Flags: runhidden waituntilterminated; RunOnceId: "KillUi"
Filename: "{sys}\sc.exe"; Parameters: "stop FinalDPI"; Flags: runhidden waituntilterminated; RunOnceId: "StopSvc"
Filename: "{app}\FinalDPI.Service.exe"; Parameters: "--cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "Cleanup"
Filename: "{sys}\sc.exe"; Parameters: "delete FinalDPI"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteSvc"

[Code]
var
  Token: String;

function ClaimToken(Param: String): String;
var
  I: Integer;
  Seed: String;
begin
  if Token = '' then
  begin
    // One-time owner claim (A17): hash of unpredictable per-run values (random temp dir, time, Random).
    Seed := ExpandConstant('{tmp}') + GetDateTimeString('yyyymmddhhnnsszzz', #0, #0);
    for I := 1 to 16 do
      Seed := Seed + IntToStr(Random(2147483647));
    Token := Copy(GetSHA256OfString(Seed), 1, 40);
  end;
  Result := Token;
end;

function ServiceExists: Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), 'query FinalDPI', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function ServiceRunning(Name: String): Boolean;
var
  Code: Integer;
  Tmp, Text: String;
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := False;
  Tmp := ExpandConstant('{tmp}\sc-' + Name + '.txt');
  if Exec(ExpandConstant('{cmd}'), '/c sc.exe query "' + Name + '" > "' + Tmp + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
    if LoadStringsFromFile(Tmp, Lines) then
      for I := 0 to GetArrayLength(Lines) - 1 do
      begin
        Text := Lines[I];
        if (Pos('STATE', Text) > 0) and (Pos(' 4 ', Text) > 0) then Result := True;
      end;
end;

// Unloads the WinDivert driver only when it is FinalDPI's own copy (binary under {app}); never another tool's.
procedure StopOwnDriver;
var
  Code, I: Integer;
  Tmp: String;
  Lines: TArrayOfString;
begin
  Tmp := ExpandConstant('{tmp}\sc-qc-windivert.txt');
  if not Exec(ExpandConstant('{cmd}'), '/c sc.exe qc WinDivert > "' + Tmp + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    Exit;
  if not LoadStringsFromFile(Tmp, Lines) then
    Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if (Pos('BINARY_PATH_NAME', Lines[I]) > 0) and (Pos(Uppercase(ExpandConstant('{app}')), Uppercase(Lines[I])) > 0) then
    begin
      Exec(ExpandConstant('{sys}\sc.exe'), 'stop WinDivert', '', SW_HIDE, ewWaitUntilTerminated, Code);
      Sleep(1500);
      Exit;
    end;
end;

function OtherToolsRunning: String;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := '';
  SetArrayLength(Names, 6);
  Names[0] := 'GoodbyeDPI'; Names[1] := 'zapret'; Names[2] := 'zapret2';
  Names[3] := 'winws1'; Names[4] := 'winws2'; Names[5] := 'dnscrypt-proxy';
  for I := 0 to GetArrayLength(Names) - 1 do
    if ServiceRunning(Names[I]) then
    begin
      if Result <> '' then Result := Result + ', ';
      Result := Result + Names[I];
    end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Others: String;
begin
  // Upgrade: stop the UI and the service so files can be replaced.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im FinalDPI.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  if ServiceExists then
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop FinalDPI', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(1500);
  StopOwnDriver;
  Others := OtherToolsRunning;
  if (Others <> '') and not WizardSilent then
    MsgBox(FmtMessage(CustomMessage('OtherTools'), [Others]), mbInformation, MB_OK);
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if UninstallSilent or (MsgBox(CustomMessage('KeepLists'), mbConfirmation, MB_YESNO) = IDNO) then
      DelTree(ExpandConstant('{commonappdata}\FinalDPI'), True, True, True);
  end;
end;
