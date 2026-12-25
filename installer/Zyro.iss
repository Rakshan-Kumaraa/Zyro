#define MyAppName "Zyro"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Zyro"
#define MyAppExeName "Zyro.App.exe"

[Setup]
AppId={{8E3C9F1A-7B42-4D9E-A512-3F9B6C1D8E20}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist\installer
OutputBaseFilename=Zyro-Setup-{#MyAppVersion}
SetupIconFile=..\src\Zyro.App\Assets\Zyro.ico
UninstallDisplayName={#MyAppName}
LicenseFile=LICENSE.txt
WizardImageFile=WizardSidebar.bmp
WizardSmallImageFile=WizardSmall.bmp
WizardImageStretch=no
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Stream PC audio to two stereo outputs simultaneously"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; Comment: "Stream PC audio to two stereo outputs simultaneously"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
