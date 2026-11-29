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
DisableDirPage=no
DisableProgramGroupPage=yes
PrivilegesRequired=admin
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

[CustomMessages]
en.EnableRunAtLogin=Start HyperLauncher when I sign in to Windows
zhcn.EnableRunAtLogin=登录 Windows 时启动 HyperLauncher
zhtw.EnableRunAtLogin=登入 Windows 時啟動 HyperLauncher
ja.EnableRunAtLogin=Windows サインイン時に HyperLauncher を起動する
en.ConfirmReplace=This folder already contains the same or a newer executable version. Continue with installation?
zhcn.ConfirmReplace=此目录已经安装同版本或更高版本。继续安装吗？
zhtw.ConfirmReplace=此目錄已經安裝相同版本或更新的版本。繼續安裝嗎？
ja.ConfirmReplace=このフォルダーには同じバージョンか、より新しいバージョンがインストールされています。インストールを続行しますか？
en.RemoveManagedGames=Remove game files installed under this copy of HyperLauncher as well? Saved user data will be kept.
zhcn.RemoveManagedGames=是否同时卸载安装在此 HyperLauncher 目录下的游戏资源？游戏用户数据会保留。
zhtw.RemoveManagedGames=是否同時解除安裝在此 HyperLauncher 目錄下的遊戲資源？遊戲使用者資料會保留。
ja.RemoveManagedGames=この HyperLauncher フォルダーにインストールされたゲームのファイルも削除しますか？ユーザーデータは保持されます。
en.ManagedGameCleanupFailed=Some game files could not be removed. Close any running games and check the installation directory.
zhcn.ManagedGameCleanupFailed=部分游戏资源未能移除。请关闭正在运行的游戏并检查安装目录。
zhtw.ManagedGameCleanupFailed=部分遊戲資源無法移除。請關閉正在執行的遊戲並檢查安裝目錄。
ja.ManagedGameCleanupFailed=一部のゲームファイルを削除できませんでした。起動中のゲームを閉じて、インストール先を確認してください。

[Run]
Filename: "{app}\{#AppExeName}"; Parameters: "--register-links"; Flags: runhidden
Filename: "{app}\{#AppExeName}"; Parameters: "--enable-run-at-login"; Description: "{cm:EnableRunAtLogin}"; Flags: postinstall skipifsilent unchecked runhidden
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: postinstall skipifsilent nowait

[UninstallRun]
Filename: "{app}\{#AppExeName}"; Parameters: "--unregister-links"; RunOnceId: "HyperLauncherUnregisterLinks"; Flags: runhidden skipifdoesntexist

[Code]
var
  RemoveGames: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  InstalledVersion, SetupVersion: Int64;
begin
  Result := '';
  if GetPackedVersion(ExpandConstant('{app}\{#AppExeName}'), InstalledVersion) and
     StrToVersion('{#GetVersionNumbersString(PublishDir + "\" + AppExeName)}', SetupVersion) and
     (ComparePackedVersion(InstalledVersion, SetupVersion) >= 0) and
     (SuppressibleMsgBox(CustomMessage('ConfirmReplace'), mbConfirmation, MB_YESNO, IDNO) <> IDYES) then
    Result := CustomMessage('ConfirmReplace');
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  RemoveGames := not UninstallSilent and DirExists(ExpandConstant('{app}\games')) and
    (MsgBox(CustomMessage('RemoveManagedGames'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
begin
  if (CurUninstallStep <> usUninstall) or not RemoveGames then
    Exit;
  if not Exec(ExpandConstant('{app}\{#AppExeName}'), '--remove-managed-games', ExpandConstant('{app}'),
      SW_HIDE, ewWaitUntilTerminated, ExitCode) or (ExitCode <> 0) then
    MsgBox(CustomMessage('ManagedGameCleanupFailed'), mbInformation, MB_OK);
end;
