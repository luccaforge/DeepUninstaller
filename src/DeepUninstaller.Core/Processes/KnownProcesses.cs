using DeepUninstaller.Core.Util;
namespace DeepUninstaller.Core.Processes;

internal enum ProcRole { Core, Host, Shell, Security, Hardware, Updater, Telemetry, Launcher, Background, Browser, Virtual, Dev }

/// <param name="Bias">Peso somado à nota: negativo = manter, positivo = pode fechar.</param>
internal sealed record KnownProc(string Friendly, ProcRole Role, int Bias, string What, string? Consequence = null);

/// <summary>
/// Dicionário de processos conhecidos. O que não está aqui NÃO é problema: o <see cref="ProcessAdvisor"/> também julga por
/// comportamento (janela, CPU, serviço, inicialização). Esta lista só acrescenta o "o que é" e o "o que acontece se fechar".
/// </summary>
internal static class KnownProcesses
{
    public static string RoleLabel(ProcRole r) => r switch
    {
        ProcRole.Core => L.T("Núcleo do Windows"),
        ProcRole.Host => L.T("Hospedeiro de serviços"),
        ProcRole.Shell => L.T("Interface do Windows"),
        ProcRole.Security => L.T("Segurança"),
        ProcRole.Hardware => "Hardware / driver",
        ProcRole.Updater => L.T("Atualizador / relatório de erros"),
        ProcRole.Telemetry => L.T("Telemetria"),
        ProcRole.Launcher => L.T("Launcher de jogos"),
        ProcRole.Background => L.T("App em segundo plano"),
        ProcRole.Browser => L.T("Navegador"),
        ProcRole.Virtual => L.T("Máquina virtual"),
        _ => L.T("Desenvolvimento"),
    };

    public static KnownProc? Find(string exeName)
    {
        var n = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeName[..^4] : exeName;
        return Table.TryGetValue(n, out var k) ? k : null;
    }

    private static readonly Dictionary<string, KnownProc> Table = Build();

