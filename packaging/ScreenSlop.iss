#define DesktopVersion "10.0.16"
#define DesktopHash "cb64d47d25e65b95d9a33acacabc8742bf432db2cc687e0642765566fc3a3fd3"

[Setup]
AppId=ScreenSlop
AppName=ScreenSlop
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}.0
AppPublisher=NoobCock
AppPublisherURL=https://github.com/NoobCock/ScreenSlop
AppUpdatesURL=https://github.com/NoobCock/ScreenSlop/releases
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\ScreenSlop
DisableProgramGroupPage=yes
AllowNoIcons=yes
UsePreviousAppDir=not Portable
Uninstallable=not Portable
UninstallDisplayIcon={app}\ScreenSlop.exe
CloseApplications=no
RestartApplications=no
SetupMutex=Local\ScreenSlop_Setup
WizardStyle=modern dynamic
Compression=lzma2
SolidCompression=yes
OutputBaseFilename=ScreenSlop-{#AppVersion}-win64-setup

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
en.CloseApp=Exit ScreenSlop from the system tray, then try again.
zh.CloseApp=请先从系统托盘退出 ScreenSlop，然后重试。
en.ExitFailed=Setup could not close ScreenSlop. Exit ScreenSlop and retry.
zh.ExitFailed=安装程序无法关闭 ScreenSlop。请退出 ScreenSlop 后重试。
en.CaptureBusy=ScreenSlop is still working on a capture. Finish it and retry.
zh.CaptureBusy=ScreenSlop 正在处理截图。请处理完后重试。
en.DiscardCapture=Continuing will close ScreenSlop and discard any unsaved captures. Continue installing?
zh.DiscardCapture=继续安装将关闭 ScreenSlop，未保存的截图会丢失。是否继续？
en.Newer=This folder contains a newer version of ScreenSlop. Choose another folder or use a newer installer.
zh.Newer=该文件夹中已有更高版本的 ScreenSlop。请选择其他目录或使用新版安装包。
en.ReadOnly=Choose a writable folder so ScreenSlop can save its settings.
zh.ReadOnly=请选择可写目录，以便 ScreenSlop 保存配置。
en.Runtime=ScreenSlop requires .NET 10 Desktop Runtime (x64). Download and install it from Microsoft now?
zh.Runtime=ScreenSlop 需要 .NET 10 桌面运行时 (x64)。现在从微软下载并安装吗？
en.RuntimeFail=Could not install .NET 10 Desktop Runtime (x64). Check your connection or install it from dotnet.microsoft.com before trying again.
zh.RuntimeFail=无法安装 .NET 10 桌面运行时 (x64)。请检查网络，或从 dotnet.microsoft.com 安装该运行时后重试。
en.StartApp=Launch ScreenSlop
zh.StartApp=启动 ScreenSlop

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked; Check: not Portable

[Files]
Source: "{#Stage}\ScreenSlop.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE.txt"; DestDir: "{app}"; DestName: "ScreenSlop-LICENSE.txt"; Flags: ignoreversion
Source: "Portable.txt"; DestDir: "{app}"; Flags: ignoreversion; Check: Portable

[Icons]
Name: "{userprograms}\ScreenSlop"; Filename: "{app}\ScreenSlop.exe"; Check: not Portable
Name: "{userdesktop}\ScreenSlop"; Filename: "{app}\ScreenSlop.exe"; Tasks: desktopicon; Check: not Portable

[Registry]
Root: HKCU; Subkey: "Software\ScreenSlop"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty; Check: not Portable

[Run]
Filename: "{app}\ScreenSlop.exe"; Parameters: "--show"; Description: "{cm:StartApp}"; Flags: nowait postinstall skipifsilent; Check: not Updating
Filename: "{app}\ScreenSlop.exe"; Parameters: "--show"; Flags: nowait; Check: Updating

[Code]
const
	AppInstance = 'Local\ScreenSlop_Mtx';
	ProcessAccess = $101001; // Synchronize, query image, terminate
	AbortIfHung = 2;
	Exiting = 1;
	CaptureBusy = 2;

var
	DownloadPage: TDownloadWizardPage;

function GetWindowThreadProcessId(Wnd: HWND; var Pid: Cardinal): Cardinal;
	external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: Cardinal; Inherit: Boolean; Pid: Cardinal): THandle;
	external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageName(Process: THandle; Flags: Cardinal; Path: String; var Size: Cardinal): Boolean;
	external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function SendMessageTimeout(Wnd: HWND; Msg: Cardinal; Param: WPARAM; Data: LPARAM;
	Flags, Timeout: Cardinal; var Reply: LRESULT): LRESULT;
	external 'SendMessageTimeoutW@user32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Timeout: Cardinal): Cardinal;
	external 'WaitForSingleObject@kernel32.dll stdcall';
function TerminateProcess(Process: THandle; Code: Cardinal): Boolean;
	external 'TerminateProcess@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
	external 'CloseHandle@kernel32.dll stdcall';

function Portable: Boolean;
begin
	Result := ExpandConstant('{param:PORTABLE|0}') = '1';
end;

function Updating: Boolean;
begin
	Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

function HasDesktopRuntime: Boolean;
var
	Versions: TArrayOfString;
	I: Integer;
