$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$Publish = Join-Path $PSScriptRoot 'publish'
$PidFile = Join-Path $Root 'Library/ArtPipeline/artpipelinelab.pid'
New-Item -ItemType Directory -Force (Split-Path $PidFile) | Out-Null
if (-not (Test-Path (Join-Path $Publish 'ArtPipelineLab.exe'))) {
  throw '尚未安装发布包，请先运行 .\tools\ArtPipelineLab\install-windows.ps1'
}
if (Test-Path $PidFile) {
  $old = Get-Content $PidFile | Select-Object -First 1
  if ($old -and (Get-Process -Id $old -ErrorAction SilentlyContinue)) {
    Write-Host 'ArtPipelineLab 已在运行: http://127.0.0.1:5182'; exit 0
  }
}
Set-Location $Root
$log = Join-Path $Root 'Library/ArtPipeline/artpipelinelab.log'
$p = Start-Process (Join-Path $Publish 'ArtPipelineLab.exe') -WorkingDirectory $Root -RedirectStandardOutput $log -RedirectStandardError $log -PassThru
$p.Id | Set-Content $PidFile
Write-Host 'ArtPipelineLab 已启动: http://127.0.0.1:5182'
