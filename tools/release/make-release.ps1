# Builds the two release zips from this source tree:
#   InfiniDesktop-<version>.zip             the program, its agent, updater and plugins (no test tools)
#   Plugin-SDK-for-InfiniDesktop-<version>.zip   the SDKs, the examples and PluginHarness
# The SDK's name doesn't start with "InfiniDesktop": InfiniDesktop offers InfiniDesktop*.zip in Downloads as an update.
param([string]$Out = "$PSScriptRoot\..\..\release")
$ErrorActionPreference = "Stop"
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.InfiniDesktopVersion | Where-Object { $_ }
$testTools = "plugins\DualTest", "tools"   # for measuring InfiniDesktop itself, not for its users

dotnet build "$root\InfiniDesktop.sln" -c Release -v q -nologo -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw "The build failed" }
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$stage = Join-Path ([IO.Path]::GetTempPath()) ("InfiniDesktop.release." + [Guid]::NewGuid().ToString("N"))
$app = "$stage\app\InfiniDesktop\net48"; $sdk = "$stage\sdk\InfiniDesktop-SDK"
$bin = "$root\bin\Release\net48"
function Copy-Clean($from, $to) {
    New-Item -ItemType Directory -Force $to | Out-Null
    Copy-Item "$from\*" $to -Recurse -Force
    Get-ChildItem $to -Recurse -Force -Directory | Where-Object { $_.Name -in "bin", "obj", "__pycache__" } | Remove-Item -Recurse -Force
    Get-ChildItem $to -Recurse -Force -File | Where-Object { $_.Name -match '\.(pdb|obj|log)$|\.log\.' } | Remove-Item -Force
}
try {
    Copy-Clean $bin $app
    foreach ($t in $testTools) { if (Test-Path "$app\$t") { Remove-Item "$app\$t" -Recurse -Force } }
    Copy-Item "$root\LICENSE" "$app\LICENSE.txt"
    Copy-Item "$root\THIRD-PARTY-NOTICES.txt" $app
    @"
InfiniDesktop $version

Start InfiniDesktop.exe in the net48 folder. The first time, it opens in a window; your desktop stays as it is.
The welcome card there has a button to use it as your desktop.
To stop it: right-click its icon by the clock > Exit.
To remove it: Settings > Starting > Remove InfiniDesktop's traces, then delete this folder.

Free software under the GNU GPL, version 3 (net48\LICENSE.txt). It comes without any warranty.
"@ | Set-Content "$stage\app\InfiniDesktop\READ ME.txt" -Encoding utf8

    Copy-Clean "$root\sdk" $sdk
    Copy-Clean "$bin\tools\PluginHarness" "$sdk\PluginHarness"
    Copy-Item "$root\LICENSE" "$sdk\PluginHarness\LICENSE.txt" # a part of InfiniDesktop (GPL), unlike the SDKs (MIT)
    New-Item -ItemType Directory "$sdk\csharp-dll", "$stage\sdk\docs" | Out-Null
    Copy-Item "$bin\InfiniDesktop.PluginSdk.dll" "$sdk\csharp-dll"
    Copy-Item "$root\docs\plugin-protocol.md" "$stage\sdk\docs" # the SDK's pages link to ../docs

    $zips = @(@("$stage\app\*", "$Out\InfiniDesktop-$version.zip"), @("$stage\sdk\*", "$Out\Plugin-SDK-for-InfiniDesktop-$version.zip"))
    foreach ($z in $zips) { Compress-Archive $z[0] $z[1] -Force; "{0}  {1:N1} MB  SHA-256 {2}" -f $z[1], ((Get-Item $z[1]).Length / 1MB), (Get-FileHash $z[1]).Hash }
}
finally { if (Test-Path $stage) { Remove-Item $stage -Recurse -Force } }
