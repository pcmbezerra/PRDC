# Changelog

All notable changes to PRDC will be documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and releases use semantic versioning.

## [Unreleased]

## [1.6.0] - 2026-12-08

### Added

- **RFC-014 — Importação de Arquivos `.rdp` (`CLOSED`):**
  - **Parser determinístico e isolado (`RdpFileParser`):** leitura sem dependências externas nem invocação de `mstsc.exe`, suporte a UTF-16 LE/BE, UTF-8 e ANSI/Latin1, preservação de IPv6 (`[2001:db8::1]:3389`), rejeição de hosts numéricos ambíguos, detecção de conflitos `full address` vs `server port` e redação imediata de atributos sensíveis/binários (`password*`, `secret*`, `token*`, `cookie*`, `ticket*`, `otp*`, `:b:`).
  - **Mapeamento conservador RDP → RDG (`RdpImportMapper`):** classificação explícita de propriedades (`Compatível`, `Informativa`, `Crítica bloqueante`), com bloqueio por padrão de incompatibilidades de porta (`!= 3389`), transporte, `Restricted Admin`, `RemoteApp` e downgrade de segurança (`AuthenticationLevel` / `EnableCredSspSupport`).
  - **Pré-visualização não mutante e commit transacional (`RdpImportPreviewDialog` + `RdpImportService`):** importação individual, múltipla e recursiva de pastas (convertidas em grupos RDG), processamento assíncrono em `PreparedRdpBatch` com cancelamento cooperativo, criação staged de `<Novo arquivo RDG...>`, detecção de duplicidades e rollback atômico preservando sessões abertas, Favoritos e Quick Open (`Ctrl+P`).
- **RFC-014.1 — Suporte a RD Gateway (`CLOSED`):**
  - Importação e persistência de `<gatewaySettings>` em RDG (sem segredos) e aplicação **fail-closed** via `IMsRdpClientTransportSettings` / `IMsRdpClientTransportSettings2` com confirmação read-back antes de `Connect()` (impedindo fallback silencioso para conexão direta) e isolamento explícito entre sessões diretas e com Gateway.
- **RFC-014.2 — Suporte a RD Connection Broker & Server Redirection (`CLOSED`):**
  - Persistência de `<connectionSettings>` (`loadBalanceInfo` e `useRedirectionServerName`) e aplicação via `IMsRdpClientAdvancedSettings.LoadBalanceInfo` + `IMsRdpPreferredRedirectionInfo.UseRedirectionServerName` com read-back obrigatório.
- **Documentação, Governança e Suíte de Regressão `1.6.0`:**
  - Baseline automatizada ampliada para **157/157 testes obrigatórios** (`129` preservados da `v1.5.0` + `28` novos testes unitários, de integração STA, ActiveX COM e isolamento multi-janela).
  - Novo contexto oficial [`docs/project/PRDC_MASTER_CONTEXT_v1.6.0.md`](docs/project/PRDC_MASTER_CONTEXT_v1.6.0.md) e checklist [`docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.6.0.md`](docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.6.0.md) com homologações manuais aprovadas em `08/12/2026`.

### Fixed

- **BUG-09 (`RdpClientHost` / `LoadBalanceInfo` BSTR binário):** Substituição da conversão padrão gerenciada por alocação binária exata via `SysAllocStringByteLen` + `IDispatch` nativo (`VariantClear` + `SysFreeString`), eliminando padding indevido em tokens UTF-8 de comprimento ímpar e resolvendo o erro estendido `1040` (`0x410`) em Connection Brokers corporativos.
- **BUG-10 (`RdpImportPreviewDialog`):** Correção do layout do rodapé com `TableLayoutPanel` e `FlowLayoutPanel` para manter os botões `Importar` e `Cancelar` visíveis, habilitados e acessíveis em todas as escalas de DPI e temas.
- **BUG-11 (`RdpClientHost.RdpInputWindowInterceptor` + `MainForm`):** Interceptação nativa escopada (`NativeWindow`) sobre `IHWindowClass` da `mstscax.dll` (que opera em thread dedicada fora do message loop STA) para capturar exclusivamente `Ctrl+Shift+R` e `Ctrl+Shift+D` com foco dentro da sessão RDP conectada — em janela principal, tela cheia (`F11`) e janelas secundárias — sem hooks globais de teclado, sem polling e preservando integralmente as demais teclas na sessão remota.

## [1.5.0] - 2026-12-03

### Added

- **RFC-007 — Multi-Window & Tab Management (`CLOSED`):**
  - **Fundação arquitetural (`SessionManager` + `SessionHostContainer`):** Ownership lógico centralizado e contêiner `UserControl` 1:1 estável por sessão (`RdpClientHost` / `GuacamoleSessionHost`), desacoplando o ciclo de vida da sessão das `TabPage`s visuais descartáveis.
  - **Gerenciamento de múltiplas janelas (`WindowManager` + `SessionWindowForm`):** Janela principal (`MainForm`) e janelas secundárias leves executadas na mesma thread STA de UI, mantendo associação exclusiva `1:1` (`SessionId -> ISessionWindowHost`), fechamento automático de secundárias vazias e devolução segura de sessões à janela principal ao fechar uma janela secundária (com cancelamento caso alguma transferência falhe).
  - **Transferência transacional e UX compartilhada (`SessionTransferCoordinator` + `SessionTabStripController`):** Reordenação intra-janela e movimentação cross-window/tear-off por drag-and-drop e menu de contexto (`Destacar para nova janela`, `Mover para janela`, `Retornar para janela principal`), bloqueio preventivo para estados inseguros (`IsClosing`, `IsLogOffPending`, `Connecting` cross-window) e reentrância, rollback atômico preservando o host vivo e ativação automática da janela hospedeira via Árvore, Favoritos e Quick Open (`Ctrl+P`).
  - **Sincronização `WebView2` sem reflexão privada (`ReparentableWebView2`):** Rebind limpo dos eventos `Move`/`LocationChanged` da janela pai atual após reparenting, com desinscrição garantida em `Dispose()`.
- **Diagnóstico e Regressão (`tests/PRDC.Tests` + `tools/PRDC.MultiWindowPoC`):**
  - Suíte automatizada offline ampliada para **129 testes obrigatórios** (preservando os **108 testes** da baseline publicada `v1.4.0` + **21 novos testes** de unidade, integração STA, rollback, ciclo de vida e stress de 100 transferências cross-window), mantendo validação de 20.000 conexões e filtro `TestCategory!=Environment`.
  - Ferramenta diagnóstica isolada em [`tools/PRDC.MultiWindowPoC/`](tools/PRDC.MultiWindowPoC/README.md) (fora da `PRDC.sln`, executada sem falhas em `17/17` checks e `300` transferências automatizadas).
- **Documentação e Governança `1.5.0`:**
  - Especificação consolidada [`docs/project/RFC-007_MULTI_WINDOW_AND_TABS.md`](docs/project/RFC-007_MULTI_WINDOW_AND_TABS.md), novo contexto oficial [`docs/project/PRDC_MASTER_CONTEXT_v1.5.0.md`](docs/project/PRDC_MASTER_CONTEXT_v1.5.0.md) e checklist [`docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.5.0.md`](docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.5.0.md) registrando homologações manuais da PoC (`9/9`), Pacote 1 (`7/7`) e Pacote 2 (`9/9`) aprovadas pelo mantenedor em `02/12/2026`.

### Changed

- Atualização dos metadados do produto em `PRDC.csproj` para `1.5.0`, atualização do mínimo obrigatório do Quality Gate em `.github/workflows/build.yml` de `108` para `129` testes, e validação controlada de performance comparando `v1.4.0` isolada vs `1.5.0` sem regressão (`PopulateTree` `1.090,60 ms` -> `1.000,69 ms`).
- Preservação integral de Multi-RDG, Multi-Guacamole, Workspace persistente, Favoritos Globais, Busca Global / Quick Open, isolamento WebView2 por `PortalId`, hardening de URIs Guacamole e correções `BUG-01` a `BUG-08`.

## [1.4.0] - 2026-12-02

### Added

- **RFC-004 — Workspace Multiorigem & Persistente:**
  - Contrato `IConnectionSource` para gestão desacoplada de origens documentais.
  - Suporte concorrente a múltiplos arquivos `.rdg` (`RdgFileSource`), com salvamento individual (`Ctrl+S`), salvamento global (`Ctrl+Shift+S`) e fechamento isolado de origens.
  - Suporte a múltiplos portais Apache Guacamole (`GuacamoleInventorySource`) com diretórios de cache isolados (`%LOCALAPPDATA%\PRDC\Portals\{portalId:N}\`).
  - Persistência atômica de workspace em `%LOCALAPPDATA%\PRDC\workspace.json` preservando origens abertas, layout, limites de janela e estado de expansão da árvore, com quarentena automática de arquivos corrompidos (`workspace.json.corrupt.*`) e fallback somente-leitura para esquemas futuros.
  - Vínculo de contexto de sessão (`SessionContext`: `SessionId`, `SourceId`, `SourceDisplayName`, `ServerElement`, `Session`) e pool compartilhado de ambientes WebView2 (`WebView2EnvironmentPool`) isolado por portal em `%LOCALAPPDATA%\PRDC\WebView2\portals\{portalId:N}\`.
- **RFC-005 — Favoritos Globais:**
  - Nó raiz unificado `★ Favoritos` no topo da árvore de conexões, persistido em `workspace.json` (`extensions.favorites`).
  - Resolução resiliente em dois níveis (`ServerLocator`), apelidos personalizados (`F2` / `FavoriteAliasDialog`), detecção de favoritos órfãos (`FavoriteOrphanStatus`) e atalhos `Ctrl+D`, `Ctrl+G`, `F2`.
- **RFC-006 — Busca Global / Quick Open (`Ctrl+P`):**
  - Indexador em memória particionado por origem (`SearchCatalogManager`) com seleção Top-K via Min-Heap, busca multitermo, bônus de relevância para favoritos e overlay flutuante não-modal (`QuickOpenOverlayForm`) com suporte aos temas Claro e Escuro.
- **Quality Baseline — Suíte Automatizada (`tests/PRDC.Tests`):**
  - Fundação de testes versionada em `.NET 10` (`MSTest.Sdk 4.5.3` + `Microsoft.Testing.Platform 2.5.3`) com isolamento completo em `%TEMP%\PRDC.Tests` (`IsolatedTestEnvironment`) e geração de relatórios `.trx`.
  - Suíte determinística offline com **108 testes obrigatórios** (unitários de domínio/persistência, segurança URI, dataset de 20.000 conexões e integração STA WinForms de `MainForm`, Workspace, Favoritos, Quick Open, `SessionContext` e descarte).
- **Quality Baseline — Benchmarks Reproduzíveis (`tools/PRDC.Benchmarks`):**
  - Harness reproduzível em Release x64 sem dependências externas, medindo startup de processo (cache de SO aquecido), startup in-process de `MainForm`, `PopulateTree` (10.000 nós de servidor), indexação/busca global (20.000 conexões), `QuickOpenOverlayForm` e perfil de memória.
- **Governança de CI/CD (LOCAL FIRST) e Homologação:**
  - Quality Gate automatizado em `.github/workflows/build.yml` validando compilação Release, mínimo esperado de testes (`108`), ausência de skips/falhas via `.trx` e upload de evidências, operando sob demanda via `workflow_dispatch`.
  - Checklist estruturado de homologação para Windows x64 real em [`docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.4.0.md`](docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.4.0.md), com homologação manual aprovada pelo mantenedor em **02/12/2026**.

### Changed

- Evolução da arquitetura de documento único para Workspace Multiorigem (`IConnectionSource`) e suporte a empacotamento framework-dependent e self-contained single-file em Windows x64.

### Fixed

- **BUG-01 (`FavoriteManager.FindExistingFavorite`):** Proteção contra colisão indevida de favoritos entre documentos `.rdg` não salvos em disco (`FilePath == null`).
- **BUG-02 e BUG-03 (`GuacamoleSessionHost.IsAllowedUri`):** Validação fail-closed em nível de segmento UTF-8 contra path traversal percent-encoded (incluindo matrizes `..;` e múltiplos passes de decodificação), rejeição de `UserInfo` e `@` vazio na autoridade (candidata e base) e tratamento seguro de surrogates UTF-16.
- **BUG-04 (`MainForm.Dispose` / `CleanupOwnedResources`):** Garantia idempotente de desinscrição em `ThemeManager.ThemeChanged`, parada/descarte de timers, fechamento de sessões e limpeza de origens mesmo quando `Dispose()` é chamado diretamente sem `Show()`/`Close()`.
- **BUG-05 (`QuickOpenOverlayForm.Dispose`):** Garantia de desinscrição de `ThemeManager.ThemeChanged` no descarte direto do overlay.
- **BUG-06 (`MainForm.CloseSession` / `GetCommandSession`):** Normalização segura de `_sessionTabs.SelectedIndex` ao encerrar sessões quando o controle de abas ainda não possui handle nativo.
- **BUG-07 (`MainForm.DrawTreeNode` / `EnsureVisible`):** Prevenção de exceção GDI+ (`ExternalException 0x80004005`) quando eventos da árvore ocorrem sem handle criado do formulário.
- **BUG-08 (`MainForm._sessionTabs.SelectedIndexChanged`):** Preservação da atualização de `_activeSource` pela aba de sessão selecionada sem sobrescrita por `UpdateSelection()`.

## [1.4.0-RC1] - 2026-11-06

### Added

- **RFC-004 — Workspace Multiorigem & Persistente:**
  - Contrato de abstração `IConnectionSource` para gestão desacoplada de origens documentais.
  - Suporte concorrente a múltiplos arquivos `.rdg` (`RdgFileSource`), com salvamento individual (`Ctrl+S`), salvamento global (`Ctrl+Shift+S`) e fechamento isolado de origens.
  - Suporte a múltiplos portais Apache Guacamole (`GuacamoleInventorySource`) com diretórios de cache locais isolados (`%LOCALAPPDATA%\PRDC\Portals\{portalId:N}\`).
  - Persistência atômica de workspace em `%LOCALAPPDATA%\PRDC\workspace.json` preservando origens abertas, layout, limites de janela e estado de expansão da árvore.
  - Pipeline de recuperação tolerante a falhas com quarentena automática de workspaces corrompidos (`workspace.json.corrupt.*`) e fallback seguro para modo somente-leitura em esquemas futuros.
  - Vínculo de contexto de execução por sessão (`SessionContext`) associando `SessionId`, `SourceId`, `SourceDisplayName`, `ServerElement` e `RdpSession`.
  - Gerenciador compartilhado de instâncias WebView2 (`WebView2EnvironmentPool`) com isolamento por portal em `%LOCALAPPDATA%\PRDC\WebView2\portals\{portalId:N}\` e reuso eficiente de processos do Microsoft Edge.

- **RFC-005 — Favoritos Globais:**
  - Camada de acesso rápido unificada através do nó raiz `★ Favoritos` no topo da árvore de conexões, persistida em `workspace.json` (`extensions.favorites`).
  - Mecanismo de resolução resiliente em dois níveis (`ServerLocator`): primário (por `NodePath` ou `ConnectionIdentifier`) e secundário/heurístico (por correspondência de `HostName` e `DisplayName`).
  - Suporte a apelidos personalizados (`CustomAlias`) preservados de forma independente do nome do servidor de origem (`F2` / `FavoriteAliasDialog`).
  - Tratamento visual e funcional de conexões órfãs (`FavoriteOrphanStatus`), detectando automaticamente origens ausentes ou servidores excluídos sem quebrar a árvore.
  - Atalhos de teclado dedicados: `Ctrl+D` (alternar favorito), `F2` (renomear favorito ou editar nó), `Ctrl+G` (navegar até o nó de origem quando selecionado um favorito).

- **RFC-006 — Busca Global / Quick Open (`Ctrl+P`):**
  - Motor de busca em memória (`SearchCatalogManager`) indexando e consultando bases de 20.000 conexões em poucos milissegundos.
  - Algoritmo de ranqueamento determinístico ponderado por correspondência de prefixo, termos múltiplos (ex.: `sql prod`), correspondência em grupo/caminho, com bônus de relevância para servidores favoritados.
  - Interface visual flutuante sem bordas (`QuickOpenOverlayForm`) acionada globalmente por `Ctrl+P`.
  - Navegação fluida por teclado (`Setas`, `Enter` para conexão imediata, `Ctrl+Enter` no overlay para foco e seleção na árvore, `Esc` para fechar).
  - Suporte total aos temas Claro e Escuro da aplicação.

### Changed

- Migração da arquitetura de documento único para Workspace Multiorigem.
- Atualização da versão do produto para `1.4.0-rc1` com suporte a compilação self-contained single-file.

### Fixed

- **Reentrância de Redimensionamento de Abas (`UpdateSessionTabSizes`):** Correção de ciclo recursivo no redimensionamento de `_sessionTabs` com adição de trava reentrante (`_updatingSessionTabSizes`) e medição via `TextRenderer.MeasureText`.
- **Compatibilidade ActiveX RDP (mstscax.dll):** Estabilização do fallback em cascata dinâmico de versões de cliente RDP COM em ambientes legados e virtualizados.

### Performance (Registro Histórico Pré-Baseline — Não Revalidado)

> [!NOTE]
> As métricas e contagens listadas abaixo na época da `1.4.0-RC1` pertencem ao registro histórico anterior à criação da suíte versionada (`tests/PRDC.Tests`) e do harness reproduzível (`tools/PRDC.Benchmarks`), não tendo sido reproduzidas com os projetos originais de teste/benchmark daquela fase. Os números atuais reproduzíveis constam em `docs/project/PRDC_MASTER_CONTEXT_v1.4.0.md`.

- **Warm Startup (histórico):** 118.75 ms.
- **Cold Startup (histórico):** 120.76 ms.
- **PopulateTree (10k nós, histórico):** 17.27 ms (reportado na RC1; medição atual reproduzível com todos os 10.000 nós expandidos: ~961 ms mediana).
- **Busca Global em 20k nós (histórico):** 2.12 ms (medição atual reproduzível: 0.92 ms mediana, P95 2.27 ms).
- **Abertura do Quick Open (histórico):** 1.63 ms (medição atual reproduzível incluindo filtro em 20k conexões: 28.83 ms mediana).
- **Total de Testes Históricos Reportados (não reproduzido no repositório):** 488/488.

## [1.2.2] - 2026-11-01

### Changed

- **Simplificação da Barra de Ações (UI Cleanup):** Remoção completa da barra horizontal de ferramentas de ações (`ToolStrip`: Novo, Abrir, Salvar, Grupo, Servidor, Editar, Remover, Conectar, Desconectar), centralizando toda a navegação e operações no `MenuStrip` principal para maior área útil de visualização de conexões e sessões.

### Added

- **Modo Tela Cheia (F11 / Esc):** Implementação de visualização imersiva em tela cheia acessível via menu `Exibir > Tela cheia` ou atalho `F11`. No modo ativo, `MenuStrip` e `StatusStrip` são ocultados e a janela expande para os limites do monitor sem bordas. Retorno transparente suportado via `ESC`, `F11` ou menu.
- **Gerenciamento e Persistência de Tema:** Adicionado menu `Exibir > Tema` com opções `Claro`, `Escuro` e `Usar tema do Windows` (com sincronização em tempo real via eventos `WM_SETTINGCHANGE` e chave `AppsUseLightTheme`). A escolha é salva em `%LOCALAPPDATA%\PRDC\settings.json`.
- **Tema Visual Abrangente em Controles e Diálogos:** Suporte a temas claro/escuro com integração ao DWM Immersive Dark Mode do Windows, estilização customizada de `MenuStrip`, `StatusStrip`, `TreeView`, `TabControl` (`_workspaceTabs` e `_sessionTabs` via owner-draw) e todos os diálogos do PRDC (`AboutDialog`, `NodeDialog`, `GuacamoleLoginDialog`).
- **Preservação de Subsistemas Nativos:** Isolamento estrito de componentes de renderização nativa de sessões, garantindo funcionamento inalterado do Apache Guacamole (WebView2) e do cliente RDP ActiveX (`mstscax.dll`).

## [1.2.1] - 2026-11-01

### Fixed

- **Resolução Dinâmica do Cliente ActiveX RDP (mstscax.dll):** Correção crítica de incompatibilidade em Windows 10, Windows Server 2016/2019/2022 e Windows 11 LTSC que causava a exceção COM `0x80040111 (CLASS_E_CLASSNOTAVAILABLE)` ao tentar abrir sessões RDP nativas.
- **Mecanismo de Fallback em Cascata:** Implementada detecção automática e seleção dinâmica da versão mais recente suportada pelo sistema operacional local (MsRdpClient11 -> MsRdpClient10 -> MsRdpClient9 -> MsRdpClient8 -> MsRdpClient7 -> MsRdpClient6).
- **Retrocompatibilidade de Configurações Avançadas:** Mapeamento progressivo de propriedades de teclado e tela (`SecuredSettings2`/`SecuredSettings`, `AdvancedSettings9` até `AdvancedSettings6`) garantindo integridade de parâmetros em clientes legados.
- **Tratamento Defensivo contra Erros de Registro COM:** Captura graciosa de `0x80040111 (CLASS_E_CLASSNOTAVAILABLE)` e `0x80040154 (CLASS_NOT_REGISTERED)` com orientações amigáveis ao usuário, impedindo o encerramento inesperado do PRDC e mantendo ativas as sessões Apache Guacamole e ferramentas de workspace.

## [1.2.0] - 2026-10-30

### Added

- Integração com Apache Guacamole via cache local canônico (`%LOCALAPPDATA%\PRDC\Guacamole\inventory.json`) para persistência offline de inventário.
- Carregamento automático e transparente do inventário Guacamole na inicialização do PRDC sem requisições HTTP e sem modais bloqueantes.
- Comando `Arquivo > Atualizar lista do Guacamole` (`Ctrl+Shift+U`) com URL base pré-preenchida e revalidação atômica de credenciais.
- Comando `Arquivo > Remover inventário do Guacamole...` para expurgo seguro do cache local sem afetar perfis ou dados de navegação do WebView2.
- Pipeline de gravação atômica transacional de 16 etapas com gravação direta em hardware (`WriteThrough`), revalidação prévia de integridade e substituição segura via `File.Replace` com cópia de segurança (`.bak`).
- Mecanismo de quarentena automática para diagnóstico: isolamento de arquivos corrompidos (`inventory.corrupt-*`) e esquemas incompatíveis (`inventory.unsupported-v*`) sem travar a aplicação.
- Limites de segurança estruturais defensivos (tamanho máximo de 50 MB, profundidade máxima de 64 níveis, até 100.000 grupos e 100.000 conexões com travessia iterativa imune a `StackOverflowException`).

### Changed

- Novo fluxo de persistência baseado em cache local canônico desacoplado do modelo de documento RDG.
- Comando `Salvar` (`Ctrl+S`) e `Salvar como...` atuam exclusivamente como exportadores para arquivos `.rdg` tradicionais, sem jamais sobrescrever o arquivo de cache JSON.
- Abertura de novos arquivos ou documentos RDG preserva o arquivo de cache local intacto no disco para futuras inicializações.

### Fixed

- Correção definitiva do controle de alterações não salvas (`IsDirty`): inventários Guacamole carregados do cache ou recém-importados abrem limpos (`HasUnsavedChanges = false`), sem asterisco no título e sem prompts indevidos de salvamento ao fechar.
- Marcação de alterações (`*`) restrita a mutações manuais deliberadas pelo usuário na árvore, desconsiderando expansão de nós, seleção, redimensionamento ou conexões.
- Tratamento resiliente de falhas de gravação e inicialização com mensagens específicas mapeadas por tipo de erro (`NotFound`, `Corrupt`, `UnsupportedSchema`, `ValidationFailed`, `AccessDenied`, `IoFailure`).

## [1.1.0] - 2026-10-30

### Added

- Apache Guacamole authentication and inventory import (`File > Login to Guacamole...` / `Arquivo > Login no Guacamole...` / `Ctrl+Shift+G`) that authenticates against a Guacamole portal across all available data sources, extracts RDP connection hierarchies, resolves hostnames from connection display names, and generates a native RDG document in memory.
- Embedded Apache Guacamole web session host (`GuacamoleSessionHost`) powered by Microsoft Edge WebView2 (`Microsoft.Web.WebView2` `1.0.4314.35`) with direct WebView2 connectivity support for internal Guacamole portals (`--no-proxy-server`) and a shared profile under `%LOCALAPPDATA%\PRDC\WebView2\`, opening imported Guacamole connections inside PRDC session tabs via `guacd` while preserving `RdpClientHost` (`mstscax.dll`) for traditional `.rdg` servers.
- Dynamic remote session resizing for Apache Guacamole WebView2 tabs with a 250 ms debounce timer, dispatching DOM resize events to the frontend's native `guacResize` sensor objects so that `guacd` resizes the remote desktop without page reloads, reconnections, CSS injection, zoom manipulation, or tunnel interruption.
- Secure WebView2 sandbox configuration with browser accelerator keys, DevTools, autofill, and password saving disabled, and camera, microphone, geolocation, and notification permissions denied by default. Clipboard permissions remain governed by the default WebView2 policy; PRDC does not automatically grant clipboard-read access.
- Multi-tab support for concurrent Apache Guacamole sessions with color-coded status tracking (yellow while connecting/waiting for tunnel, green for active session, blue for inactive connected background sessions).
- Standard framework-dependent distribution package for Windows x64 requiring the .NET 10 Desktop Runtime, alongside an experimental self-contained package pending validation on a Windows installation without the .NET 10 Desktop Runtime.

## [1.0.2] - 2026-10-29

### Added

- Color-coded status indicator circles in the server tree and session tabs (red when disconnected, yellow while authenticating, green when authenticated and active, blue when authenticated in a background tab).
- Automatic width adjustment of the connection list pane based on visible tree nodes.
- Dynamic session tab width expansion to display full server names, truncating with an ellipsis only when space is constrained across many open tabs.

### Fixed

- Eliminated continuous session tab flickering caused by redundant `PollState` notifications, background `PrintWindow` thumbnail captures while the sessions view is active, and unnecessary `TabPage`/`TreeNode` text reassignments.

## [1.0.0] - 2026-10-19

### Added

- Open, create, edit, and save RDG files.
- Group and server management.
- Embedded RDP connection and disconnection through the Windows ActiveX control.
- Connection and login state displayed per server in the tree.
- Automatically refreshed thumbnail of the active remote session.
- Remote desktop resolution automatically resized with the application window.
- Multiple simultaneous RDP sessions in independent tabs.
- Session commands for reconnect, disconnect, non-blocking Windows logoff, and closing individual tabs from a visible `×` button.
- Visible, hidden, and auto-hide modes for the RDG connection list.
- Automatic Windows light and dark theme integration.
- Application icon and open-source repository documentation.

### Fixed

- ActiveX cleanup no longer raises a JIT exception when its COM wrapper was already released.

[Unreleased]: https://github.com/pcmbezerra/PRDC/compare/v1.4.0...HEAD
[1.5.0]: https://github.com/pcmbezerra/PRDC/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/pcmbezerra/PRDC/compare/v1.4.0-rc1...v1.4.0
[1.4.0-RC1]: https://github.com/pcmbezerra/PRDC/compare/v1.2.2...v1.4.0-rc1
[1.2.2]: https://github.com/pcmbezerra/PRDC/compare/v1.2.0...v1.2.2
[1.2.0]: https://github.com/pcmbezerra/PRDC/compare/v1.0.2...v1.2.0
[1.0.2]: https://github.com/pcmbezerra/PRDC/compare/3540546...v1.0.2
[1.0.0]: https://github.com/pcmbezerra/PRDC/commits/3540546
