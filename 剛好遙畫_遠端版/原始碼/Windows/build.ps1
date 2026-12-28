# 打包「剛好遙畫遠端版.exe」。需要 .NET 10 SDK;第一次要先在 Git Bash 執行 ..\native\build.sh。
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
dotnet publish RemoteDrawDirect.csproj -c Release -o dist --nologo -v q
if ($LASTEXITCODE) { exit 1 }
Compress-Archive -Force 'dist\剛好遙畫遠端版.exe' 'dist\剛好遙畫遠端版_Windows.zip'
Get-ChildItem dist
