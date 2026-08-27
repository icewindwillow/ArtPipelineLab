$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$Project = Join-Path $PSScriptRoot 'ArtPipelineLab.csproj'
$Publish = Join-Path $PSScriptRoot 'publish'
dotnet publish $Project -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $Publish
Write-Host "已安装 Windows 发布包到 $Publish"
