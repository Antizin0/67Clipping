#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

[Setup]
AppId={{8D6E8B92-5F6A-4E12-B1B2-5A8D3A19F801}
AppName=67 Clipping
AppVersion={#MyAppVersion}
AppPublisher=67 Clipping
AppPublisherURL=https://antizin.xyz
DefaultDirName={localappdata}\Programs\67Clipping
DefaultGroupName=67 Clipping
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir=Output
OutputBaseFilename=67Clipping-Setup
SetupIconFile=..\app\67Clipping\Assets\app.ico
UninstallDisplayIcon={app}\67Clipping.exe
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
CloseApplicationsFilter=67Clipping.exe,AntizinClips.exe,ffmpeg.exe,ffprobe.exe
RestartApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[InstallDelete]
Type: files; Name: "{app}\AntizinClips.exe"
Type: files; Name: "{autoprograms}\Antizin Clips.lnk"
Type: files; Name: "{autodesktop}\Antizin Clips.lnk"

[Files]
Source: "..\publish\67Clipping.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "staging\ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "staging\ffprobe.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\67 Clipping"; Filename: "{app}\67Clipping.exe"
Name: "{autodesktop}\67 Clipping"; Filename: "{app}\67Clipping.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\67Clipping.exe"; Description: "{cm:LaunchProgram,67 Clipping}"; Flags: nowait postinstall skipifsilent
