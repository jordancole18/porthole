; Installs Porthole for the current user, so it needs no administrator rights.
; Built with: iscc /DVersion=1.0.0 /DExe=C:\path\Porthole.exe packaging\windows.iss
[Setup]
AppId={{8E0C6B52-5B0D-4E0B-9C0B-6B8B4D0F7A31}
AppName=Porthole
AppVersion={#Version}
AppPublisher=jordancole18
AppPublisherURL=https://github.com/jordancole18/porthole
DefaultDirName={autopf}\Porthole
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\out
OutputBaseFilename=Porthole-Setup
SetupIconFile=..\src\app.ico
UninstallDisplayIcon={app}\Porthole.exe
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes

[Tasks]
Name: desktopicon; Description: "Add a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Exe}"; DestDir: "{app}"; DestName: "Porthole.exe"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Porthole"; Filename: "{app}\Porthole.exe"
Name: "{autodesktop}\Porthole"; Filename: "{app}\Porthole.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Porthole.exe"; Description: "Open Porthole"; Flags: nowait postinstall skipifsilent
