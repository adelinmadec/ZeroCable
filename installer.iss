[Setup]
AppId={{B73E9D61-0A42-4D8F-9E12-5C7A1F4B8D30}
AppName=ZeroCable
AppVersion=1.0.0
AppPublisher=Madec
DefaultDirName={autopf}\ZeroCable
DefaultGroupName=ZeroCable
UninstallDisplayIcon={app}\ZeroCable.exe
OutputDir=installer-output
OutputBaseFilename=ZeroCable-Setup-1.0.0
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=app.ico
ArchitecturesInstallIn64BitMode=x64

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\ZeroCable"; Filename: "{app}\ZeroCable.exe"
Name: "{autodesktop}\ZeroCable"; Filename: "{app}\ZeroCable.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ZeroCable.exe"; Description: "Launch ZeroCable"; Flags: postinstall nowait skipifsilent
