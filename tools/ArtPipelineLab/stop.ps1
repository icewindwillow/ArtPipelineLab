$Root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$PidFile = Join-Path $Root 'Library/ArtPipeline/artpipelinelab.pid'
if (Test-Path $PidFile) {
  $pid = Get-Content $PidFile | Select-Object -First 1
  if ($pid -and (Get-Process -Id $pid -ErrorAction SilentlyContinue)) { Stop-Process -Id $pid }
  Remove-Item $PidFile -Force
}
Write-Host 'ArtPipelineLab 已停止。'
