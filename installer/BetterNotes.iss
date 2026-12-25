; Inno Setup 6 Script for BetterNotes (Windows x64)
; Supports per-user installation (no admin prompt needed), .notes file association,
; Start Menu & optional Desktop shortcut, and unattended in-place upgrades via:
;   BetterNotes-vX.Y.Z-Setup.exe /SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef SourceExe
  #define SourceExe "..\publish\BetterNotes-v1.0.0\BetterNotes.exe"
#endif

#ifndef OutputDir
  #define OutputDir "..\publish\BetterNotes-v1.0.0"
#endif

[Setup]
AppId={{8F6C4E3D-2E7B-4B9A-9D24-7C5A8E91A2B4}
AppName=BetterNotes
AppVersion={#AppVersion}
AppVerName=BetterNotes v{#AppVersion}
AppPublisher=Nexus-2-1
AppPublisherURL=https://github.com/Nexus-2-1/BetterNotes
AppSupportURL=https://github.com/Nexus-2-1/BetterNotes/issues
AppUpdatesURL=https://github.com/Nexus-2-1/BetterNotes/releases
DefaultDirName={autopf}\BetterNotes
DefaultGroupName=BetterNotes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=BetterNotes-v{#AppVersion}-Setup
SetupIconFile=..\src\BetterNotes.App\Assets\BetterNotes.ico
UninstallDisplayIcon={app}\BetterNotes.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=yes
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "associate_notes"; Description: "Associate .notes notebook files with BetterNotes"; GroupDescription: "File Associations"

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "BetterNotes.exe"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\BetterNotes"; Filename: "{app}\BetterNotes.exe"
Name: "{autodesktop}\BetterNotes"; Filename: "{app}\BetterNotes.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.notes"; ValueType: string; ValueName: ""; ValueData: "BetterNotes.Notebook"; Flags: uninsdeletevalue; Tasks: associate_notes
Root: HKA; Subkey: "Software\Classes\BetterNotes.Notebook"; ValueType: string; ValueName: ""; ValueData: "BetterNotes Notebook"; Flags: uninsdeletekey; Tasks: associate_notes
Root: HKA; Subkey: "Software\Classes\BetterNotes.Notebook\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\BetterNotes.exe"",0"; Tasks: associate_notes
Root: HKA; Subkey: "Software\Classes\BetterNotes.Notebook\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\BetterNotes.exe"" ""%1"""; Tasks: associate_notes

[Run]
Filename: "{app}\BetterNotes.exe"; Description: "{cm:LaunchProgram,BetterNotes}"; Flags: nowait postinstall skipifsilent
