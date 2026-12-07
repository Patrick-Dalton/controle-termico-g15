; Instalador do Controle Termico G15 (Inno Setup 6)
; Gere com: .\build.ps1   (na raiz do projeto)

#define AppName "Controle Térmico G15"
#define AppVersion "1.1.0"
#define AppPublisher "Patrick Dalton de França"
#define AppURL "https://github.com/Patrick-Dalton/controle-termico-g15"
#define AppExe "G15Fan.exe"

[Setup]
AppId={{E49D235A-8033-491E-B5CD-9E730C56C6A8}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
AppCopyright=© 2026 {#AppPublisher}
VersionInfoVersion={#AppVersion}
VersionInfoDescription=Instalador do {#AppName}
DefaultDirName={autopf}\Controle Termico G15
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=ControleTermicoG15-Setup-{#AppVersion}
SetupIconFile=..\assets\logo.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
WizardSizePercent=110
Compression=lzma2/max
SolidCompression=yes
LicenseFile=..\LICENSE
CloseApplications=no

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
ptbr.Startup=Iniciar com o Windows (minimizado perto do relógio)
en.Startup=Start with Windows (minimized to the tray)
ptbr.Manual=Manual do {#AppName}
en.Manual={#AppName} manual
ptbr.OnlyG15=Este programa foi feito para o Dell G15 5520 e este computador não parece ser um Dell G15. Em outros modelos ele pode não funcionar.%n%nDeseja instalar mesmo assim?
en.OnlyG15=This program was made for the Dell G15 5520 and this computer does not look like a Dell G15. It may not work on other models.%n%nInstall anyway?

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startup"; Description: "{cm:Startup}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\dist\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\Manual - Controle Termico G15.pdf"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:Manual}"; Filename: "{app}\Manual - Controle Termico G15.pdf"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; Inicia com o Windows já como administrador (tarefa agendada, sem aviso do UAC a cada login)
Filename: "{sys}\schtasks.exe"; Parameters: "/create /tn ""G15Fan"" /tr ""\""{app}\{#AppExe}\"" --tray"" /sc onlogon /rl highest /f"; Flags: runhidden; Tasks: startup
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Fecha o app do jeito certo (devolve o controle das ventoinhas à BIOS) e remove a inicialização automática
Filename: "{app}\{#AppExe}"; Parameters: "--sair"; Flags: runhidden waituntilterminated; RunOnceId: "SairApp"
Filename: "{sys}\schtasks.exe"; Parameters: "/delete /tn ""G15Fan"" /f"; Flags: runhidden; RunOnceId: "RemoverTarefa"

[UninstallDelete]
Type: filesandordirs; Name: "{userappdata}\G15Fan"

[Code]
function IsDellG15: Boolean;
var
  Model: String;
begin
  Result := True;
  if RegQueryStringValue(HKLM, 'HARDWARE\DESCRIPTION\System\BIOS', 'SystemProductName', Model) then
    Result := Pos('G15', Uppercase(Model)) > 0;
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if not IsDellG15 then
    Result := MsgBox(CustomMessage('OnlyG15'), mbConfirmation, MB_YESNO) = IDYES;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  // Atualização: fecha a versão aberta devolvendo o controle à BIOS
  if FileExists(ExpandConstant('{app}\{#AppExe}')) then
    Exec(ExpandConstant('{app}\{#AppExe}'), '--sair', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;
