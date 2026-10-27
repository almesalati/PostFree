; PostFree desktop installer (Inno Setup 6). Build with installer/build.ps1, which publishes
; a self-contained win-x64 app to artifacts/publish/desktop (or avalonia) and then compiles this script.
; Wizard bitmaps and the icon come from art/render.ps1.

; build.ps1 -App Avalonia overrides AppName, AppExe, AppId, SetupName and PublishDir with /D; the defaults are the WPF app.
#ifndef AppName
  #define AppName "PostFree"
#endif
#ifndef AppExe
  #define AppExe "PostFree.Desktop.exe"
#endif
; Never change an AppId: upgrades and uninstall find the existing install by it.
#ifndef AppId
  #define AppId "{{6B1E2F4A-3C7D-4E59-9A2B-8F0D61C4A7E3}"
#endif
#ifndef SetupName
  #define SetupName AppName
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\desktop"
#endif
#define AppVersion GetVersionNumbersString(PublishDir + "\" + AppExe)

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
VersionInfoVersion={#AppVersion}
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
OutputBaseFilename={#SetupName}-{#AppVersion}-win-x64-setup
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

[Files]
; NOTE: files dropped between versions stay behind on upgrade (harmless for a self-contained app);
; add a [InstallDelete] list of known-stale files if that ever matters.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; User data (%AppData%\PostFree, workspace folders and their .postfree\ state) is left in place on uninstall.
