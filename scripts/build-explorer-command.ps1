param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][Guid]$ClassId,
    [switch]$Test
)
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSIX packaging requires Visual Studio C++ x64 build tools.' }
$source = Join-Path $PSScriptRoot '..\packaging\ExplorerCommand'
$build = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
if ($Test -and (Test-Path -LiteralPath (Join-Path $build 'CloudInlet.exe'))) {
    throw 'Use a fresh staging directory so the Explorer command test cannot overwrite CloudInlet.exe.'
}
Import-Module (Join-Path $vs 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64 -no_logo'
Push-Location -LiteralPath $build
try {
    "#define CLOUDINLET_SHARE_CLSID ""$ClassId""" | Set-Content -LiteralPath 'ShareClass.h' -Encoding ascii
    $flags = '/nologo','/std:c++17','/EHsc','/W4','/WX','/O2','/MT','/DUNICODE','/D_UNICODE','/guard:cf','/I.'
    @('EXPORTS', 'DllGetClassObject PRIVATE', 'DllCanUnloadNow PRIVATE') | Set-Content -LiteralPath 'Share.def' -Encoding ascii
    & cl.exe @flags /LD (Join-Path $source 'ShareCommand.cpp') /Fe:CloudInlet.Explorer.dll /link /DEF:Share.def runtimeobject.lib ole32.lib shlwapi.lib uuid.lib
    if ($LASTEXITCODE) { throw 'The native Explorer Share command did not compile.' }
    if ($Test) {
        & cl.exe @flags (Join-Path $source 'TestShareCommand.cpp') /Fe:CloudInlet.exe /link ole32.lib shell32.lib uuid.lib /SUBSYSTEM:WINDOWS
        if ($LASTEXITCODE) { throw 'The Explorer command test did not compile.' }
        $probe = Start-Process -FilePath (Join-Path $build 'CloudInlet.exe') -WorkingDirectory $build -WindowStyle Hidden -PassThru -Wait
        if ($probe.ExitCode) { throw "Explorer command validation failed at line $($probe.ExitCode)." }
    }
} finally { Pop-Location }
