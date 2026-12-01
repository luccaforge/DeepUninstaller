# Gera dist\DeepUninstaller-Setup.exe.
# O instalador É o próprio programa: ao ser aberto com "Setup" no nome, ele mostra a tela de instalação e se copia
# para a pasta escolhida como DeepUninstaller.exe (que também é o desinstalador, com --uninstall).
# Resultado: um único runtime .NET embutido, em vez de dois (instalador + programa) e um Uninstall.exe gigante.
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out  = Join-Path $root 'obj\app-publish'
$dist = Join-Path $root 'dist'

if (-not $SkipTests) {
    Write-Host '1/3 Rodando os testes...'
    dotnet test "$root\tests\DeepUninstaller.Core.Tests" -c Release --nologo -v q --filter "Category!=Integration"
    if ($LASTEXITCODE) { throw 'Os testes falharam.' }
} else { Write-Host '1/3 Testes pulados (-SkipTests).' }

Write-Host '2/3 Publicando o programa...'
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish "$root\src\DeepUninstaller.App" -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $out | Out-Null
if ($LASTEXITCODE) { throw 'Falha ao publicar o programa.' }

Write-Host '3/3 Gerando o instalador...'
New-Item -ItemType Directory -Force $dist | Out-Null
Copy-Item "$out\DeepUninstaller.exe" "$dist\DeepUninstaller-Setup.exe" -Force
$mb = [math]::Round((Get-Item "$dist\DeepUninstaller-Setup.exe").Length / 1MB, 1)
Write-Host "Pronto: $dist\DeepUninstaller-Setup.exe ($mb MB)"
Write-Host 'Dica: assine o executável antes de distribuir (veja o README, seção "Assinatura").'
