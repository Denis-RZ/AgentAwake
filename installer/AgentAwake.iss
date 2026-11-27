#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{64E94B87-DA7E-4CDD-94E5-19AA1003C659}
AppName=AgentAwake
AppVersion={#AppVersion}
AppPublisher=AgentAwake contributors
AppPublisherURL=https://github.com/Denis-RZ/AgentAwake
DefaultDirName={localappdata}\Programs\AgentAwake
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\artifacts
OutputBaseFilename=AgentAwake-Setup-{#AppVersion}-x64
UninstallDisplayIcon={app}\AgentAwake.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.CodexTask=Install hooks for Codex
russian.CodexTask=Установить хуки для Codex
english.ClaudeTask=Install hooks for Claude Code
russian.ClaudeTask=Установить хуки для Claude Code
english.AutoStartTask=Start AgentAwake when you sign in to Windows
russian.AutoStartTask=Запускать AgentAwake при входе в Windows
english.ConfigError=AgentAwake could not update your settings. See:
russian.ConfigError=AgentAwake не удалось обновить настройки. Журнал:
english.StopError=Close the running AgentAwake from the tray and try again.
russian.StopError=Закройте AgentAwake через значок в трее и повторите попытку.
english.TrustNotice=If Codex asks you to review new hooks, open /hooks in the Codex CLI and trust the AgentAwake commands.
russian.TrustNotice=Если Codex запросит проверку новых хуков, откройте /hooks в Codex CLI и подтвердите команды AgentAwake.

[Tasks]
Name: "codex"; Description: "{cm:CodexTask}"
Name: "claude"; Description: "{cm:ClaudeTask}"
Name: "autostart"; Description: "{cm:AutoStartTask}"

[Files]
Source: "..\artifacts\publish\AgentAwake.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Hook.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\artifacts\publish\dotnet-*.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion
Source: "..\settings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[Icons]
Name: "{userprograms}\AgentAwake"; Filename: "{app}\AgentAwake.exe"

[Run]
Filename: "{app}\AgentAwake.exe"; Description: "{cm:LaunchProgram,AgentAwake}"; Flags: nowait postinstall skipifsilent

[Code]
function AgentCommand(Args: String): Boolean;
var
  ExitCode: Integer;
begin
  Result := Exec(ExpandConstant('{app}\AgentAwake.exe'), Args, ExpandConstant('{app}'),
    SW_HIDE, ewWaitUntilTerminated, ExitCode) and (ExitCode = 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\AgentAwake.exe')) and not AgentCommand('--stop') then
    Result := CustomMessage('StopError');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Args: String;
begin
  if CurStep <> ssPostInstall then exit;

  Args := '--configure';
  if WizardIsTaskSelected('codex') then Args := Args + ' --codex';
  if WizardIsTaskSelected('claude') then Args := Args + ' --claude';
  if WizardIsTaskSelected('autostart') then Args := Args + ' --autostart';

  if not AgentCommand(Args) then
    RaiseException(CustomMessage('ConfigError') + ' ' + ExpandConstant('{app}\setup-error.log'));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and WizardIsTaskSelected('codex') then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      CustomMessage('TrustNotice');
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if not FileExists(ExpandConstant('{app}\AgentAwake.exe')) then exit;
  Result := AgentCommand('--stop') and AgentCommand('--unconfigure');
  if not Result then
    MsgBox(CustomMessage('ConfigError') + ' ' + ExpandConstant('{app}\setup-error.log'), mbError, MB_OK);
end;
