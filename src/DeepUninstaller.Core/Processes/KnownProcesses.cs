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
        ProcRole.Core => "Núcleo do Windows",
        ProcRole.Host => "Hospedeiro de serviços",
        ProcRole.Shell => "Interface do Windows",
        ProcRole.Security => "Segurança",
        ProcRole.Hardware => "Hardware / driver",
        ProcRole.Updater => "Atualizador / relatório de erros",
        ProcRole.Telemetry => "Telemetria",
        ProcRole.Launcher => "Launcher de jogos",
        ProcRole.Background => "App em segundo plano",
        ProcRole.Browser => "Navegador",
        ProcRole.Virtual => "Máquina virtual",
        _ => "Desenvolvimento",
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
        K("system", "Sistema (kernel)", ProcRole.Core, 0, "Kernel e drivers do Windows.");
        K("registry", "Registro do Windows", ProcRole.Core, 0, "Mantém o registro do Windows na memória.");
        K("smss", "Gerenciador de sessões", ProcRole.Core, 0, "Cria as sessões de usuário na inicialização.");
        K("csrss", "Subsistema cliente/servidor", ProcRole.Core, 0, "Gerencia janelas e consoles.");
        K("wininit", "Inicialização do Windows", ProcRole.Core, 0, "Inicia serviços e o controle de segurança.");
        K("winlogon", "Logon do Windows", ProcRole.Core, 0, "Controla login, logoff e bloqueio de tela.");
        K("services", "Controlador de serviços", ProcRole.Core, 0, "Inicia e para todos os serviços do Windows.");
        K("lsass", "Autoridade de segurança local", ProcRole.Core, 0, "Autentica logins e senhas.");
        K("lsm", "Gerenciador de sessões locais", ProcRole.Core, 0, "Controla as sessões de usuário.");
        K("dwm", "Gerenciador de janelas da área de trabalho", ProcRole.Core, 0, "Desenha todas as janelas e efeitos na tela.");
        K("fontdrvhost", "Host de drivers de fonte", ProcRole.Core, 0, "Carrega fontes de forma isolada e segura.");
        K("memory compression", "Compressão de memória", ProcRole.Core, 0, "Comprime dados na RAM para caber mais coisa. Ele AJUDA a memória.");
        K("secure system", "Sistema seguro", ProcRole.Core, 0, "Parte do isolamento de segurança do Windows (VBS).");
        K("svchost", "Hospedeiro de serviços do Windows", ProcRole.Host, 0, "Executa serviços do Windows; cada instância hospeda um ou mais.");

        // ---- Interface do Windows ----
        K("explorer", "Explorador do Windows", ProcRole.Shell, -45, "Barra de tarefas, menu Iniciar, área de trabalho e janelas de pasta.", "A barra de tarefas e as pastas somem até o Explorer reiniciar.");
        K("sihost", "Shell Infrastructure Host", ProcRole.Shell, -35, "Parte da interface: notificações, menu Iniciar e painéis.");
        K("taskhostw", "Host de tarefas do Windows", ProcRole.Shell, -25, "Executa tarefas que rodam junto da sua sessão.");
        K("runtimebroker", "Runtime Broker", ProcRole.Shell, -10, "Controla permissões dos apps da Microsoft Store. Consome pouco.");
        K("shellexperiencehost", "Shell Experience Host", ProcRole.Shell, -15, "Painéis do Windows (calendário, relógio, central de ações).");
        K("startmenuexperiencehost", "Menu Iniciar", ProcRole.Shell, -15, "O menu Iniciar.");
        K("searchhost", "Pesquisa do Windows", ProcRole.Shell, -5, "Caixa de pesquisa e menu Iniciar.");
        K("searchapp", "Pesquisa do Windows", ProcRole.Shell, -5, "Caixa de pesquisa da barra de tarefas.");
        K("textinputhost", "Entrada de texto", ProcRole.Shell, -25, "Teclado de toque, emojis e ditado (Win + .).");
        K("applicationframehost", "Application Frame Host", ProcRole.Shell, -20, "Moldura das janelas de apps modernos (UWP).");
        K("ctfmon", "Método de entrada (CTF)", ProcRole.Shell, -30, "Teclado, idioma e acentuação. Sem ele, digitar em alguns apps para de funcionar.");
        K("dllhost", "Host COM", ProcRole.Shell, -10, "Hospeda componentes COM (miniaturas, visualizadores).");
        K("conhost", "Host de console", ProcRole.Shell, -20, "Janela de terminal/linha de comando. Existe um por terminal aberto.", "O terminal ligado a ele fecha.");
        K("wmiprvse", "Provedor WMI", ProcRole.Shell, -15, "Responde consultas de monitores de sistema e ferramentas de hardware.");
        K("audiodg", "Isolamento de gráficos de áudio", ProcRole.Shell, -30, "Motor de áudio do Windows.", "O som para até o Windows reiniciar o serviço de áudio.");
        K("securityhealthsystray", "Ícone da Segurança do Windows", ProcRole.Security, -10, "Ícone da Segurança do Windows perto do relógio.");
        K("wudfhost", "Drivers em modo usuário", ProcRole.Hardware, -20, "Drivers de sensores, celulares, câmeras e impressoras.");
        K("spoolsv", "Spooler de impressão", ProcRole.Shell, 12, "Gerencia a fila de impressão.", "Imprimir deixa de funcionar. Se você não usa impressora, pode parar.");

        // ---- Segurança ----
        K("msmpeng", "Antivírus do Windows Defender", ProcRole.Security, -45, "Protege o PC em tempo real.", "O PC fica sem proteção em tempo real.");
        K("nissrv", "Proteção de rede do Defender", ProcRole.Security, -40, "Parte do Windows Defender.");
        K("mpdefendercoreservice", "Núcleo do Defender", ProcRole.Security, -40, "Parte do Windows Defender.");
        K("securityhealthservice", "Serviço da Segurança do Windows", ProcRole.Security, -35, "Informa ao Windows o estado da proteção.");
        K("sgrmbroker", "Monitor de integridade do sistema", ProcRole.Security, -30, "Verifica a integridade do sistema.");
        K("smartscreen", "SmartScreen", ProcRole.Security, -20, "Verifica reputação de programas e sites.");

        // ---- Atualizadores, relatórios de erro e telemetria ----
        K("googleupdate", "Atualizador do Google", ProcRole.Updater, 55, "Só procura atualizações de produtos Google.", "Nada. Ele volta sozinho quando precisar.");
        K("googlecrashhandler", "Relatório de erros do Google", ProcRole.Updater, 55, "Envia relatórios de falha do Chrome/Google.");
        K("googlecrashhandler64", "Relatório de erros do Google", ProcRole.Updater, 55, "Envia relatórios de falha do Chrome/Google.");
        K("crashpad_handler", "Relatório de falhas (Crashpad)", ProcRole.Updater, 50, "Só envia relatório se o programa travar.");
        K("microsoftedgeupdate", "Atualizador do Edge", ProcRole.Updater, 55, "Só procura atualizações do Edge/WebView2.");
        K("onedrivestandaloneupdater", "Atualizador do OneDrive", ProcRole.Updater, 55, "Só procura atualizações do OneDrive.");
        K("armsvc", "Atualizador do Adobe Acrobat", ProcRole.Updater, 50, "Só procura atualizações da Adobe.");
        K("adobeupdateservice", "Atualizador da Adobe", ProcRole.Updater, 50, "Só procura atualizações da Adobe.");
        K("jusched", "Atualizador do Java", ProcRole.Updater, 55, "Só procura atualizações do Java.");
        K("steamerrorreporter", "Relatório de erros da Steam", ProcRole.Updater, 55, "Só envia relatório se a Steam travar.");
        K("unitycrashhandler64", "Relatório de falhas (Unity)", ProcRole.Updater, 55, "Só age se um jogo Unity travar.");
        K("werfault", "Relatório de erros do Windows", ProcRole.Updater, 45, "Aparece quando um programa trava.");
        K("wermgr", "Relatório de erros do Windows", ProcRole.Updater, 45, "Envia relatórios de erros à Microsoft.");
        K("compattelrunner", "Telemetria de compatibilidade", ProcRole.Telemetry, 55, "Coleta dados de uso para a Microsoft.", "Nada. É só telemetria.");
        K("devicecensus", "Censo de dispositivo", ProcRole.Telemetry, 55, "Envia dados do hardware para a Microsoft.");
        K("nvtelemetrycontainer", "Telemetria NVIDIA", ProcRole.Telemetry, 45, "Envia dados de uso para a NVIDIA.");
        K("tiworker", "Instalador de atualizações do Windows", ProcRole.Shell, -50, "Instalando atualizações do Windows. Não interrompa.", "Pode corromper uma atualização em andamento.");
        K("trustedinstaller", "Instalador de módulos do Windows", ProcRole.Shell, -50, "Instala e remove componentes do Windows. Não interrompa.");
        K("mousocoreworker", "Orquestrador de atualizações", ProcRole.Shell, -10, "Coordena o Windows Update.");

        // ---- Apps que ficam rodando em segundo plano ----
        K("onedrive", "OneDrive", ProcRole.Background, 25, "Sincroniza seus arquivos com a nuvem.", "A sincronização pausa até você abrir de novo.");
        K("teams", "Microsoft Teams", ProcRole.Background, 30, "Chat e reuniões.", "Você deixa de receber mensagens e chamadas.");
        K("ms-teams", "Microsoft Teams", ProcRole.Background, 30, "Chat e reuniões.", "Você deixa de receber mensagens e chamadas.");
        K("msteams", "Microsoft Teams", ProcRole.Background, 30, "Chat e reuniões.", "Você deixa de receber mensagens e chamadas.");
        K("discord", "Discord", ProcRole.Background, 25, "Chat de voz e texto.", "Você sai da chamada e deixa de receber mensagens.");
        K("spotify", "Spotify", ProcRole.Background, 20, "Player de música.", "A música para.");
        K("slack", "Slack", ProcRole.Background, 15, "Chat de trabalho.", "Você deixa de receber mensagens.");
        K("telegram", "Telegram", ProcRole.Background, 10, "Mensageiro.");
        K("whatsapp", "WhatsApp", ProcRole.Background, 10, "Mensageiro.");
        K("skype", "Skype", ProcRole.Background, 30, "Chamadas e chat.");
        K("skypebridge", "Skype (ponte)", ProcRole.Background, 40, "Componente do Skype em segundo plano.");
        K("widgets", "Widgets do Windows", ProcRole.Background, 45, "Painel de notícias/clima da barra de tarefas.", "O painel de widgets some até ser aberto de novo.");
        K("widgetservice", "Widgets do Windows", ProcRole.Background, 45, "Serviço do painel de widgets.");
        K("phoneexperiencehost", "Vínculo com o celular", ProcRole.Background, 45, "Recurso 'Vincular ao celular'. Inútil se você não usa.");
        K("yourphone", "Vínculo com o celular", ProcRole.Background, 45, "Recurso 'Vincular ao celular'. Inútil se você não usa.");
        K("gamebar", "Xbox Game Bar", ProcRole.Background, 40, "Barra de jogos (Win + G).", "A Game Bar para de abrir até o próximo uso.");
        K("gamebarftserver", "Xbox Game Bar", ProcRole.Background, 40, "Componente da Game Bar.");
        K("gamebarpresencewriter", "Xbox Game Bar", ProcRole.Background, 40, "Componente da Game Bar.");
        K("xboxpcappft", "Aplicativo Xbox", ProcRole.Background, 40, "Componente do app Xbox.");
        K("cortana", "Cortana", ProcRole.Background, 50, "Assistente de voz descontinuado.");
        K("searchindexer", "Indexador de pesquisa", ProcRole.Background, 20, "Lê seus arquivos em segundo plano para acelerar a busca.", "A pesquisa de arquivos fica mais lenta até reindexar.");
        K("msedgewebview2", "Motor web do Edge (WebView2)", ProcRole.Background, 15, "Motor web embutido que apps como Teams, Widgets e Office usam para mostrar páginas.", "O app que usa esse motor perde a parte web da janela.");
        K("officeclicktorun", "Office Click-to-Run", ProcRole.Background, 15, "Atualiza e gerencia o Microsoft Office.");
        K("dropbox", "Dropbox", ProcRole.Background, 20, "Sincroniza arquivos com a nuvem.", "A sincronização pausa.");
        K("googledrivefs", "Google Drive", ProcRole.Background, 20, "Sincroniza arquivos com a nuvem.", "A sincronização pausa.");
        K("ccxprocess", "Adobe Creative Cloud (processo)", ProcRole.Background, 35, "Componente do Creative Cloud em segundo plano.");
        K("creative cloud ui helper", "Adobe Creative Cloud", ProcRole.Background, 35, "Interface em segundo plano do Creative Cloud.");
        K("adobe desktop service", "Adobe Creative Cloud", ProcRole.Background, 35, "Serviço de apoio do Creative Cloud.");
        K("adobecollabsync", "Adobe Collaboration Sync", ProcRole.Background, 40, "Sincroniza comentários do Acrobat.");
        K("adobeipcbroker", "Adobe IPC Broker", ProcRole.Background, 40, "Comunicação entre apps Adobe.");
        K("acrotray", "Acrobat Tray", ProcRole.Background, 45, "Ícone do Acrobat perto do relógio.");
        K("wallpaper32", "Wallpaper Engine", ProcRole.Background, 10, "Papel de parede animado.", "O papel de parede animado para.");
        K("wallpaper64", "Wallpaper Engine", ProcRole.Background, 10, "Papel de parede animado.", "O papel de parede animado para.");

        // ---- Hardware / drivers ----
        K("nvdisplay.container", "NVIDIA Display Container", ProcRole.Hardware, -25, "Serviço do driver da placa de vídeo NVIDIA.");
        K("nvcontainer", "NVIDIA Container", ProcRole.Hardware, 10, "Overlay do GeForce Experience e serviços auxiliares.", "O overlay da NVIDIA deixa de funcionar.");
        K("nvsphelper64", "NVIDIA Share", ProcRole.Hardware, 30, "Gravação e overlay (ShadowPlay).");
        K("igfxem", "Intel Graphics (módulo)", ProcRole.Hardware, 30, "Atalhos e tray da Intel Graphics.");
        K("igfxtray", "Intel Graphics (tray)", ProcRole.Hardware, 30, "Ícone da Intel Graphics.");
        K("rtkauduservice64", "Realtek Audio", ProcRole.Hardware, -10, "Serviço do driver de áudio Realtek.");
        K("ravbg64", "Realtek HD Audio Manager", ProcRole.Hardware, 30, "Gerenciador de áudio Realtek em segundo plano.");
        K("lghub", "Logitech G HUB", ProcRole.Hardware, 20, "Configura mouse/teclado Logitech.", "Perfis, DPI e iluminação voltam ao padrão do hardware.");
        K("lghub_agent", "Logitech G HUB (agente)", ProcRole.Hardware, 20, "Agente do G HUB.", "Perfis, DPI e iluminação voltam ao padrão do hardware.");
        K("lghub_updater", "Logitech G HUB (atualizador)", ProcRole.Updater, 55, "Só procura atualizações do G HUB.");
        K("razercentral", "Razer Central", ProcRole.Hardware, 25, "Central de periféricos Razer.");
        K("icue", "Corsair iCUE", ProcRole.Hardware, 10, "Controla iluminação e ventoinhas Corsair.", "Iluminação e curvas de ventoinha voltam ao padrão.");

        // ---- Launchers de jogos ----
        K("steam", "Steam", ProcRole.Launcher, 15, "Cliente da Steam.", "Jogos da Steam abertos fecham junto.");
        K("steamwebhelper", "Steam (navegador interno)", ProcRole.Launcher, 25, "Motor web da interface da Steam (loja, biblioteca). Pesado.");
        K("epicgameslauncher", "Epic Games Launcher", ProcRole.Launcher, 20, "Cliente da Epic.");
        K("epicwebhelper", "Epic Games (navegador interno)", ProcRole.Launcher, 30, "Motor web do Epic Launcher. Pesado.");
        K("eadesktop", "EA app", ProcRole.Launcher, 25, "Cliente da EA.");
        K("eabackgroundservice", "EA (serviço de fundo)", ProcRole.Launcher, 25, "Serviço da EA app.");
        K("origin", "Origin", ProcRole.Launcher, 25, "Cliente antigo da EA.");
        K("upc", "Ubisoft Connect", ProcRole.Launcher, 25, "Cliente da Ubisoft.");
        K("ubisoftconnect", "Ubisoft Connect", ProcRole.Launcher, 25, "Cliente da Ubisoft.");
        K("uplaywebcore", "Ubisoft (navegador interno)", ProcRole.Launcher, 30, "Motor web do Ubisoft Connect.");
        K("galaxyclient", "GOG Galaxy", ProcRole.Launcher, 20, "Cliente da GOG.");
        K("battle.net", "Battle.net", ProcRole.Launcher, 15, "Cliente da Blizzard.");
        K("riotclientservices", "Riot Client", ProcRole.Launcher, 20, "Cliente da Riot.");
        K("riotclientux", "Riot Client (interface)", ProcRole.Launcher, 20, "Interface do Riot Client.");
        K("riotclientuxrender", "Riot Client (render)", ProcRole.Launcher, 25, "Renderizador do Riot Client.");
        K("vgtray", "Riot Vanguard (ícone)", ProcRole.Security, -10, "Ícone do anti-cheat da Riot perto do relógio.", "Só o ícone some. O anti-cheat em si roda como serviço (vgc) e não é afetado.");
        K("easyanticheat", "Easy Anti-Cheat", ProcRole.Security, -25, "Anti-cheat de jogos.", "A partida em andamento é derrubada.");
        K("beservice", "BattlEye", ProcRole.Security, -25, "Anti-cheat de jogos.", "A partida em andamento é derrubada.");

        // ---- Navegadores ----
        foreach (var (key, name) in new[] { ("chrome", "Google Chrome"), ("msedge", "Microsoft Edge"), ("firefox", "Mozilla Firefox"), ("brave", "Brave"), ("opera", "Opera"), ("vivaldi", "Vivaldi") })
            K(key, name, ProcRole.Browser, 0, "Navegador. Cada aba e extensão vira um processo; fechar abas pesadas libera mais que fechar o navegador inteiro.", "Todas as abas fecham. O que não foi salvo (formulários, textos) se perde.");

        // ---- Máquinas virtuais e desenvolvimento ----
        K("vmmem", "Máquina virtual (WSL2/Hyper-V)", ProcRole.Virtual, 20, "RAM reservada para o WSL2/Docker ou uma máquina virtual.", "A máquina virtual desliga. Prefira 'wsl --shutdown' para devolver a memória com segurança.");
        K("vmmemwsl", "WSL2", ProcRole.Virtual, 20, "RAM reservada para o WSL2.", "As distros Linux abertas desligam. Prefira 'wsl --shutdown'.");
        K("vmware-vmx", "VMware (máquina virtual)", ProcRole.Virtual, 10, "Uma máquina virtual do VMware em execução.", "A máquina virtual desliga sem salvar.");
        K("com.docker.backend", "Docker Desktop", ProcRole.Virtual, 15, "Motor do Docker Desktop.", "Os containers param.");
        K("adb", "Android Debug Bridge", ProcRole.Dev, 30, "Servidor ADB usado para falar com o celular/emulador.", "Nada. Ele reabre quando você usar o adb.");
        K("code", "Visual Studio Code", ProcRole.Dev, 0, "Editor de código. Cada extensão pode rodar em um processo próprio.");
        K("node", "Node.js", ProcRole.Dev, 0, "Executa JavaScript. Pode ser seu servidor de desenvolvimento, uma ferramenta ou um serviço.");
        return d;
    }
}
