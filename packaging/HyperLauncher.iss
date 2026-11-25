#ifndef PublishDir
  #error 请通过 Build-Installer.ps1 发布并打包启动器。
#endif
#ifndef ReleaseVersion
  #error 缺少安装包版本。
#endif

#define AppName "HyperLauncher"
#define AppExeName "HyperLauncher.exe"

[Setup]
AppId={{5D5D0989-300F-441B-BFD9-AF74E89182B6}
AppName={#AppName}
AppVersion={#ReleaseVersion}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0
SetupIconFile=..\HyperLauncher\Assets\Brand\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
VersionInfoVersion={#GetVersionNumbersString(PublishDir + "\" + AppExeName)}
VersionInfoProductTextVersion={#ReleaseVersion}
OutputDir=..\artifacts\installer
OutputBaseFilename={#AppName}-{#ReleaseVersion}-win-x64-setup
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "zhtw"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"

[Files]
Source: "{#PublishDir}\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon
