# Developer-only encoder and readback tool. Use upstream ACL v1.3.5 with its pinned RTM submodule.
param([Parameter(Mandatory)][string]$Acl, [Parameter(Mandatory)][string]$Output, [switch]$ReferenceCheck)
$ErrorActionPreference = 'Stop'
$Acl = (Resolve-Path $Acl).Path
if ((git -C $Acl rev-parse HEAD) -ne '2c6f9452f3c262e4e5c4eec1792d15690ce7749a' -or
    (git -C "$Acl/external/rtm" rev-parse HEAD) -ne 'f4ec074cc4e5f07c26f71cf7cdf3c5644ec0da46') {
    throw 'Expected ACL v1.3.5 and matching RTM.'
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Visual Studio C++ tools not found.' }
& "$vs/Common7/Tools/Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
$dir = [IO.Directory]::CreateDirectory($Output).FullName
$options = @()
if ($ReferenceCheck) { $options += '/DARKIVE_REFERENCE_CHECK' }
& cl.exe /nologo /std:c++17 /O2 /EHsc /fp:precise /DNOMINMAX /D_CRT_SECURE_NO_WARNINGS @options "/I$Acl/includes" "/I$Acl/external/rtm/includes" "/Fo$dir/MotionCodec.obj" "/Fe$dir/Arkive.MotionCodec.exe" "$PSScriptRoot/MotionCodec.cpp"
if ($LASTEXITCODE) { throw "Motion codec build failed." }
Copy-Item -LiteralPath "$Acl/LICENSE" -Destination "$dir/Arkive.MotionCodec.ACL-LICENSE.txt"
Copy-Item -LiteralPath "$Acl/external/rtm/LICENSE" -Destination "$dir/Arkive.MotionCodec.RTM-LICENSE.txt"
