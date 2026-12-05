#ifndef MinOsVersion
  #define MinOsVersion "10.0.26100"
#endif
#ifndef AppDisplayVersion
  #define AppDisplayVersion AppVersion
#endif
#ifndef PackageVersion
  #define PackageVersion AppVersion
#endif

[Setup]
AppId={{0D616BB3-0D03-4BA7-8190-0C8C84F158CB}
AppName=InkStone Windows Version
AppVersion={#AppDisplayVersion}
AppPublisher=TigerMaxxin
AppPublisherURL=https://github.com/aaronderek/InkStone-Windows-Version
AppSupportURL=https://github.com/aaronderek/InkStone-Windows-Version/issues
AppUpdatesURL=https://github.com/aaronderek/InkStone-Windows-Version/releases/latest
AppCopyright=© TigerMaxxin 2026
AppComments=InkStone Windows native WinUI 3 digital painting studio
AppContact=https://github.com/aaronderek/InkStone-Windows-Version/issues
AppMutex=Local\InkStone.App.Running
CloseApplications=yes
DefaultDirName={localappdata}\Programs\InkStone
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion={#MinOsVersion}
UninstallDisplayIcon={app}\InkStone.App.exe
SetupIconFile=..\app\InkStone.App\Assets\InkStone.ico
WizardStyle=modern
WizardImageFile=Assets\WizardImage.bmp,Assets\WizardImage-125.bmp,Assets\WizardImage-150.bmp,Assets\WizardImage-200.bmp
WizardSmallImageFile=Assets\WizardSmallImage.bmp,Assets\WizardSmallImage-125.bmp,Assets\WizardSmallImage-150.bmp,Assets\WizardSmallImage-200.bmp
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage
UsePreviousLanguage=no
Compression=lzma2
SolidCompression=yes
OutputDir={#OutputDir}
OutputBaseFilename=InkStone-{#PackageVersion}-Windows-x64-Setup
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=InkStone Windows Version
VersionInfoCompany=TigerMaxxin
VersionInfoCopyright=© TigerMaxxin 2026

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"

[CustomMessages]
chinesesimplified.DataPreservedNotice=InkStone Windows Version 已卸载。%n%n您的作品库、自定义笔刷与快捷键设置已保留在以下目录中，不会被自动删除：%n%1%n%n如需彻底清理个人数据，可手动删除该文件夹。
english.DataPreservedNotice=InkStone Windows Version has been uninstalled.%n%nYour artwork library, custom brushes, and shortcut settings have been preserved in:%n%1%n%nIf you wish to remove your personal data permanently, you may delete this folder manually.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\InkStone Windows Version"; Filename: "{app}\InkStone.App.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\InkStone Windows Version"; Filename: "{app}\InkStone.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\InkStone.App.exe"; Description: "{cm:LaunchProgram,InkStone Windows Version}"; Flags: postinstall nowait skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{localappdata}\InkStone');
    if DirExists(DataDir) then
    begin
      MsgBox(FmtMessage(CustomMessage('DataPreservedNotice'), [DataDir]), mbInformation, MB_OK);
    end;
  end;
end;
