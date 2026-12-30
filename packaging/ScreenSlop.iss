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
var
	DownloadPage: TDownloadWizardPage;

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

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
	Dir, Probe: String;
	Existing, Incoming: Int64;
	I: Integer;
begin
	Result := CustomMessage('CloseApp');
	if Updating then
		for I := 1 to 150 do
		begin
			if not CheckForMutexes('Local\ScreenSlop_Mtx') then Break;
			Sleep(100);
		end;
	if CheckForMutexes('Local\ScreenSlop_Mtx') then Exit;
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
	Result := '';
end;

function InitializeUninstall: Boolean;
begin
	Result := not CheckForMutexes('Local\ScreenSlop_Mtx');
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
