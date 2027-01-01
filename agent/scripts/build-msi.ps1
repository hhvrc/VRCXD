# Run with PowerShell 7, WiX 5 and the matching WixToolset.UI.wixext installed.
param(
    [Parameter(Mandatory)][version] $Version,
    [string] $Bin = "$PSScriptRoot/../target/release",
    [string] $Output = "$PSScriptRoot/../../build"
)
$ErrorActionPreference = 'Stop'
if ($Version.Build -lt 0 -or $Version.Revision -ge 0 -or $Version.Major -gt 255 -or
    $Version.Minor -gt 255 -or $Version.Build -gt 65535) {
    throw 'Supply a three-part MSI version no higher than 255.255.65535.'
}
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$Bin = (Resolve-Path $Bin).Path
$Output = [IO.Directory]::CreateDirectory($Output).FullName
$work = [IO.Directory]::CreateDirectory("$Output/msi-$Version").FullName
$license = (Get-Content -Raw -LiteralPath "$root/LICENSE").Replace('\', '\\').Replace('{', '\{').Replace('}', '\}')
$license = $license -replace '\r?\n', '\par '
[IO.File]::WriteAllText("$work/license.rtf", '{\rtf1\ansi\fs20 ' + $license + '}')
$msi = "$Output/VRCXD-Agent-$Version-win-x64.msi"
wix build "$PSScriptRoot/agent.wxs" -arch x64 -ext WixToolset.UI.wixext -intermediateFolder "$work/obj" `
    -d "Bin=$Bin" -d "Root=$root" -d "License=$work/license.rtf" -d "Version=$Version" -o $msi
if ($LASTEXITCODE) { throw 'WiX build failed.' }
# Inspect the actual cabinet, without invoking Windows Installer or starting a second agent.
wix msi decompile $msi -sui -o "$work/checked.wxs" -x "$work/extracted"
if ($LASTEXITCODE) { throw 'Failed to inspect the MSI.' }
foreach ($file in @{ AgentExe = "$Bin/vrcxd-agent.exe"; OpenVR = "$Bin/openvr_api.dll"; LicenseFile = "$root/LICENSE" }.GetEnumerator()) {
    $packed = Get-FileHash -LiteralPath "$work/extracted/File/$($file.Key)"
    if ($packed.Hash -ne (Get-FileHash -LiteralPath $file.Value).Hash) {
        throw "Incorrect MSI payload for $($file.Key)."
    }
}
[xml] $source = Get-Content -Raw -LiteralPath "$work/checked.wxs"
$voice = $source.SelectSingleNode("//*[local-name()='Shortcut' and @Id='VoiceSettings']")
$shortcut = $source.SelectSingleNode("//*[local-name()='Shortcut' and @Id='StartAgent']")
$login = $source.SelectSingleNode("//*[local-name()='RegistryValue' and @Name='VRCXD Agent']")
if ($source.Wix.Package.Scope -ne 'perUser' -or $source.Wix.Package.Version -ne "$Version" -or
    $voice.Target -ne '[#AgentExe]' -or $voice.Arguments -ne 'open-url vrcx://voice-settings' -or
    $shortcut.Target -ne '[#AgentExe]' -or $shortcut.Arguments -ne 'run' -or
    $login.Root -ne 'HKCU' -or $login.Value -ne '"[#AgentExe]" run') {
    throw 'The MSI does not register the per-user agent as expected.'
}
$msi