begin
	Result := False;
	if RegGetValueNames(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Versions) then
		for I := 0 to GetArrayLength(Versions) - 1 do
			if (Copy(Versions[I], 1, 5) = '10.0.') and (StrToIntDef(Copy(Versions[I], 6, 10), -1) >= 0) then
			begin
				Result := True;
				Exit;
			end;
end;

procedure InitializeWizard;
begin
	DownloadPage := CreateDownloadPage('.NET 10 Desktop Runtime (x64)', SetupMessage(msgPreparingDesc), nil);
	DownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

function InstallDesktopRuntime: Boolean;
var
	Code: Integer;
begin
	Result := False;
	if SuppressibleMsgBox(CustomMessage('Runtime'), mbConfirmation, MB_YESNO, IDYES) <> IDYES then Exit;
	DownloadPage.Clear;
	DownloadPage.Add('https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{#DesktopVersion}/windowsdesktop-runtime-{#DesktopVersion}-win-x64.exe',
		'windowsdesktop-runtime.exe', '{#DesktopHash}');
	DownloadPage.Show;
	try
		try
			DownloadPage.Download;
			if ShellExec('runas', ExpandConstant('{tmp}\windowsdesktop-runtime.exe'), '/install /passive /norestart',
				'', SW_SHOW, ewWaitUntilTerminated, Code) then
				Result := ((Code = 0) or (Code = 3010)) and HasDesktopRuntime;
		except
			Log(GetExceptionMessage);
		end;
	finally
		DownloadPage.Hide;
	end;
end;

function CloseScreenSlop: String;
var
	Wnd: HWND;
	Process: THandle;
	Pid, Size, Msg, Timeout: Cardinal;
	Path: String;
	Reply: LRESULT;
	I: Integer;
begin
	Result := '';
	// The mutex also covers startup and shutdown, when the message window may not exist.
	for I := 1 to 50 do
	begin
		if not CheckForMutexes(AppInstance) then Exit;
		Wnd := FindWindowByWindowName('ScreenSlopMsgHost');
		if Wnd <> 0 then Break;
		Sleep(100);
	end;
	Result := CustomMessage('ExitFailed');
	if (Wnd = 0) or (GetWindowThreadProcessId(Wnd, Pid) = 0) then Exit;
	Process := OpenProcess(ProcessAccess, False, Pid);
	if Process = 0 then Exit;
	try
		Size := 32768;
		SetLength(Path, Size);
		if not QueryFullProcessImageName(Process, 0, Path, Size) then Exit;
		SetLength(Path, Size);
		if CompareText(ExtractFileName(Path), 'ScreenSlop.exe') <> 0 then Exit;

		Msg := RegisterWindowMessage('ScreenSlop_ExitForSetup');
		Reply := 0;
		if Msg <> 0 then SendMessageTimeout(Wnd, Msg, 0, 0, AbortIfHung, 2000, Reply);
		if Reply = CaptureBusy then
		begin
			Result := CustomMessage('CaptureBusy');
			if WizardSilent or (SuppressibleMsgBox(CustomMessage('DiscardCapture'), mbConfirmation,
				MB_YESNO or MB_DEFBUTTON2, IDNO) <> IDYES) then Exit;
			Result := CustomMessage('ExitFailed');
			SendMessageTimeout(Wnd, Msg, 1, 0, AbortIfHung, 2000, Reply);
		end;
		// Older builds do not implement the exit message. Never kill by image name.
		Timeout := 0;
		if Reply = Exiting then Timeout := 6000;
		if WaitForSingleObject(Process, Timeout) <> 0 then
		begin
			Log('Stopping ScreenSlop: ' + Path);
			TerminateProcess(Process, 1);
			if WaitForSingleObject(Process, 5000) <> 0 then Exit;
		end;
		Result := '';
	finally
		CloseHandle(Process);
	end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
	Dir, Probe: String;
	Existing, Incoming: Int64;
begin
	Dir := ExpandConstant('{app}');
	Result := CustomMessage('Newer');
	if GetPackedVersion(AddBackslash(Dir) + 'ScreenSlop.exe', Existing) and
		GetPackedVersion(ExpandConstant('{srcexe}'), Incoming) and
		(ComparePackedVersion(Existing, Incoming) > 0) then Exit;

	Result := CustomMessage('ReadOnly');
	if not ForceDirectories(Dir) then Exit;
	Probe := AddBackslash(Dir) + ExtractFileName(ExpandConstant('{tmp}')) + '.probe';
	if FileExists(Probe) or not SaveStringToFile(Probe, '', False) then Exit;
	DeleteFile(Probe);
	if not HasDesktopRuntime then
	begin
		Result := CustomMessage('RuntimeFail');
		if not InstallDesktopRuntime then Exit;
	end;
	Result := CloseScreenSlop;
	if not CheckForMutexes(AppInstance) then Result := ''
	else if Result = '' then Result := CustomMessage('ExitFailed');
end;

function InitializeUninstall: Boolean;
begin
	Result := not CheckForMutexes(AppInstance);
	if not Result then
		SuppressibleMsgBox(CustomMessage('CloseApp'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
	Command, RunKey: String;
begin
	if CurUninstallStep <> usUninstall then Exit;
	RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
	if RegQueryStringValue(HKCU, RunKey, 'ScreenSlop', Command) and
		(CompareText(Command, ExpandConstant('"{app}\ScreenSlop.exe" --tray')) = 0) then
		RegDeleteValue(HKCU, RunKey, 'ScreenSlop');
end;
