# DeepUninstaller

Desinstalador profundo para Windows (C# .NET 8 + WPF). Ele roda o desinstalador oficial e depois procura tudo o que sobrou: AppData (Local, Roaming e LocalLow), ProgramData, Documentos, Jogos Salvos, Program Files, registro, serviços, tarefas agendadas, atalhos e conteúdo de loja (Workshop, shader cache, userdata da Steam, manifests da Epic, GOG e Ubisoft).

## Executável
`publish\DeepUninstaller.exe` é um arquivo único que pede administrador ao abrir.

## Segurança
- **Modo simulação** ligado por padrão: o programa mostra o que seria removido, sem alterar nada.
- Cada item recebe um nível de risco: **Seguro**, **Atenção**, **Perigoso** ou **Bloqueado**.
  - Saves e itens achados só por semelhança de nome nunca vêm marcados.
  - Itens perigosos exigem desbloqueio explícito.
  - Pastas do sistema e raízes de launchers nunca são removidas.
- Tudo vai para uma **quarentena** que pode ser restaurada:
  - arquivos são movidos para a mesma unidade, então é instantâneo mesmo em jogos de 100 GB;
  - chaves do registro são exportadas em `.reg`;
  - valores do registro, serviços e tarefas são guardados no manifesto.
- Backup opcional em `.zip` do programa inteiro e/ou dos saves.
- **Monitor de instalação**: tira uma foto do sistema antes e depois de instalar algo. O rastro gerado é usado depois para uma remoção com 100% de certeza.

Os dados ficam em `C:\ProgramData\DeepUninstaller`, com quarentena, rastros e configurações.

## Desenvolvimento
```
dotnet test tests/DeepUninstaller.Core.Tests
dotnet run --project tools/DeepUninstaller.Cli -- list
dotnet run --project tools/DeepUninstaller.Cli -- scan "Nome do programa"   # só leitura
dotnet publish src/DeepUninstaller.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```
