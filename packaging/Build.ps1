[CmdletBinding()]
param(
	[string] $Version,
	[string] $Iscc
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\ScreenSlop\ScreenSlop.csproj'
if (!$Version) { $Version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
if ($Version -notmatch '^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$' -or
	($Version.Split('.') | Where-Object { [int]$_ -gt 65534 })) {
	throw 'Expected a version such as 1.2.3, each component between 0 and 65534.'
}

$tools = Join-Path $root '.packages\installer-tools'
if (!$Iscc) {
	$Iscc = Join-Path $tools 'inno\ISCC.exe'
	if (!(Test-Path -LiteralPath $Iscc)) {
		New-Item -ItemType Directory -Path $tools -Force | Out-Null
		$file = Join-Path $tools 'innosetup-7.1.1-x64.exe'
		$hash = '8a5a6711c3766a6e5fb74f280ba0e3551e719ce94538d901fdbd1f8f9920b3f0'
		$url = 'https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/innosetup-7.1.1-x64.exe'
		Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $file
		if ((Get-FileHash -LiteralPath $file).Hash -ne $hash) { throw 'Inno Setup checksum mismatch.' }
		$argsInno = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', '/CURRENTUSER',
			'/PORTABLE=1', '/NOICONS', '/TASKS=""', ('/DIR="' + (Split-Path -Parent $Iscc) + '"'))
		$p = Start-Process -FilePath $file -ArgumentList $argsInno -WindowStyle Hidden -Wait -PassThru
		if ($p.ExitCode -ne 0) { throw "Inno Setup bootstrap failed ($($p.ExitCode))." }
	}
}

$stage = Join-Path $root 'src\ScreenSlop\obj\distribution\win64'
$out = Join-Path $root "publish\dist\$Version"
New-Item -ItemType Directory -Path $out -Force | Out-Null
dotnet publish $project -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true "-p:Version=$Version" -o $stage --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$exe = Join-Path $stage 'ScreenSlop.exe'
if ((Get-Item -LiteralPath $exe).VersionInfo.FileVersion -ne "$Version.0") { throw 'Unexpected application version.' }
& $Iscc '/Qp' "/DAppVersion=$Version" "/DStage=$stage" "/O$out" (Join-Path $PSScriptRoot 'ScreenSlop.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

$setup = Get-Item -LiteralPath (Join-Path $out "ScreenSlop-$Version-win64-setup.exe")
$zip = Join-Path $out "ScreenSlop-$Version-win64-portable.zip"
$license = Join-Path $stage 'ScreenSlop-LICENSE.txt'
Copy-Item -LiteralPath (Join-Path $root 'LICENSE.txt') -Destination $license
Compress-Archive -LiteralPath $exe,$license,(Join-Path $PSScriptRoot 'Portable.txt') -DestinationPath $zip -Force
$manifest = [ordered]@{
	version = $Version
	size = $setup.Length
	sha256 = (Get-FileHash -LiteralPath $setup.FullName).Hash.ToLowerInvariant()
} | ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $out 'update.json'), $manifest + [Environment]::NewLine)
Get-ChildItem -LiteralPath $out | Select-Object Name, Length
Write-Host "Output: $out"
