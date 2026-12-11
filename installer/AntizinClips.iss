#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

[Setup]
AppId={{8D6E8B92-5F6A-4E12-B1B2-5A8D3A19F801}
AppName=Antizin Clips
AppVersion={#MyAppVersion}
AppPublisher=Antizin
AppPublisherURL=https://antizin.xyz
DefaultDirName={localappdata}\Programs\AntizinClips
DefaultGroupName=Antizin Clips
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir=Output
OutputBaseFilename=AntizinClips-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
CloseApplicationsFilter=AntizinClips.exe,ffmpeg.exe,ffprobe.exe
RestartApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\publish\AntizinClips.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "staging\ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "staging\ffprobe.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Antizin Clips"; Filename: "{app}\AntizinClips.exe"
Name: "{autodesktop}\Antizin Clips"; Filename: "{app}\AntizinClips.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AntizinClips.exe"; Description: "{cm:LaunchProgram,Antizin Clips}"; Flags: nowait postinstall skipifsilent
