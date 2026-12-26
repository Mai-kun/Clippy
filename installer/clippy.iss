; Clippy installer.
;
; Built by the release workflow, which passes the tag in:
;   ISCC.exe /DPublishVersion=1.10.1 installer\clippy.iss
; A human running it by hand gets 1.10.1, which is fine for a smoke test.
;
; Every path is relative to this file, so the script does not care where the repository sits.

#ifndef PublishVersion
  ; Only used when ISCC is run by hand. The release workflow always passes the tag as
  ; /DPublishVersion=, so the two can never disagree about what release this is.
  #define PublishVersion "1.10.1"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

#define AppName "Clippy"
#define AppExe "Clippy.exe"

[Setup]
AppId={{7C4B1D2E-9F3A-4A5B-8C6D-1E2F3A4B5C6D}
AppName={#AppName}
AppVersion={#PublishVersion}
AppPublisher=Clippy Authors
;   Icon for the installer itself and for the shortcuts it creates. Every path in this script is
;   relative to it, so the same relative walk reaches into src\assets for the application icon.
SetupIconFile=..\src\assets\app.ico
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
OutputBaseFilename=Clippy-Setup
OutputDir=..\artifacts
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Follows the display language of Windows without asking. An update keeps the language of the first
; installation, which it finds under the names given in [Languages].
ShowLanguageDialog=no

; Per-user install into LocalAppData. An instant replay recorder has no business asking for admin,
; and a UAC prompt is the fastest way to make a user distrust an unsigned installer.
PrivilegesRequired=lowest

; Task selections (autostart, desktopicon) are re-read from the previous install on every
; update, INCLUDING the silent /VERYSILENT ones the updater runs -- this is Inno's default, kept
; here as a promise: a user who unticked autostart must not have it silently re-created by an
; update, and one who ticked the desktop icon must not have it silently deleted.
UsePreviousTasks=yes

; The whole point of the silent-update path: a running Clippy.exe is locked, so the installer has to
; be able to ask Windows to close it. Restart Manager does this for us.
CloseApplications=yes
RestartApplications=no
RestartIfNeededByRun=no

UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
; A per-user install unregisters itself under the user, not under HKLM.
Uninstallable=yes

[Languages]
; The first one is used when neither matches the system.
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.Additional=Additional options:
english.Autostart=Start {#AppName} when Windows starts
english.DesktopIcon=Create a desktop icon
english.RunNow=Start {#AppName} now
russian.Additional=Дополнительно:
russian.Autostart=Запускать {#AppName} при старте Windows
russian.DesktopIcon=Создать значок на рабочем столе
russian.RunNow=Запустить {#AppName} сейчас

[Tasks]
Name: "autostart"; Description: "{cm:Autostart}"; GroupDescription: "{cm:Additional}"
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:Additional}"; Flags: unchecked

[InstallDelete]
; Clean up legacy/test files from previous versions during upgrade. ffmpeg.exe is deliberately
; NOT on this list: releases stopped shipping it, but an installed copy from a release that did
; ship it still runs its ffmpeg-encoder options (h264_nvenc via ffmpeg, CPU libx264) through the
; bundled exe -- deleting it on update silently broke those options for every updating user
; (FfmpegLocator then falls back to a bare "ffmpeg" that may not exist on PATH).
Type: files; Name: "{app}\mp4-selftest-*"
Type: filesandordirs; Name: "{app}\Tests"
Type: files; Name: "{app}\clippy-error.log"

[Files]
; One entry with a wildcard, not a hand-kept list: the publish folder is the definition of what ships,
; and a list would silently fall behind the moment a file is added. setup.exe is skipped so a nested
; installer inside the archive can never install itself.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "setup.exe,mp4-selftest-*,Tests\*,Tests,*.pdb"

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExe}"; Tasks: desktopicon
; Created only when the user ticked the task, and removed only when they untick it, so uninstalling
; never leaves a shortcut pointing at an application that is gone.
Name: "{userstartup}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: autostart

[Run]
; postinstall is what puts the "Run now" checkbox on the Finish page. `nowait` because Clippy goes on
; to live in the tray; the installer must not sit there waiting for a tray application to exit.
Filename: "{app}\{#AppExe}"; Description: "{cm:RunNow}"; Flags: nowait postinstall skipifsilent

[Code]
// Comments here use // and not { }, because Inno's preprocessor treats a brace as the start of a
// constant reference -- a braced comment inside a [Code] section is a compile error, not a comment.

// Setup asks a running copy to close through Restart Manager. The uninstaller has nothing like it and
// would leave a recorder running without its files. The window is that of the tray icon. A silent
// uninstall has nobody to ask and goes on as before.
function InitializeUninstall(): Boolean;
begin
  Result := True;
  while Result and not UninstallSilent and (FindWindowByClassName('ClippyTrayWindow') <> 0) do
    Result := MsgBox(FmtMessage(SetupMessage(msgUninstallAppRunningError), ['{#AppName}']),
      mbError, MB_OKCANCEL) = IDOK;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StartupLink: String;
begin
  // Removed on uninstall only when it is actually there: the autostart task may never have been
  // ticked, and deleting a file that does not exist is noise at best.
  if CurUninstallStep = usPostUninstall then
  begin
    StartupLink := ExpandConstant('{userstartup}\{#AppName}.lnk');
    if FileExists(StartupLink) then
      DeleteFile(StartupLink);
  end;
end;