    private static Dictionary<string, KnownProc> Build()
    {
        var d = new Dictionary<string, KnownProc>(StringComparer.OrdinalIgnoreCase);
        void K(string key, string friendly, ProcRole role, int bias, string what, string? consequence = null) =>
            d[key] = new KnownProc(friendly, role, bias, what, consequence);

        // ---- Núcleo do Windows (bloqueados) ----
        K("system", L.T("Sistema (kernel)"), ProcRole.Core, 0, L.T("Kernel e drivers do Windows."));
        K("registry", L.T("Registro do Windows"), ProcRole.Core, 0, L.T("Mantém o registro do Windows na memória."));
        K("smss", L.T("Gerenciador de sessões"), ProcRole.Core, 0, L.T("Cria as sessões de usuário na inicialização."));
        K("csrss", L.T("Subsistema cliente/servidor"), ProcRole.Core, 0, L.T("Gerencia janelas e consoles."));
        K("wininit", L.T("Inicialização do Windows"), ProcRole.Core, 0, L.T("Inicia serviços e o controle de segurança."));
        K("winlogon", L.T("Logon do Windows"), ProcRole.Core, 0, L.T("Controla login, logoff e bloqueio de tela."));
        K("services", L.T("Controlador de serviços"), ProcRole.Core, 0, L.T("Inicia e para todos os serviços do Windows."));
        K("lsass", L.T("Autoridade de segurança local"), ProcRole.Core, 0, L.T("Autentica logins e senhas."));
        K("lsm", L.T("Gerenciador de sessões locais"), ProcRole.Core, 0, L.T("Controla as sessões de usuário."));
        K("dwm", L.T("Gerenciador de janelas da área de trabalho"), ProcRole.Core, 0, L.T("Desenha todas as janelas e efeitos na tela."));
        K("fontdrvhost", L.T("Host de drivers de fonte"), ProcRole.Core, 0, L.T("Carrega fontes de forma isolada e segura."));
        K("memory compression", L.T("Compressão de memória"), ProcRole.Core, 0, L.T("Comprime dados na RAM para caber mais coisa. Ele AJUDA a memória."));
        K("secure system", L.T("Sistema seguro"), ProcRole.Core, 0, L.T("Parte do isolamento de segurança do Windows (VBS)."));
        K("svchost", L.T("Hospedeiro de serviços do Windows"), ProcRole.Host, 0, L.T("Executa serviços do Windows; cada instância hospeda um ou mais."));

        // ---- Interface do Windows ----
        K("explorer", L.T("Explorador do Windows"), ProcRole.Shell, -45, L.T("Barra de tarefas, menu Iniciar, área de trabalho e janelas de pasta."), L.T("A barra de tarefas e as pastas somem até o Explorer reiniciar."));
        K("sihost", "Shell Infrastructure Host", ProcRole.Shell, -35, L.T("Parte da interface: notificações, menu Iniciar e painéis."));
        K("taskhostw", L.T("Host de tarefas do Windows"), ProcRole.Shell, -25, L.T("Executa tarefas que rodam junto da sua sessão."));
        K("runtimebroker", "Runtime Broker", ProcRole.Shell, -10, L.T("Controla permissões dos apps da Microsoft Store. Consome pouco."));
        K("shellexperiencehost", "Shell Experience Host", ProcRole.Shell, -15, L.T("Painéis do Windows (calendário, relógio, central de ações)."));
        K("startmenuexperiencehost", L.T("Menu Iniciar"), ProcRole.Shell, -15, L.T("O menu Iniciar."));
        K("searchhost", L.T("Pesquisa do Windows"), ProcRole.Shell, -5, L.T("Caixa de pesquisa e menu Iniciar."));
        K("searchapp", L.T("Pesquisa do Windows"), ProcRole.Shell, -5, L.T("Caixa de pesquisa da barra de tarefas."));
        K("textinputhost", L.T("Entrada de texto"), ProcRole.Shell, -25, L.T("Teclado de toque, emojis e ditado (Win + .)."));
        K("applicationframehost", "Application Frame Host", ProcRole.Shell, -20, L.T("Moldura das janelas de apps modernos (UWP)."));
        K("ctfmon", L.T("Método de entrada (CTF)"), ProcRole.Shell, -30, L.T("Teclado, idioma e acentuação. Sem ele, digitar em alguns apps para de funcionar."));
        K("dllhost", L.T("Host COM"), ProcRole.Shell, -10, L.T("Hospeda componentes COM (miniaturas, visualizadores)."));
        K("conhost", L.T("Host de console"), ProcRole.Shell, -20, L.T("Janela de terminal/linha de comando. Existe um por terminal aberto."), L.T("O terminal ligado a ele fecha."));
        K("wmiprvse", L.T("Provedor WMI"), ProcRole.Shell, -15, L.T("Responde consultas de monitores de sistema e ferramentas de hardware."));
        K("audiodg", L.T("Isolamento de gráficos de áudio"), ProcRole.Shell, -30, L.T("Motor de áudio do Windows."), L.T("O som para até o Windows reiniciar o serviço de áudio."));
        K("securityhealthsystray", L.T("Ícone da Segurança do Windows"), ProcRole.Security, -10, L.T("Ícone da Segurança do Windows perto do relógio."));
        K("wudfhost", L.T("Drivers em modo usuário"), ProcRole.Hardware, -20, L.T("Drivers de sensores, celulares, câmeras e impressoras."));
        K("spoolsv", L.T("Spooler de impressão"), ProcRole.Shell, 12, L.T("Gerencia a fila de impressão."), L.T("Imprimir deixa de funcionar. Se você não usa impressora, pode parar."));

        // ---- Segurança ----
        K("msmpeng", L.T("Antivírus do Windows Defender"), ProcRole.Security, -45, L.T("Protege o PC em tempo real."), L.T("O PC fica sem proteção em tempo real."));
        K("nissrv", L.T("Proteção de rede do Defender"), ProcRole.Security, -40, L.T("Parte do Windows Defender."));
        K("mpdefendercoreservice", L.T("Núcleo do Defender"), ProcRole.Security, -40, L.T("Parte do Windows Defender."));
        K("securityhealthservice", L.T("Serviço da Segurança do Windows"), ProcRole.Security, -35, L.T("Informa ao Windows o estado da proteção."));
        K("sgrmbroker", L.T("Monitor de integridade do sistema"), ProcRole.Security, -30, L.T("Verifica a integridade do sistema."));
        K("smartscreen", "SmartScreen", ProcRole.Security, -20, L.T("Verifica reputação de programas e sites."));

        // ---- Atualizadores, relatórios de erro e telemetria ----
        K("googleupdate", L.T("Atualizador do Google"), ProcRole.Updater, 55, L.T("Só procura atualizações de produtos Google."), L.T("Nada. Ele volta sozinho quando precisar."));
        K("googlecrashhandler", L.T("Relatório de erros do Google"), ProcRole.Updater, 55, L.T("Envia relatórios de falha do Chrome/Google."));
        K("googlecrashhandler64", L.T("Relatório de erros do Google"), ProcRole.Updater, 55, L.T("Envia relatórios de falha do Chrome/Google."));
        K("crashpad_handler", L.T("Relatório de falhas (Crashpad)"), ProcRole.Updater, 50, L.T("Só envia relatório se o programa travar."));
        K("microsoftedgeupdate", L.T("Atualizador do Edge"), ProcRole.Updater, 55, L.T("Só procura atualizações do Edge/WebView2."));
        K("onedrivestandaloneupdater", L.T("Atualizador do OneDrive"), ProcRole.Updater, 55, L.T("Só procura atualizações do OneDrive."));
        K("armsvc", L.T("Atualizador do Adobe Acrobat"), ProcRole.Updater, 50, L.T("Só procura atualizações da Adobe."));
        K("adobeupdateservice", L.T("Atualizador da Adobe"), ProcRole.Updater, 50, L.T("Só procura atualizações da Adobe."));
        K("jusched", L.T("Atualizador do Java"), ProcRole.Updater, 55, L.T("Só procura atualizações do Java."));
        K("steamerrorreporter", L.T("Relatório de erros da Steam"), ProcRole.Updater, 55, L.T("Só envia relatório se a Steam travar."));
        K("unitycrashhandler64", L.T("Relatório de falhas (Unity)"), ProcRole.Updater, 55, L.T("Só age se um jogo Unity travar."));
        K("werfault", L.T("Relatório de erros do Windows"), ProcRole.Updater, 45, L.T("Aparece quando um programa trava."));
        K("wermgr", L.T("Relatório de erros do Windows"), ProcRole.Updater, 45, L.T("Envia relatórios de erros à Microsoft."));
        K("compattelrunner", L.T("Telemetria de compatibilidade"), ProcRole.Telemetry, 55, L.T("Coleta dados de uso para a Microsoft."), L.T("Nada. É só telemetria."));
        K("devicecensus", L.T("Censo de dispositivo"), ProcRole.Telemetry, 55, L.T("Envia dados do hardware para a Microsoft."));
        K("nvtelemetrycontainer", L.T("Telemetria NVIDIA"), ProcRole.Telemetry, 45, L.T("Envia dados de uso para a NVIDIA."));
        K("tiworker", L.T("Instalador de atualizações do Windows"), ProcRole.Shell, -50, L.T("Instalando atualizações do Windows. Não interrompa."), L.T("Pode corromper uma atualização em andamento."));
        K("trustedinstaller", L.T("Instalador de módulos do Windows"), ProcRole.Shell, -50, L.T("Instala e remove componentes do Windows. Não interrompa."));
        K("mousocoreworker", L.T("Orquestrador de atualizações"), ProcRole.Shell, -10, L.T("Coordena o Windows Update."));

        // ---- Apps que ficam rodando em segundo plano ----
        K("onedrive", "OneDrive", ProcRole.Background, 25, L.T("Sincroniza seus arquivos com a nuvem."), L.T("A sincronização pausa até você abrir de novo."));
        K("teams", "Microsoft Teams", ProcRole.Background, 30, L.T("Chat e reuniões."), L.T("Você deixa de receber mensagens e chamadas."));
        K("ms-teams", "Microsoft Teams", ProcRole.Background, 30, L.T("Chat e reuniões."), L.T("Você deixa de receber mensagens e chamadas."));
        K("msteams", "Microsoft Teams", ProcRole.Background, 30, L.T("Chat e reuniões."), L.T("Você deixa de receber mensagens e chamadas."));
        K("discord", "Discord", ProcRole.Background, 25, L.T("Chat de voz e texto."), L.T("Você sai da chamada e deixa de receber mensagens."));
        K("spotify", "Spotify", ProcRole.Background, 20, L.T("Player de música."), L.T("A música para."));
        K("slack", "Slack", ProcRole.Background, 15, L.T("Chat de trabalho."), L.T("Você deixa de receber mensagens."));
        K("telegram", "Telegram", ProcRole.Background, 10, L.T("Mensageiro."));
        K("whatsapp", "WhatsApp", ProcRole.Background, 10, L.T("Mensageiro."));
        K("skype", "Skype", ProcRole.Background, 30, L.T("Chamadas e chat."));
        K("skypebridge", L.T("Skype (ponte)"), ProcRole.Background, 40, L.T("Componente do Skype em segundo plano."));
        K("widgets", L.T("Widgets do Windows"), ProcRole.Background, 45, L.T("Painel de notícias/clima da barra de tarefas."), L.T("O painel de widgets some até ser aberto de novo."));
        K("widgetservice", L.T("Widgets do Windows"), ProcRole.Background, 45, L.T("Serviço do painel de widgets."));
        K("phoneexperiencehost", L.T("Vínculo com o celular"), ProcRole.Background, 45, L.T("Recurso 'Vincular ao celular'. Inútil se você não usa."));
        K("yourphone", L.T("Vínculo com o celular"), ProcRole.Background, 45, L.T("Recurso 'Vincular ao celular'. Inútil se você não usa."));
        K("gamebar", "Xbox Game Bar", ProcRole.Background, 40, L.T("Barra de jogos (Win + G)."), L.T("A Game Bar para de abrir até o próximo uso."));
        K("gamebarftserver", "Xbox Game Bar", ProcRole.Background, 40, L.T("Componente da Game Bar."));
        K("gamebarpresencewriter", "Xbox Game Bar", ProcRole.Background, 40, L.T("Componente da Game Bar."));
        K("xboxpcappft", L.T("Aplicativo Xbox"), ProcRole.Background, 40, L.T("Componente do app Xbox."));
        K("cortana", "Cortana", ProcRole.Background, 50, L.T("Assistente de voz descontinuado."));
        K("searchindexer", L.T("Indexador de pesquisa"), ProcRole.Background, 20, L.T("Lê seus arquivos em segundo plano para acelerar a busca."), L.T("A pesquisa de arquivos fica mais lenta até reindexar."));
        K("msedgewebview2", L.T("Motor web do Edge (WebView2)"), ProcRole.Background, 15, L.T("Motor web embutido que apps como Teams, Widgets e Office usam para mostrar páginas."), L.T("O app que usa esse motor perde a parte web da janela."));
        K("officeclicktorun", "Office Click-to-Run", ProcRole.Background, 15, L.T("Atualiza e gerencia o Microsoft Office."));
        K("dropbox", "Dropbox", ProcRole.Background, 20, L.T("Sincroniza arquivos com a nuvem."), L.T("A sincronização pausa."));
        K("googledrivefs", "Google Drive", ProcRole.Background, 20, L.T("Sincroniza arquivos com a nuvem."), L.T("A sincronização pausa."));
        K("ccxprocess", L.T("Adobe Creative Cloud (processo)"), ProcRole.Background, 35, L.T("Componente do Creative Cloud em segundo plano."));
        K("creative cloud ui helper", "Adobe Creative Cloud", ProcRole.Background, 35, L.T("Interface em segundo plano do Creative Cloud."));
        K("adobe desktop service", "Adobe Creative Cloud", ProcRole.Background, 35, L.T("Serviço de apoio do Creative Cloud."));
        K("adobecollabsync", "Adobe Collaboration Sync", ProcRole.Background, 40, L.T("Sincroniza comentários do Acrobat."));
        K("adobeipcbroker", "Adobe IPC Broker", ProcRole.Background, 40, L.T("Comunicação entre apps Adobe."));
        K("acrotray", "Acrobat Tray", ProcRole.Background, 45, L.T("Ícone do Acrobat perto do relógio."));
        K("wallpaper32", "Wallpaper Engine", ProcRole.Background, 10, L.T("Papel de parede animado."), L.T("O papel de parede animado para."));
        K("wallpaper64", "Wallpaper Engine", ProcRole.Background, 10, L.T("Papel de parede animado."), L.T("O papel de parede animado para."));

        // ---- Hardware / drivers ----
        K("nvdisplay.container", "NVIDIA Display Container", ProcRole.Hardware, -25, L.T("Serviço do driver da placa de vídeo NVIDIA."));
        K("nvcontainer", "NVIDIA Container", ProcRole.Hardware, 10, L.T("Overlay do GeForce Experience e serviços auxiliares."), L.T("O overlay da NVIDIA deixa de funcionar."));
        K("nvsphelper64", "NVIDIA Share", ProcRole.Hardware, 30, L.T("Gravação e overlay (ShadowPlay)."));
        K("igfxem", L.T("Intel Graphics (módulo)"), ProcRole.Hardware, 30, L.T("Atalhos e tray da Intel Graphics."));
        K("igfxtray", "Intel Graphics (tray)", ProcRole.Hardware, 30, L.T("Ícone da Intel Graphics."));
        K("rtkauduservice64", "Realtek Audio", ProcRole.Hardware, -10, L.T("Serviço do driver de áudio Realtek."));
        K("ravbg64", "Realtek HD Audio Manager", ProcRole.Hardware, 30, L.T("Gerenciador de áudio Realtek em segundo plano."));
        K("lghub", "Logitech G HUB", ProcRole.Hardware, 20, L.T("Configura mouse/teclado Logitech."), L.T("Perfis, DPI e iluminação voltam ao padrão do hardware."));
        K("lghub_agent", L.T("Logitech G HUB (agente)"), ProcRole.Hardware, 20, L.T("Agente do G HUB."), L.T("Perfis, DPI e iluminação voltam ao padrão do hardware."));
        K("lghub_updater", L.T("Logitech G HUB (atualizador)"), ProcRole.Updater, 55, L.T("Só procura atualizações do G HUB."));
        K("razercentral", "Razer Central", ProcRole.Hardware, 25, L.T("Central de periféricos Razer."));
        K("icue", "Corsair iCUE", ProcRole.Hardware, 10, L.T("Controla iluminação e ventoinhas Corsair."), L.T("Iluminação e curvas de ventoinha voltam ao padrão."));

        // ---- Launchers de jogos ----
        K("steam", "Steam", ProcRole.Launcher, 15, L.T("Cliente da Steam."), L.T("Jogos da Steam abertos fecham junto."));
        K("steamwebhelper", L.T("Steam (navegador interno)"), ProcRole.Launcher, 25, L.T("Motor web da interface da Steam (loja, biblioteca). Pesado."));
        K("epicgameslauncher", "Epic Games Launcher", ProcRole.Launcher, 20, L.T("Cliente da Epic."));
        K("epicwebhelper", L.T("Epic Games (navegador interno)"), ProcRole.Launcher, 30, L.T("Motor web do Epic Launcher. Pesado."));
        K("eadesktop", "EA app", ProcRole.Launcher, 25, L.T("Cliente da EA."));
        K("eabackgroundservice", L.T("EA (serviço de fundo)"), ProcRole.Launcher, 25, L.T("Serviço da EA app."));
        K("origin", "Origin", ProcRole.Launcher, 25, L.T("Cliente antigo da EA."));
        K("upc", "Ubisoft Connect", ProcRole.Launcher, 25, L.T("Cliente da Ubisoft."));
        K("ubisoftconnect", "Ubisoft Connect", ProcRole.Launcher, 25, L.T("Cliente da Ubisoft."));
        K("uplaywebcore", L.T("Ubisoft (navegador interno)"), ProcRole.Launcher, 30, L.T("Motor web do Ubisoft Connect."));
        K("galaxyclient", "GOG Galaxy", ProcRole.Launcher, 20, L.T("Cliente da GOG."));
        K("battle.net", "Battle.net", ProcRole.Launcher, 15, L.T("Cliente da Blizzard."));
        K("riotclientservices", "Riot Client", ProcRole.Launcher, 20, L.T("Cliente da Riot."));
        K("riotclientux", "Riot Client (interface)", ProcRole.Launcher, 20, L.T("Interface do Riot Client."));
        K("riotclientuxrender", "Riot Client (render)", ProcRole.Launcher, 25, L.T("Renderizador do Riot Client."));
        K("vgtray", L.T("Riot Vanguard (ícone)"), ProcRole.Security, -10, L.T("Ícone do anti-cheat da Riot perto do relógio."), L.T("Só o ícone some. O anti-cheat em si roda como serviço (vgc) e não é afetado."));
        K("easyanticheat", "Easy Anti-Cheat", ProcRole.Security, -25, L.T("Anti-cheat de jogos."), L.T("A partida em andamento é derrubada."));
        K("beservice", "BattlEye", ProcRole.Security, -25, L.T("Anti-cheat de jogos."), L.T("A partida em andamento é derrubada."));

        // ---- Navegadores ----
        foreach (var (key, name) in new[] { ("chrome", "Google Chrome"), ("msedge", "Microsoft Edge"), ("firefox", "Mozilla Firefox"), ("brave", "Brave"), ("opera", "Opera"), ("vivaldi", "Vivaldi") })
            K(key, name, ProcRole.Browser, 0, L.T("Navegador. Cada aba e extensão vira um processo; fechar abas pesadas libera mais que fechar o navegador inteiro."), L.T("Todas as abas fecham. O que não foi salvo (formulários, textos) se perde."));

        // ---- Máquinas virtuais e desenvolvimento ----
        K("vmmem", L.T("Máquina virtual (WSL2/Hyper-V)"), ProcRole.Virtual, 20, L.T("RAM reservada para o WSL2/Docker ou uma máquina virtual."), L.T("A máquina virtual desliga. Prefira 'wsl --shutdown' para devolver a memória com segurança."));
        K("vmmemwsl", "WSL2", ProcRole.Virtual, 20, L.T("RAM reservada para o WSL2."), L.T("As distros Linux abertas desligam. Prefira 'wsl --shutdown'."));
        K("vmware-vmx", L.T("VMware (máquina virtual)"), ProcRole.Virtual, 10, L.T("Uma máquina virtual do VMware em execução."), L.T("A máquina virtual desliga sem salvar."));
        K("com.docker.backend", "Docker Desktop", ProcRole.Virtual, 15, L.T("Motor do Docker Desktop."), L.T("Os containers param."));
        K("adb", "Android Debug Bridge", ProcRole.Dev, 30, L.T("Servidor ADB usado para falar com o celular/emulador."), L.T("Nada. Ele reabre quando você usar o adb."));
        K("code", "Visual Studio Code", ProcRole.Dev, 0, L.T("Editor de código. Cada extensão pode rodar em um processo próprio."));
        K("node", "Node.js", ProcRole.Dev, 0, L.T("Executa JavaScript. Pode ser seu servidor de desenvolvimento, uma ferramenta ou um serviço."));
        return d;
    }
}
