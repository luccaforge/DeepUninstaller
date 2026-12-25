# DeepUninstaller

Desinstalador profundo para Windows (C# .NET 10 + WPF). Ele roda o desinstalador oficial e depois procura tudo o que sobrou: AppData (Local, Roaming e LocalLow), ProgramData, Documentos, Jogos Salvos, Program Files, registro, serviços, tarefas agendadas, atalhos e conteúdo de loja (Workshop, shader cache, userdata da Steam, manifests da Epic, GOG e Ubisoft).

Baixe o instalador e veja a página do projeto: https://luccaforge.github.io/DeepUninstaller/

## Executável
`dist\DeepUninstaller-Setup.exe` (gerado por `tools\build-installer.ps1`) é o instalador. Ele é o próprio programa: ao ser aberto, mostra a tela de instalação e se copia para a pasta escolhida como `DeepUninstaller.exe`. O mesmo executável também desinstala o DeepUninstaller (`--uninstall`), então só existe um runtime .NET embutido.

Se o DeepUninstaller já estiver instalado, o instalador mostra a versão instalada e um botão **Atualizar** ao lado de **Instalar**. Ele substitui o programa na mesma pasta, com os mesmos atalhos, e mantém as configurações, a quarentena e os bloqueios de processos. Com `--silent`, o instalador atualiza sozinho quando encontra uma instalação.

| Uso | Comando |
|---|---|
| Abrir o programa | `DeepUninstaller.exe` |
| Instalar | `DeepUninstaller-Setup.exe` (ou `DeepUninstaller.exe --install`) |
| Desinstalar o DeepUninstaller | `DeepUninstaller.exe --uninstall [--silent]` |
| Remover um programa sem janela | `DeepUninstaller.exe --remove "Nome" [--apply] [--no-native] [--interactive-native] [--include-caution]` |

Sem `--apply`, a remoção pela linha de comando é só uma simulação. Ela remove apenas o que a janela marcaria sozinha: saves, itens perigosos e itens bloqueados nunca saem por ali. Códigos de saída: 0 ok, 1 erro, 2 não encontrado, 3 nome ambíguo, 4 removido com falhas.

Também dá para clicar com o botão direito num programa, atalho ou pasta e escolher **Desinstalar com DeepUninstaller** (no Windows 11, em "Mostrar mais opções").

## O que ele faz
- **Remove um programa ou vários de uma vez**: marque na lista e use "Desinstalar marcados". Cada um roda o próprio desinstalador, e você revisa as sobras de todos juntos.
- **Apps da Microsoft Store e jogos do Xbox**, além de programas comuns, MSI, programas soltos, Steam, Epic, GOG, EA e Ubisoft.
- **Sobras** de programas já removidos e escaneamento de pastas.
- **Processos**: por que cada um está aberto, se vale fechar, e como impedir que ele reabra.
- **Inicialização**: liga e desliga o que abre com o Windows, sem apagar nada.
- **Monitor de instalação**, que pode ficar perto do relógio com a janela fechada (Configurações).
- **Relatório** da remoção em HTML ou CSV.
- **Português e inglês** (Configurações > Idioma).

## Segurança
- **Modo simulação** ligado por padrão: o programa mostra o que seria removido, sem alterar nada.
- Cada item recebe um nível de risco: **Seguro**, **Atenção**, **Perigoso** ou **Bloqueado**.
  - Saves e itens achados só por semelhança de nome nunca vêm marcados.
  - Caminhos que só uma lista da internet documenta nunca são "Seguro".
  - Itens perigosos exigem desbloqueio explícito.
  - Pastas do sistema, raízes de launchers e perfis de **outros usuários** nunca são removidos.
- **Desinstaladores de programas por usuário** (entradas em HKCU) rodam **sem** privilégio de administrador. Qualquer programa consegue gravar ali, então o comando de lá nunca herda o administrador do DeepUninstaller. A limpeza das sobras continua completa. Desinstaladores em locais estranhos (Temp, Downloads) geram um aviso.
- **Usuário certo:** se o DeepUninstaller for elevado com a senha de outra conta (UAC), ele varre o HKCU e o perfil de quem está usando o PC, e não os do administrador.
- Tudo vai para uma **quarentena** que pode ser restaurada:
  - arquivos são movidos dentro da mesma unidade, então é instantâneo mesmo em jogos de 100 GB;
  - chaves do registro são exportadas em `.reg`;
  - valores do registro, serviços e tarefas ficam guardados no manifesto;
  - o manifesto é gravado **antes e depois de cada item** (journal). Se o PC desligar no meio, a sessão é conferida ao reabrir e tudo o que saiu do lugar continua restaurável;
  - serviços restaurados são recriados na hora, sem reiniciar (quando a conta do serviço permite).
- Arquivos de launchers (ex.: `LauncherInstalled.dat` da Epic), manifestos e configurações são gravados de forma atômica, com cópia `.bak`.
- Dá para restaurar só alguns itens de uma remoção e juntar com o que já existe no lugar original.
- Nada sai da quarentena sozinho: vencido o prazo, o programa pergunta. Remoções com saves têm um prazo próprio, maior.
- **Ponto de restauração do Windows** opcional antes de remover (precisa da Proteção do Sistema ligada).
- Se o programa estiver aberto, ele avisa e se oferece para fechar antes de remover.
- **Atualização**: só com a internet ligada, e o instalador baixado só é aberto se bater com o SHA-256 informado pelo GitHub.
- Backup opcional em `.zip` do programa inteiro e/ou dos saves.
- **Monitor de instalação**: percebe na hora quando um instalador abre e tira uma foto do sistema antes e depois. O rastro é a evidência mais forte na hora de remover. O que outros programas criarem durante a instalação também entra no rastro, então os itens continuam passando pela revisão.
- **Internet** desligada até você aceitar. Só o nome do programa é enviado. A lista de saves de jogos (Ludusavi) é baixada de um commit fixo e conferida por SHA-256.
- Ao desinstalar o DeepUninstaller, os **bloqueios de processos** são desfeitos. Com "apagar dados", a quarentena de **todas as unidades** também é apagada.

## Dados
Ficam em `C:\ProgramData\DeepUninstaller`:

| Caminho | Conteúdo |
|---|---|
| `Quarantine\` | sessões da quarentena (as de outras unidades ficam em `X:\DeepUninstaller.Quarantine`) |
| `historico.log` | histórico legível: o que foi removido, restaurado ou excluído e quando |
| `logs\AAAA-MM-DD.log` | log técnico (30 dias). Com `DEEPUNINSTALLER_VERBOSE=1`, registra também cada erro ignorado |
| `users\<SID>\settings.json` | configurações, uma por usuário do PC |
| `Traces\`, `Monitor\` | rastros do monitor de instalação |
| `process-quarantine.json` | bloqueios de processos ativos |

## Desenvolvimento
Requer o SDK do .NET 10 (veja `global.json`).
```
dotnet test tests/DeepUninstaller.Core.Tests --filter "Category!=Integration"
dotnet run --project tools/DeepUninstaller.Cli -- list
dotnet run --project tools/DeepUninstaller.Cli -- scan "Nome do programa"      # só leitura
dotnet run --project tools/DeepUninstaller.Cli -- remove "Nome do programa"    # simulação
powershell -File tools/build-installer.ps1                                     # testes + dist\DeepUninstaller-Setup.exe
```
- A versão fica só em `Directory.Build.props`.
- Testes marcados `[Trait("Category", "Integration")]` dependem do Windows de uma máquina específica e ficam fora da CI.
- A CI (`.github/workflows/build.yml`) compila com avisos tratados como erro, roda os testes e publica o instalador como artefato.
- Para atualizar a lista do Ludusavi: escolha um commit com algumas semanas de idade, baixe `data/manifest.yaml` desse commit e atualize `ManifestCommit` e `ManifestSha256` em `LudusaviSource.cs`.
- Textos: o português fica no código, dentro de `L.T("…")` ou `L.F($"…")` (no XAML, `{c:T '…'}`), e serve de chave para o inglês em `src/DeepUninstaller.Core/Lang/en.json`. Os testes acusam texto sem tradução.
- Para builds de teste sem o pedido de administrador: `-p:NoAdminManifest=true`.

## Assinatura
Um programa que pede administrador e mexe em IFEO, serviços e registro sem assinatura digital costuma ser barrado pelo SmartScreen e marcado por antivírus. Antes de distribuir, assine o `DeepUninstaller-Setup.exe`, por exemplo com o [Azure Trusted Signing](https://learn.microsoft.com/azure/trusted-signing/) ou um certificado de assinatura de código:
```
signtool sign /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 /dlib <Azure.CodeSigning.Dlib.dll> /dmdf metadata.json dist\DeepUninstaller-Setup.exe
```
