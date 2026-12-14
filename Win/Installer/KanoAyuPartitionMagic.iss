; KanoAyu Partition Magic for Windows v1.0.0 - Inno Setup 6 Script
#define MyAppName "KanoAyu Partition Magic"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "KanoAyu"
#define MyAppExeName "KanoAyuPartitionMagic.exe"

[Setup]
AppId={{8F4B9A2E-6D31-4C8A-9E71-5A2C10B94D10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\KanoAyu Partition Magic
DefaultGroupName=かのあゆTools
AllowNoIcons=yes
LicenseFile=..\..\LICENSE
OutputDir=..\Distribution
OutputBaseFilename=KanoAyuPartitionMagic_Win_v1.0.0_Setup
SetupIconFile=..\KanoAyuPartitionMagic\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible arm64
ArchitecturesInstallIn64BitMode=x64compatible arm64

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\KanoAyuPartitionMagic\bin\Publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\Readme.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\uninstall_reset.bat"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\要件定義書.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\仕様書.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\プロジェクト概要.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\作業ステータス.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\KanoAyu\PartitionMagic"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\KanoAyu\PartitionMagic"; ValueType: string; ValueName: "Version"; ValueData: "{#MyAppVersion}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent runascurrentuser
