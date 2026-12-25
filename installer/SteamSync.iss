#ifndef MyAppName
  #define MyAppName "SteamSync"
#endif
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef MyAppPublisher
  #define MyAppPublisher "SteamSync"
#endif
#ifndef MyAppExeName
  #define MyAppExeName "SteamSync.UI.exe"
#endif
#ifndef SourceDir
  #define SourceDir "..\src\SteamSync.UI\bin\Release\net10.0-windows10.0.17763.0"
#endif
#ifndef OutputDir
  #define OutputDir "output"
#endif

[Setup]
; Fixed AppId so upgrades recognize and replace existing installs in place.
AppId={{8D6B5E9E-7C4D-4B21-9A3E-6E1F2A7C4B10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=SteamSync-Setup
SetupIconFile=..\src\SteamSync.UI\Assets\avalonia-logo.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=yes
CloseApplicationsFilter=SteamSync.UI.exe
UsePreviousAppDir=yes
UsePreviousTasks=yes
MinVersion=10.0.17763

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Root binaries and metadata (exclude PDB symbols).
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion
; Launcher logos copied by SteamSync.Core.
Source: "{#SourceDir}\Assets\*"; DestDir: "{app}\Assets"; Flags: ignoreversion recursesubdirs createallsubdirs
; Windows x64 native runtime libraries only (SkiaSharp, HarfBuzzSharp, SQLite).
Source: "{#SourceDir}\runtimes\win-x64\*"; DestDir: "{app}\runtimes\win-x64"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait skipifnotsilent; Check: ShouldLaunchAfterUpdate

[Code]
function ShouldLaunchAfterUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:LAUNCHAFTERUPDATE|0}') = '1';
end;
function TryParsePart(const Text: string; out Value: Integer): Boolean;
begin
  Value := StrToIntDef(Text, -1);
  Result := Value >= 0;
end;

function IsSupportedNet10Version(const VersionName: string): Boolean;
var
  Dot1, Dot2, Major, Minor, Patch: Integer;
  Rest, PatchText: string;
begin
  Result := False;
  Dot1 := Pos('.', VersionName);
  if Dot1 <= 1 then Exit;
  if not TryParsePart(Copy(VersionName, 1, Dot1 - 1), Major) then Exit;

  Rest := Copy(VersionName, Dot1 + 1, Length(VersionName));
  Dot2 := Pos('.', Rest);
  if Dot2 <= 1 then Exit;
  if not TryParsePart(Copy(Rest, 1, Dot2 - 1), Minor) then Exit;

  PatchText := Copy(Rest, Dot2 + 1, Length(Rest));
  // Strip any prerelease suffix like "-preview.1".
  if Pos('-', PatchText) > 0 then
    PatchText := Copy(PatchText, 1, Pos('-', PatchText) - 1);
  if not TryParsePart(PatchText, Patch) then Exit;

  Result := (Major = 10) and ((Minor > 0) or (Patch >= 16));
end;

function HasDotNet10RuntimeIn(const DotNetRoot: string): Boolean;
var
  SharedDir: string;
  FindRec: TFindRec;
begin
  Result := False;
  if DotNetRoot = '' then Exit;
  SharedDir := AddBackslash(DotNetRoot) + 'shared\Microsoft.NETCore.App';
  if not DirExists(SharedDir) then Exit;

  if FindFirst(AddBackslash(SharedDir) + '10.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          if IsSupportedNet10Version(FindRec.Name) then
          begin
            Result := True;
            Exit;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasDotNet10Runtime(): Boolean;
begin
  Result := HasDotNet10RuntimeIn(GetEnv('DOTNET_ROOT')) or
            HasDotNet10RuntimeIn(ExpandConstant('{commonpf64}\dotnet'));
end;

function InitializeSetup(): Boolean;
var
  ErrCode: Integer;
begin
  Result := True;
  if not HasDotNet10Runtime() then
  begin
    if MsgBox(
      'SteamSync requires the Microsoft .NET 10.0.16 (or newer 10.0.x) x64 Runtime.' + #13#10 + #13#10 +
      'Would you like to open the .NET 10 download page now? You can re-run setup after installing it.',
      mbError, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/10.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode);
    end;
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExistingCmd, ExpectedCmd: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Remove HKCU Run entry only when it exactly matches this installation (DEC-013).
    ExpectedCmd := '"' + ExpandConstant('{app}\{#MyAppExeName}') + '" --tray';
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SteamSync', ExistingCmd) then
    begin
      if CompareText(ExistingCmd, ExpectedCmd) = 0 then
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SteamSync');
    end;
  end;
end;
