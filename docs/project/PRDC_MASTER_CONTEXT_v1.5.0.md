# PRDC Master Context v1.5.0

> Este documento é a fonte oficial de contexto do projeto PRDC a partir da preparação da versão `1.5.0` (preservando os documentos históricos da `v1.4.0` em `PRDC_MASTER_CONTEXT_v1.4.0.md` e `PRDC_HOMOLOGATION_CHECKLIST_v1.4.0.md`).

---

## 1. Status do Projeto

| Campo | Valor |
|---|---|
| **Versão atual** | `PRDC 1.5.0` (release estável publicada em `03/12/2026` — tag `v1.5.0` em `9fcf5c2`) |
| **Release GitHub** | [v1.5.0](https://github.com/pcmbezerra/PRDC/releases/tag/v1.5.0) |
| **Release anterior** | [v1.4.0](https://github.com/pcmbezerra/PRDC/releases/tag/v1.4.0) (tag em `f1f2582`) |
| **Status** | **Release estável `1.5.0` publicada** |
| **Feature Freeze** | **ENCERRADO** (após publicação confirmada da `v1.5.0` em `03/12/2026`; próximas RFCs elegíveis mediante autorização) |
| **RFC-007** | **CLOSED** (Pacotes 1 e 2 implementados, validados e homologados em `02/12/2026`; Pacote 3 dispensado como etapa independente) |
| **Política de CI/Execução** | **LOCAL FIRST** (`.github/workflows/build.yml` restrito a `workflow_dispatch`) |

---

## 2. Entregas Consolidadas

### 2.1 RFCs concluídas

#### RFC-004: Workspace Multiorigem (`CLOSED` — `v1.4.0`)
- Multi-RDG (`RdgFileSource`), Multi-Guacamole (`GuacamoleInventorySource`), `WorkspaceManager` (`workspace.json`), `SessionContext`, `WebView2EnvironmentPool`, `GuacamolePortalManager` e `GuacamoleInventoryCache`.

#### RFC-005: Favoritos Globais (`CLOSED` — `v1.4.0`)
- `FavoriteManager`, `FavoriteEntry`, `ServerLocator`, favoritos persistentes e órfãos, atalhos `Ctrl+D`, `Ctrl+G`, `F2`.

#### RFC-006: Busca Global / Quick Open (`CLOSED` — `v1.4.0`)
- `SearchCatalogManager`, `GlobalSearchEntry`, `GlobalSearchResult`, `QuickOpenOverlayForm` (`Ctrl+P`), busca multitermo, ranking e seleção Top-K em 20.000 conexões.

#### RFC-007: Multi-Window & Tab Management (`CLOSED` — `v1.5.0`)
- Especificação e registro de encerramento: `docs/project/RFC-007_MULTI_WINDOW_AND_TABS.md`.
- **Fundação e contêiner estável:** `SessionManager` (fonte única de verdade para sessões) e `SessionHostContainer` (contêiner `UserControl` 1:1 desacoplado de `TabPage`s visuais descartáveis).
- **Multi-Window na mesma thread STA:** `ISessionWindowHost`, `WindowManager` (mapeamento exclusivo `1:1` de `SessionId -> janela`, criação/fechamento automático de janelas secundárias vazias e encerramento global coordenado) e `SessionWindowForm`.
- **Transferência transacional e UX unificada:** `SessionTransferCoordinator` (reordenação intra-janela e movimentação cross-window com proteção contra reentrância/estados inseguros e rollback atômico) + `SessionTabStripController` (renderização, botão `×`, menu de contexto e drag-and-drop intra-janela, cross-window e tear-off com cancelamento por `Esc`).
- **Sincronização `WebView2` sem reflexão privada:** `ReparentableWebView2` em `GuacamoleSessionHost` (`OnParentChanged` + `OnLocationChanged`) e rebind limpo de `Move`/`LocationChanged` da janela pai atual com desinscrição em `Dispose()`.
- **Integração preservada:** ativação automática da janela secundária ao acionar sessão já aberta via Árvore, Favoritos ou Quick Open; fechamento individual, por origem e global across windows; `HighDpiMode.SystemAware` mantido.

---

## 3. Indicadores de Qualidade (`1.5.0`)

### 3.1 Build e NuGet Audit (`PRDC.sln`, Release x64)

| Indicador | Resultado |
|---|---:|
| Erros de compilação | 0 |
| Warnings de compilação (C#/MSBuild) | 0 |
| NuGet Audit online (`dotnet restore --force-evaluate` + `dotnet list PRDC.sln package --vulnerable --include-transitive`) | 0 vulnerabilidades conhecidas |

### 3.2 Testes Automatizados Versionados (`tests/PRDC.Tests`)

- **Stack de testes:** `MSTest.Sdk 4.5.3` com `Microsoft.Testing.Platform 2.5.3` nativo (`global.json`), execução sequencial (`[assembly: DoNotParallelize]`), isolamento completo em `%TEMP%\PRDC.Tests` (`IsolatedTestEnvironment`).
- **Distinção de baselines obrigatória:**
  - **Baseline publicada `v1.4.0`:** **108/108 testes aprovados**.
  - **Baseline de desenvolvimento atual (`v1.5.0`):** **129/129 testes obrigatórios aprovados** em duas rodadas consecutivas offline (`--filter "TestCategory!=Environment"`, `0` falhas, `0` ignorados, TRX válido), compostos por:
    - `108` testes preservados da baseline `v1.4.0` (`BUG-01` a `BUG-08`, domínio, persistência, URI security, dataset de `20.000` conexões, WinForms STA);
    - `+ 10` testes do Pacote 1 (`SessionManagerAndContainerTests` + `SessionTabReorderingIntegrationTests`);
    - `+ 11` testes do Pacote 2 (`MultiWindowIntegrationTests`, incluindo stress de `100` transferências cross-window `50` RDP + `50` Guacamole).

### 3.3 PoC Diagnóstica Isolada (`tools/PRDC.MultiWindowPoC`)

- Mantida intencionalmente **fora da `PRDC.sln`** como ferramenta diagnóstica versionada (ver `tools/PRDC.MultiWindowPoC/README.md`).
- Evidência local: `17/17` verificações automatizadas aprovadas (`300` transferências sem falhas) + homologação manual `9/9` aprovada em `02/12/2026`.

### 3.4 Performance Comparativa Controlada (`v1.4.0` isolada vs `RFC-007 / 1.5.0`, Release x64)

Executada no mesmo hardware (`Windows 11 Pro 26300 x64`, `.NET 10.0.15`, Intel Core Ultra 7 155H, `32.133,3 MB` RAM), mesma sessão desktop e mesmo dataset, fora do sandbox:

| Benchmark | Baseline `v1.4.0` isolada (P50) | `RFC-007` Pacote 2 / `1.5.0` (P50) | Delta |
|---|---:|---:|---:|
| `ProcessStartup_WarmOsCache` (15 amostras) | `482,59 ms` | `494,68 ms` | `+2,5%` |
| `WarmStartup_InProcessMainForm` (20 amostras) | `2.043,31 ms` | `2.046,44 ms` | `+0,15%` |
| `PopulateTree_10kServers` (15 amostras) | `1.090,60 ms` | `1.000,69 ms` | **`-8,2%`** |
| `SearchCatalog_Build_20kConnections` (15 amostras) | `57,94 ms` | `58,55 ms` | `+1,0%` |
| `GlobalSearch_20kConnections` (150 amostras) | `0,83 ms` | `1,17 ms` | `+0,34 ms` |
| `QuickOpen_OverlayOpenAndFilter_20k` (25 amostras) | `25,39 ms` | `26,22 ms` | `+3,3%` |
| `MemoryProfile` (20.000 conexões — Managed Heap) | `0,80 -> 24,62 -> 8,66 MB` | `0,80 -> 24,62 -> 8,66 MB` | `0,00 MB` |

### 3.5 Homologações Manuais Aprovadas pelo Mantenedor (`02/12/2026`)

- **PoC Multi-Window (`9/9`):** aprovada em `02/12/2026`.
- **Pacote 1 — Reordenação de abas (`7/7`):** aprovada em `02/12/2026`.
- **Pacote 2 — Multi-Window (`9/9`):** aprovada em `02/12/2026` (Multi-Window RDP, Multi-Window Guacamole, Drag-and-drop, Interação e WebView2, Múltiplos monitores e DPI, Quick Open e Favoritos, Ciclo de vida das janelas, Gerenciamento de sessões e Liberação de recursos).

---

## 4. Arquitetura Atual (`1.5.0`)

| Componente | Responsabilidade |
|---|---|
| `MainForm` | Janela primária (`ISessionWindowHost`), árvore, workspace, menus, atalhos e encerramento global. |
| `SessionManager` | Fonte única de verdade para registro, identidade (`XElement` + `SessionId`), consulta e descarte de sessões. |
| `SessionHostContainer` | Contêiner `UserControl` 1:1 estável dono de `RdpClientHost` ou `GuacamoleSessionHost`, desacoplado de `TabPage`. |
| `WindowManager` | Registro da janela principal e `SessionWindowForm` secundárias (mesma STA), mapeamento exclusivo `1:1` de sessões e fechamento de janelas vazias. |
| `SessionTransferCoordinator` | Reordenação intra-janela e transferências cross-window transacionais com bloqueios de estado, proteção contra reentrância e rollback atômico. |
| `SessionTabStripController` | Desenho `OwnerDrawFixed`, botão `×`, menu de contexto multi-window e drag-and-drop compartilhados. |
| `SessionWindowForm` | Janela secundária leve na mesma thread STA com devolução automática de abas ao fechar. |
| `IConnectionSource` / `RdgFileSource` / `GuacamoleInventorySource` | Abstração de origens RDG e Guacamole. |
| `WorkspaceManager` / `FavoriteManager` / `SearchCatalogManager` | Persistência atômica (`workspace.json`, schema `v1`), favoritos globais (`BUG-01`) e busca Top-K (20k). |
| `WebView2EnvironmentPool` / `GuacamolePortalManager` / `GuacamoleInventoryCache` | Isolamento de perfis WebView2 por `PortalId`, cache transacional de inventário e validação fail-closed (`BUG-02`/`BUG-03`). |

---

## 5. Persistência, Schema e Dependências

- **Schema:** inalterado (`schemaVersion = 1` em `%LOCALAPPDATA%\PRDC\workspace.json`). Sessões ativas, handles nativos, distribuição de janelas, credenciais e `GUAC_AUTH` **não** são persistidos em `workspace.json`.
- **Dependências NuGet (`PRDC.csproj`):** `Microsoft.Web.WebView2` `1.0.4314.35` (sem novas dependências introduzidas na `1.5.0`).

---

## 6. Roadmap Pós-1.5.0

> [!NOTE]
> Com a publicação confirmada da release estável `PRDC 1.5.0` (`v1.5.0` em `9fcf5c2`, em `03/12/2026`), o Feature Freeze foi **encerrado**. O início de qualquer RFC abaixo depende de autorização explícita do mantenedor.

| Prioridade | RFC | Escopo previsto |
|---|---|---|
| Alta | `RFC-008` | Persistência Avançada de Layout (iniciar minimizado, estados `Expanded`/`Collapsed`/`AutoHide`, posição/monitor de múltiplas janelas, estado de tela cheia). |
| Alta | `RFC-009` | Movimentação de Hosts e Subgrupos (drag-and-drop e menu `Mover para...` na árvore preservando favoritos e sessões abertas). |
| Alta | `RFC-014` | Importação de Arquivos `.rdp`. |
| Média | `RFC-012` | Credential Vault (Windows Credential Manager). |
| Média | `RFC-013` | Expandir / Recolher Tudo. |
| Média | `RFC-010` | Recentes / Histórico. |
| Média | `RFC-011` | Tags e Agrupamentos. |

---

## 7. Referências Oficiais e Governança

- **Documentação técnica:** `README.md`, `docs/readme/README_pt-BR.md`, `docs/user-guide.md`, `docs/architecture.md`, `docs/development.md`, `CHANGELOG.md`.
- **RFCs e Checklists:** `docs/project/RFC-007_MULTI_WINDOW_AND_TABS.md`, `docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.5.0.md`, e históricos preservados (`PRDC_MASTER_CONTEXT_v1.4.0.md`, `PRDC_HOMOLOGATION_CHECKLIST_v1.4.0.md`).
- **Políticas permanentes:** LOCAL FIRST (`.github/workflows/build.yml` apenas `workflow_dispatch`), zero credenciais/dados reais no repositório, manutenção do `HighDpiMode.SystemAware` na baseline atual, e operações Git/publicação apenas mediante autorização explícita do mantenedor.
