; PostFree desktop installer (Inno Setup 6). Build with installer/build.ps1, which publishes
; a self-contained win-x64 app to artifacts/publish/desktop and then compiles this script.
; Wizard bitmaps and the icon come from art/render.ps1.

#define AppName "PostFree"
#define AppExe "PostFree.exe"
; Never change the AppId: upgrades and uninstall find the existing install by it. It is the retired WPF app's,
; so installing over a WPF PostFree upgrades it in place.
#define AppId "{{6B1E2F4A-3C7D-4E59-9A2B-8F0D61C4A7E3}"
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\desktop"
#endif
#ifndef AppVersion
  #define AppVersion GetVersionNumbersString(PublishDir + "\" + AppExe)
#endif
; The file version is numbers only: a pre-release suffix (0.5.0-abc1234) is dropped there.
#define NumericVersion Pos("-", AppVersion) > 0 ? Copy(AppVersion, 1, Pos("-", AppVersion) - 1) : AppVersion

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Almesalati
AppCopyright=Copyright (c) 2026 Almesalati
AppPublisherURL=https://github.com/almesalati/PostFree
VersionInfoVersion={#NumericVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Per-user by default (no UAC prompt); the user can pick an all-users install in the dialog.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\artifacts\installer
OutputBaseFilename={#AppName}-{#AppVersion}-win-x64-setup
SetupIconFile=..\src\PostFree.Desktop\Assets\PostFree.ico
UninstallDisplayIcon={app}\{#AppExe}
WizardStyle=modern
WizardImageFile=wizard-100.bmp,wizard-200.bmp
WizardSmallImageFile=wizard-small-100.bmp,wizard-small-200.bmp
Compression=lzma2/max
SolidCompression=yes
; Close a running PostFree before replacing its files.
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Executables of earlier builds (the WPF app, and this app before the rename), so no stale exe is left to start.
Type: files; Name: "{app}\PostFree.Desktop.exe"
Type: files; Name: "{app}\PostFree.Avalonia.exe"

[Files]
; NOTE: files dropped between versions stay behind on upgrade (harmless for a self-contained app);
; extend [InstallDelete] with known-stale files if that ever matters.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; User data (%AppData%\PostFree.Avalonia, workspace folders and their .postfree\ state) is left in place on uninstall.
