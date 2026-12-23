; Inno Setup script (https://jrsoftware.org/isinfo.php) for the Windows build of Parametrus.
; Build:  iscc /DAppVersion=0.4.0 /DSourceDir=..\publish\win-x64 installer\parametrus.iss
; Result: publish\parametrus-v0.4.0_win-x64-setup.exe
;
; Install mode: the setup asks "Install for all users" (Program Files, needs admin rights) or
; "Install for me only" (%LocalAppData%\Programs\Parametrus, no admin rights). Silent: /ALLUSERS or /CURRENTUSER.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif

[Setup]
; fixed id: later versions update the same installation
AppId={{B7E4C2A1-5D3F-4E8A-9C61-2F0A7D1B8E34}
AppName=Parametrus
AppVersion={#AppVersion}
AppPublisher=Lukas Wieser
AppPublisherURL=https://github.com/Lukas-Wieser/Parametrus
AppSupportURL=https://github.com/Lukas-Wieser/Parametrus/issues
AppUpdatesURL=https://github.com/Lukas-Wieser/Parametrus/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\Parametrus
DefaultGroupName=Parametrus
UninstallDisplayIcon={app}\Parametrus.exe
SetupIconFile=..\src\Parametrus.Editor\Assets\parametrus.ico
LicenseFile=..\LICENSE
OutputDir=..\publish
OutputBaseFilename=parametrus-v{#AppVersion}_win-x64-setup
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; ask for the install mode (all users = admin, current user = no admin rights)
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
; a running Parametrus is closed (and not restarted: Parametrus has to be started after Tekla)
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
; AI agents: add the MCP server to Claude Desktop (merged into its settings, backup first). Other programs, folder and options: Parametrus > AI agent > Connect AI agent (MCP).
Name: "mcp"; Description: "Connect Claude Desktop to Parametrus (AI agent, MCP server)"; GroupDescription: "AI agents:"; Flags: unchecked

[InstallDelete]
; update of an installation made under the old name "Nodus": remove the old program files and shortcuts
Type: files; Name: "{app}\Nodus*"
Type: filesandordirs; Name: "{autoprograms}\Nodus"
Type: files; Name: "{autodesktop}\Nodus.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Parametrus"; Filename: "{app}\Parametrus.exe"
Name: "{group}\{cm:UninstallProgram,Parametrus}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Parametrus"; Filename: "{app}\Parametrus.exe"; Tasks: desktopicon

[Run]
; the agent may use the folders of the page "Folders for the AI agent" (default: Documents); propose mode (changes are shown first). runasoriginaluser: the settings of the user who installs, not of the administrator account of a UAC prompt
Filename: "{app}\mcp\parametrus-mcp.exe"; Parameters: "{code:McpInstallParams}"; Tasks: mcp; Flags: runhidden runasoriginaluser
; no automatic start: Parametrus must be started after Tekla (otherwise it cannot connect)
; user settings, components and graphs in %AppData%\Parametrus stay when uninstalling (the old %AppData%\Nodus is copied there at the first start)

[UninstallRun]
; take the server out of the settings of the AI programs it was connected to (nothing happens if it was never connected)
Filename: "{app}\mcp\parametrus-mcp.exe"; Parameters: "uninstall"; Flags: runhidden skipifdoesntexist; RunOnceId: "RemoveMcp"

[Code]
var
  McpFoldersPage: TWizardPage;
  McpFoldersMemo: TNewMemo;

procedure InitializeWizard;
var
  Info: TNewStaticText;
begin
  { one folder per line: every line becomes an own --root of parametrus-mcp }
  McpFoldersPage := CreateCustomPage(wpSelectTasks, 'Folders for the AI agent',
    'Which folders may the AI agent use?');
  Info := TNewStaticText.Create(McpFoldersPage);
  Info.Parent := McpFoldersPage.Surface;
  Info.Caption := 'The agent can read and change the Parametrus graphs (.prmtrs) in these folders. One folder per line. ' +
                  'You can change the list later in Parametrus (AI agent > Connect AI agent).';
  Info.AutoSize := False;
  Info.WordWrap := True;
  Info.Width := McpFoldersPage.SurfaceWidth;
  Info.Height := ScaleY(32);
  McpFoldersMemo := TNewMemo.Create(McpFoldersPage);
  McpFoldersMemo.Parent := McpFoldersPage.Surface;
  McpFoldersMemo.Top := Info.Height + ScaleY(8);
  McpFoldersMemo.Width := McpFoldersPage.SurfaceWidth;
  McpFoldersMemo.Height := McpFoldersPage.SurfaceHeight - McpFoldersMemo.Top;
  McpFoldersMemo.ScrollBars := ssVertical;
  McpFoldersMemo.WordWrap := False;
  McpFoldersMemo.Lines.Text := ExpandConstant('{userdocs}');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (McpFoldersPage <> nil) and (PageID = McpFoldersPage.ID) and not WizardIsTaskSelected('mcp');
end;

{ install options for parametrus-mcp: Claude Desktop (also the Store version, if it is there), one --root per folder }
function McpInstallParams(Param: String): String;
var
  I: Integer;
  Line: String;
begin
  Result := 'install --client claude-desktop --client claude-desktop-store';
  for I := 0 to McpFoldersMemo.Lines.Count - 1 do
  begin
    Line := Trim(McpFoldersMemo.Lines[I]);
    if Line <> '' then
      Result := Result + ' --root "' + RemoveBackslashUnlessRoot(Line) + '"';
  end;
  Result := Result + ' --apply-mode propose';
end;
