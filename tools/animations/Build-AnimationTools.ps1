# Shared by source builds and the Windows installer. No game files or prebuilt binaries required.
[CmdletBinding()]
param([string]$Acl = "$PSScriptRoot/bin/acl")
$ErrorActionPreference = 'Stop'
$output = [IO.Directory]::CreateDirectory("$PSScriptRoot/bin").FullName
if (!(Test-Path -LiteralPath $Acl)) {
    git clone --depth 1 --branch v1.3.5 https://github.com/nfrechette/acl.git $Acl
    if ($LASTEXITCODE -or (git -C $Acl rev-parse HEAD) -ne '2c6f9452f3c262e4e5c4eec1792d15690ce7749a') {
        throw 'Could not retrieve the pinned Animation Compression Library.'
    }
    git -C $Acl submodule update --init --depth 1 -- external/rtm
    if ($LASTEXITCODE) { throw 'Could not retrieve the pinned RTM submodule.' }
}
& "$PSScriptRoot/Build-MotionCodec.ps1" -Acl $Acl -Output $output
& "$PSScriptRoot/Build-FbxSamples.ps1" -Output $output
