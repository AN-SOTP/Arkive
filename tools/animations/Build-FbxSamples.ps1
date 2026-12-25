param([string]$Output = "$PSScriptRoot/bin")
$ErrorActionPreference = 'Stop'
$dir = [IO.Directory]::CreateDirectory($Output).FullName
$src = [IO.Directory]::CreateDirectory("$dir/ufbx-0.25.0").FullName
$pin = '29903ab594e6c569e41ec1bf683aff23a5356116'
$hashes = @{
    'ufbx.c' = 'FEC0FC4FC19B5448BDA73107A55AD3A64F84A05DB87137F00D1CB06E77216F97'
    'ufbx.h' = '8143498EFAF5D79B78366E1C5017CF6A43302B0D3F80837D051530571BA9CE65'
    'LICENSE' = '0DD48EBADF52273C736256325C8F078C03C8BB4FACEE22A4122DE0AD3F615391'
}
foreach ($name in $hashes.Keys) {
    $file = Join-Path $src $name
    if (!(Test-Path -LiteralPath $file)) {
        Invoke-WebRequest -Uri "https://raw.githubusercontent.com/ufbx/ufbx/$pin/$name" -OutFile $file
    }
    if ((Get-FileHash -LiteralPath $file).Hash -ne $hashes[$name]) { throw "Unexpected ufbx digest: $name" }
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Visual Studio C++ tools not found.' }
& "$vs/Common7/Tools/Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
& cl.exe /nologo /O2 /MT /D_CRT_SECURE_NO_WARNINGS /c "/Fo$dir/ufbx.obj" "$src/ufbx.c"
if ($LASTEXITCODE) { throw 'ufbx build failed.' }
& cl.exe /nologo /std:c++17 /O2 /EHsc /MT /D_CRT_SECURE_NO_WARNINGS "/I$src" "/Fo$dir/FbxSamples.obj" "/Fe$dir/Arkive.FbxSamples.exe" "$PSScriptRoot/FbxSamples.cpp" "$dir/ufbx.obj"
if ($LASTEXITCODE) { throw 'FBX sampler build failed.' }
Copy-Item -LiteralPath "$src/LICENSE" -Destination "$dir/Arkive.FbxSamples.ufbx-LICENSE.txt"
