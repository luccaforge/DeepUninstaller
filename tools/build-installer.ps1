# Gera dist\DeepUninstaller-Setup.exe (instalador com o programa embutido).
$ErrorActionPreference = 'Stop'
$root  = Split-Path -Parent $PSScriptRoot
$setup = Join-Path $root 'tools\DeepUninstaller.Setup'
$tmp   = Join-Path $root 'obj\payload'

Write-Host '1/3 Publicando o programa...'
dotnet publish "$root\src\DeepUninstaller.App" -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$root\obj\app-publish" | Out-Null
if ($LASTEXITCODE) { throw 'Falha ao publicar o programa.' }

Write-Host '2/3 Empacotando...'
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $tmp | Out-Null
Copy-Item "$root\obj\app-publish\*" $tmp -Exclude *.pdb -Recurse
Remove-Item "$setup\payload.zip" -Force -ErrorAction SilentlyContinue
Compress-Archive -Path "$tmp\*" -DestinationPath "$setup\payload.zip" -CompressionLevel Optimal

Write-Host '3/3 Gerando o instalador...'
dotnet publish $setup -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$root\dist" | Out-Null
if ($LASTEXITCODE) { throw 'Falha ao gerar o instalador.' }
Get-ChildItem "$root\dist" | Where-Object Name -ne "DeepUninstaller-Setup.exe" | Remove-Item -Recurse -Force
Write-Host "Pronto: $root\dist\DeepUninstaller-Setup.exe"
