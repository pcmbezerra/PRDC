# PRDC Master Context v1.4.0

> Este documento é a fonte oficial de contexto do projeto PRDC para futuras RFCs, conversas e ferramentas de IA.

---

## 1. Status do Projeto

| Campo | Valor |
|---|---|
| **Versão atual** | `PRDC 1.4.0` (preparada para publicação; tag pretendida `v1.4.0`) |
| **Commit base (`HEAD` / tag RC1)** | `3f55d90` (tag `v1.4.0-rc1` em `dbc497e`) + alterações locais consolidadas aguardando commit |
| **Status** | Homologação manual aprovada pelo mantenedor em `02/12/2026`; **pronta para commit, empacotamento definitivo e publicação autorizada** |
| **Feature Freeze** | **ATIVO até publicação autorizada** (`RFC-007` permanece bloqueada até conclusão da release `1.4.0`) |
| **Política de CI/Execução** | **LOCAL FIRST** (`.github/workflows/build.yml` restrito a `workflow_dispatch`) |

---

## 2. Resultado Atual

### 2.1 RFCs concluídas

#### RFC-004: Workspace Multiorigem

**Status:** `CLOSED`

**Entregas:**

- Multi-RDG
- Multi-Guacamole
- Workspace Persistente
- `SessionContext` desacoplado
- `WebView2EnvironmentPool`
- `GuacamolePortalManager`
- `WorkspaceManager`

#### RFC-005: Favoritos Globais

**Status:** `CLOSED`

**Entregas:**

- `FavoriteManager`
- `FavoriteEntry`
- `ServerLocator`
- Favoritos persistentes
- Favoritos órfãos
- Atalho `Ctrl+D`
- Atalho `Ctrl+G`
- Atalho `F2`

#### RFC-006: Busca Global

**Status:** `CLOSED`

**Entregas:**

- `SearchCatalogManager`
- `GlobalSearchEntry`
- `GlobalSearchResult`
- `QuickOpenOverlayForm`
- Atalho `Ctrl+P`
- Busca multitermo
- Ranking inteligente
- Top-K Search

---

## 3. Indicadores de Qualidade

### 3.1 Build e NuGet Audit (`PRDC.sln`, Release x64)

| Indicador | Resultado |
|---|---:|
| Erros de compilação | 0 |
| Warnings de compilação (C#/MSBuild) | 0 |
| NuGet Audit (`dotnet restore --force-evaluate` + `dotnet list package --vulnerable --include-transitive`) | 0 vulnerabilidades (diretas/transitivas) e 0 warnings `NU1900` em `PRDC`, `PRDC.Tests` e `PRDC.Benchmarks` |

### 3.2 Testes Automatizados Versionados (`tests/PRDC.Tests`)

- **Stack de testes:** `MSTest.Sdk 4.5.3` com `Microsoft.Testing.Platform 2.5.3` nativo (`global.json`), execução sequencial (`[assembly: DoNotParallelize]`), isolamento completo em `%TEMP%\PRDC.Tests` (`IsolatedTestEnvironment`).
- **Execução local verificada (duas rodadas consecutivas offline, `--filter "TestCategory!=Environment"`):**

| Indicador | Resultado |
|---|---:|
| Testes obrigatórios descobertos/executados | 108 |
| Testes aprovados (`Run 1` e `Run 2`) | 108 / 108 (0 falhas, 0 ignorados) |
| Cobertura de integração WinForms STA | Workspace, Favoritos, Quick Open, `SessionContext`, descarte e eventos |
| Dataset sintético de busca validado | 20.000 conexões em 4 origens |
| Registro histórico pré-RC1 (não reproduzido no repo) | 488/488 reportados na época da RC1; suíte histórica ausente/não revalidada |

### 3.3 Defeitos de Produção Corrigidos na Quality Baseline (`BUG-01` a `BUG-08`)

| ID | Componente | Causa raiz e correção aplicada |
|---|---|---|
| `BUG-01` | `FavoriteManager.FindExistingFavorite` | Evitada colisão `null == null` em `SourcePath` entre arquivos `.rdg` ainda não salvos em disco. |
| `BUG-02` | `GuacamoleSessionHost.IsAllowedUri` | Validação fail-closed em nível de segmento UTF-8 contra path traversal percent-encoded (incluindo `..;` e múltiplos passes até limite `maxDecodePasses = 3`). |
| `BUG-03` | `GuacamoleSessionHost.IsAllowedUri` | Rejeição explícita de `UserInfo` e `@` vazio na autoridade (candidata e `baseUri`) e tratamento seguro de surrogates UTF-16. |
| `BUG-04` | `MainForm.Dispose` / `CleanupOwnedResources` | Desinscrição idempotente de `ThemeManager.ThemeChanged`, parada/descarte de timers, sessões e origens também quando `Dispose()` ocorre sem `Show()`/`Close()`. |
| `BUG-05` | `QuickOpenOverlayForm.Dispose` | Garantia de desinscrição de `ThemeManager.ThemeChanged` no descarte direto do overlay. |
| `BUG-06` | `MainForm.CloseSession` / `GetCommandSession` | Normalização segura de `_sessionTabs.SelectedIndex` ao encerrar abas de sessão sem handle criado. |
| `BUG-07` | `MainForm.DrawTreeNode` / `EnsureVisible` | Prevenção de `ExternalException (0x80004005)` em GDI+ quando eventos da árvore ocorrem sem handle criado do formulário. |
| `BUG-08` | `MainForm._sessionTabs.SelectedIndexChanged` | Preservação da atualização de `_activeSource` pela aba de sessão selecionada sem sobrescrita por `UpdateSelection()`. |

### 3.4 Benchmarks Reproduzíveis (`tools/PRDC.Benchmarks`, Release x64)

- **Ambiente medido:** Microsoft Windows 11 Pro (Build `26300`, X64), `.NET SDK 10.0.303` / Runtime `.NET 10.0.15`, Intel Core Ultra 7 155H (16 núcleos / 22 threads lógicas), `32.133,3 MB` RAM, dataset sintético determinístico.
- **Comando reproduzível:** `tools\PRDC.Benchmarks\bin\Release\net10.0-windows\PRDC.Benchmarks.exe --json-out artifacts\benchmarks\prdc-benchmarks-latest.json`
- **Distinção metodológica obrigatória:**
  - `ProcessStartup_WarmOsCache` mede criação de um **novo processo OS** (CLR + WinForms + `MainForm` + `Application.Run` até `Shown`) com **cache de arquivo/página do SO aquecido** — **não** representa cache frio de disco pós-reboot do sistema operacional.
  - `WarmStartup_InProcessMainForm` mede criação e exibição repetida de `MainForm` via `Application.Run` no **mesmo processo STA**. Sob execução headless/console, o `Show()`/`Shown` no Windows 11 inclui ~2.025 ms de sincronização de janela do SO/DWM, enquanto o construtor/inicialização do `MainForm` isolado leva ~15,8 ms.
  - Métricas históricas da RC1 (ex.: `118,75 ms` warm startup, `17,27 ms` PopulateTree, `1,63 ms` Quick Open) ficam preservadas apenas como **registro histórico não comparável e não revalidado**.

| Benchmark | Warmup / Amostras | Mínimo | Mediana (P50) | P90 | P95 | Máximo |
|---|---:|---:|---:|---:|---:|---:|
| `ProcessStartup_WarmOsCache` (novo processo, SO aquecido) | 1 / 15 | 431,36 ms | 466,48 ms | 501,46 ms | N/A (`<20`) | 514,04 ms |
| `WarmStartup_InProcessMainForm` (`MainForm` + `Application.Run`) | 3 / 20 | 2027,85 ms | 2049,20 ms | 2059,91 ms | 2061,93 ms | 2063,75 ms |
| `PopulateTree_10kServers` (10.000 servidores / 10.045 `TreeNodes` expandidos) | 2 / 15 | 924,90 ms | 1023,64 ms | 1082,52 ms | N/A (`<20`) | 1173,51 ms |
| `SearchCatalog_Build_20kConnections` (4 origens, 25 favoritos) | 2 / 15 | 43,24 ms | 57,20 ms | 65,17 ms | N/A (`<20`) | 75,12 ms |
| `GlobalSearch_20kConnections` (5 consultas x 30 repetições) | 25 / 150 | 0,35 ms | 0,83 ms | 1,42 ms | 1,95 ms | 6,82 ms |
| `QuickOpen_OverlayOpenAndFilter_20k` (`Show` + filtro `"sql prod"`) | 3 / 25 | 23,03 ms | 30,36 ms | 37,58 ms | 38,10 ms | 56,43 ms |

- **Perfil de Memória (20.000 conexões em 4 origens + `GC.Collect` completo):**
  - Antes da indexação: Heap gerenciado `0,80 MB` | Working Set `144,20 MB` | Private `74,94 MB`.
  - Após indexação e busca: Heap gerenciado `24,62 MB` | Working Set `147,75 MB` | Private `78,45 MB`.
  - Após `Clear()`, `Dispose()` e GC: Heap gerenciado `8,66 MB` | Working Set `143,26 MB` | Private `73,96 MB`.

---

## 4. Arquitetura Atual

### 4.1 IConnectionSource

Abstração principal utilizada para representar as origens de conexões.

**Implementações:**

- `RdgFileSource`
- `GuacamoleInventorySource`

### 4.2 SessionContext e Ownership das Sessões

Objeto de contexto imutável na identidade vinculado a cada `RdpSession` (`session.Context`).

**Estrutura real (`internal sealed class SessionContext`):**

- `SessionId` (`Guid` gerado na instância)
- `SourceId` (`Guid`)
- `SourceDisplayName` (`string`, `internal set`)
- `ServerElement` (`XElement`)
- `Session` (`RdpSession`)

**Ownership real em `1.4.0-RC1` e diretriz futura:**

- Atualmente o `MainForm` detém o ownership operacional e de ciclo de vida visual das sessões via `_sessions` (`Dictionary<XElement, RdpSession>` por igualdade de referência) e `_sessionTabs.TabPages`, sendo `RdpSession` proprietário de `TabPage`, `Thumbnail` e do host (`RdpClientHost` ou `GuacamoleSessionHost`).
- `SessionContext` atua como vínculo oficial de contexto entre sessão e origem (`SourceId`), garantindo isolamento de servidores homônimos, fechamento seletivo por origem (`CloseSessionsForSource`) e sincronização de `ActiveSource` na troca de abas.
- Na futura **RFC-007 (Multi-Window)**, a movimentação de uma sessão entre janelas deverá preservar a instância de `RdpSession` e seu `SessionContext` sem recriar ou duplicar a conexão.

### 4.3 WorkspaceManager

**Responsável por:**

- `workspace.json`
- Persistência do workspace
- Restauração de origens
- Recuperação de falhas
- Versionamento de schema
- Escrita atômica
- Quarentena de arquivos corrompidos

### 4.4 FavoriteManager

**Responsável por:**

- Favoritos globais (`FavoriteEntry` + `ServerLocator`)
- Alias personalizados (`CustomAlias`)
- Ordenação normalizada (`OrderIndex`)
- Resolução de referências primária e heurística com proteção contra colisão de origens não salvas (`BUG-01`)
- Detecção de favoritos órfãos (`FavoriteOrphanStatus`)
- Persistência em `workspace.json` dentro de `extensions["favorites"]` (`ApplyToWorkspace` / `ExtractFromWorkspace`)

### 4.5 SearchCatalogManager

**Responsável por:**

- Catálogo global de conexões particionado por `SourceId`
- Indexação incremental e reconstrução por origem
- Score determinístico e seleção Top-K via Min-Heap (`PriorityQueue`)
- Busca multitermo

### 4.6 WebView2EnvironmentPool

**Responsável por:**

- Isolamento dos portais Guacamole por `PortalId`
- Cookies (`GUAC_AUTH`), cache Chromium, `localStorage`, `sessionStorage` e `IndexedDB`
- Criação sob demanda dos ambientes WebView2 com `--no-proxy-server`
- Caminho real por portal: `%LOCALAPPDATA%\PRDC\WebView2\portals\{portalId:N}\` (fallback legado/sem portal via `WebView2EnvironmentProvider` em `%LOCALAPPDATA%\PRDC\WebView2\`)

### 4.7 GuacamolePortalManager

**Responsável por:**

- Caminho real dos inventários/metadados: `%LOCALAPPDATA%\PRDC\Portals\{portalId:N}\portal.json` e `inventory.json`
- Atualização e remoção individuais por portal (incluindo limpeza de perfil WebView2)
- Escrita atômica transacional dos inventários via `GuacamoleInventoryCache`

---

## 5. Persistência e Dependências

### 5.1 workspace.json

O arquivo `%LOCALAPPDATA%\PRDC\workspace.json` armazena:

- `schemaVersion`, `workspaceId`, `lastModifiedUtc`
- `layout` (`window`, `connectionPane`, `splitterDistance`)
- `sources`
- `state` (`activeSourceId`)
- `extensions` (incluindo `extensions.favorites` gerenciado por `FavoriteManager`)

O arquivo `workspace.json` **não armazena**:

- Senhas, tokens, cookies ou `GUAC_AUTH`
- Credenciais em texto puro
- Sessões ativas ou handles nativos

### 5.2 Dependências NuGet e Ferramental

- **`src/PRDC/PRDC.csproj`:** `Microsoft.Web.WebView2` (`1.0.4314.35`); em runtime utiliza `mstscax.dll` (COM/ActiveX nativo) e Microsoft Edge WebView2 Evergreen Runtime.
- **`tests/PRDC.Tests/PRDC.Tests.csproj`:** `MSTest.Sdk` (`4.5.3`) sobre `Microsoft.Testing.Platform` (`2.5.3`).
- **`tools/PRDC.Benchmarks/PRDC.Benchmarks.csproj`:** sem dependências NuGet externas.

---

## 6. Atalhos Disponíveis

### 6.1 Navegação, Workspace, Sessões e Edição

| Atalho | Função e Contexto Real (`MainForm` / `QuickOpenOverlayForm`) |
|---|---|
| `Ctrl+P` | Abrir Busca Global / Quick Open |
| `Ctrl+D` | Adicionar ou remover favorito |
| `Ctrl+G` | Se favorito selecionado na árvore: ir para origem; caso contrário / menu Editar: adicionar grupo |
| `Ctrl+A` | Adicionar servidor (menu Editar) |
| `F2` | Se favorito selecionado na árvore: renomear apelido; em nó normal: editar item selecionado |
| `Alt+Enter` | Editar item selecionado (menu Editar) |
| `Delete` | Remover grupo, servidor ou favorito selecionado |
| `Ctrl+N` / `Ctrl+O` / `Ctrl+S` / `Ctrl+Shift+S` | Novo, Abrir, Salvar ativo e Salvar todos |
| `Ctrl+Shift+G` / `Ctrl+Shift+U` | Login no Guacamole e Atualizar inventário Guacamole |
| `Ctrl+Shift+R` / `Ctrl+Shift+D` / `Ctrl+W` | Reconectar, Desconectar e Fechar aba da sessão (menu Sessão) |
| `F11` | Alternar modo Tela Cheia |
| `Enter` | Conectar ao item selecionado (no Quick Open ou na árvore com foco) |
| `Ctrl+Enter` | No Quick Open (`Ctrl+P`): localizar conexão na árvore; na janela principal: Conectar (menu Sessão) |
| `Esc` | No Quick Open: fechar overlay; em Tela Cheia: sair da Tela Cheia |
| `Alt+F4` | Sair da aplicação |

---

## 7. Funcionalidades Disponíveis

### 7.1 Workspace

- Multi-RDG
- Multi-Guacamole
- Workspace persistente
- Restauração automática de origens
- Recuperação segura de workspace corrompido
- Escrita atômica

### 7.2 Favoritos

- Favoritos globais
- Alias personalizados
- Favoritos órfãos
- Navegação para a origem
- Conexão direta
- Persistência no workspace

### 7.3 Busca

- Busca multitermo
- Favoritos priorizados
- Indexação incremental
- Ranking por relevância
- Top-K Search
- `Enter` para conectar
- `Ctrl+Enter` para localizar a origem

---

## 8. Roadmap Pós-1.4.0

> [!IMPORTANT]
> Todos os itens abaixo permanecem **bloqueados durante o Feature Freeze da `1.4.0`**. A `RFC-007` somente pode ser iniciada após commit/consolidação desta baseline e conclusão da homologação em Windows x64 real. Os ajustes estruturais `BUG-04` a `BUG-08` entregam a base de descarte, abas e `SessionContext` mais segura para essa evolução futura.

### 8.1 RFC-007: Multi-Window & Tab Management

**Prioridade:** ALTA

**Itens previstos:**

- Arrastar abas.
- Reordenar abas dentro da mesma janela.
- Destacar uma aba para outra janela.
- Mover sessão para outro monitor.
- Retornar aba para a janela principal.
- Preservar `SessionContext`.
- Não recriar ou duplicar a sessão.
- Persistir futuramente a distribuição das janelas.

### 8.2 RFC-008: Persistência Avançada de Layout

**Prioridade:** ALTA

**Itens previstos:**

- Iniciar com painel de conexões minimizado.
- Persistir estado expandido, recolhido ou auto-oculto.
- Auto Hide.
- Botão lateral para expandir e recolher o painel.
- Largura do painel.
- Estado das árvores expandidas.
- Monitor utilizado.
- Posição e dimensão das janelas.
- Persistência de múltiplas janelas.
- Estado de tela cheia.

**Estados sugeridos para o painel de conexões:**

- `Expanded`
- `Collapsed`
- `AutoHide`

### 8.3 RFC-009: Movimentação de Hosts e Subgrupos

**Prioridade:** ALTA

**Itens previstos:**

- Drag-and-drop.
- Mover hosts entre grupos.
- Mover subgrupos entre grupos.
- Menu `Mover para...`.
- Impedir ciclos de hierarquia.
- Preservar favoritos.
- Preservar sessões abertas.
- Atualizar dirty tracking.
- Preservar a ordenação dos nós.

### 8.4 RFC-010: Recentes / Histórico

**Prioridade:** MÉDIA

**Itens previstos:**

- Últimas conexões abertas.
- Últimos servidores acessados.
- Integração com Busca Global.
- Histórico baseado em `SessionContext`.

### 8.5 RFC-011: Tags e Agrupamentos

**Prioridade:** MÉDIA

**Itens previstos:**

- Tags customizadas.
- Filtros rápidos.
- Integração com `Ctrl+P`.
- Agrupamentos independentes da árvore original.

**Exemplos:**

```text
#produção
#oracle
#sqlserver
#critical
```

### 8.6 RFC-012: Credential Vault

**Prioridade:** MÉDIA

**Itens previstos:**

- Windows Credential Manager.
- `CredRead`.
- `CredWrite`.
- `CredDelete`.
- Referências seguras por conexão.
- Suporte futuro a RDP e Guacamole.

**Regras obrigatórias:**

- Nunca armazenar senha em `workspace.json`.
- Nunca armazenar senha em texto puro.
- Nunca armazenar tokens ou cookies diretamente nos arquivos do projeto.
- Armazenar apenas identificadores ou referências de credenciais.
- Utilizar o Windows Credential Manager como backend padrão.

### 8.7 RFC-013: Expandir / Recolher Tudo

**Prioridade:** MÉDIA

**Itens previstos:**

- Expandir tudo.
- Recolher tudo.
- Expandir origem selecionada.
- Recolher origem selecionada.
- Menu de contexto por origem.
- Persistência futura do estado expandido.

### 8.8 RFC-014: Importação de Arquivos .rdp

**Prioridade:** ALTA

**Itens previstos:**

- Importação individual.
- Importação em lote.
- Importação de diretórios.
- Conversão de estrutura de pastas em grupos.
- Mapeamento de propriedades MSTSC para conexões PRDC.
- Integração futura com o Cofre Seguro de Credenciais.

**Campos `.rdp` candidatos ao mapeamento:**

| Campo .rdp | Destino no PRDC |
|---|---|
| `full address:s:` | Host |
| `username:s:` | Nome de usuário |
| `desktopwidth:i:` | Largura da área remota |
| `desktopheight:i:` | Altura da área remota |
| `redirectclipboard:i:` | Redirecionamento de clipboard |
| `redirectprinters:i:` | Redirecionamento de impressoras |
| `audiomode:i:` | Configuração de áudio |
| `administrativesession:i:` | Sessão administrativa |

---

## 9. Itens Removidos do Roadmap

A proposta de transformar o PRDC em uma extensão para Visual Studio Code ou Cursor foi analisada e removida do roadmap principal.

**Decisão:**

- Manter o PRDC como aplicação desktop Windows.
- Preservar WinForms, MSTSC ActiveX e WebView2.
- Não iniciar uma extensão para VS Code ou Cursor no roadmap atual.

---

## 10. Priorização Recomendada

### 10.1 Alta prioridade

| Ordem | RFC | Funcionalidade |
|---:|---|---|
| 1 | RFC-007 | Multi-Window & Tab Management |
| 2 | RFC-009 | Movimentação de Hosts e Subgrupos |
| 3 | RFC-008 | Persistência Avançada de Layout |
| 4 | RFC-014 | Importação de Arquivos .rdp |

### 10.2 Média prioridade

| Ordem | RFC | Funcionalidade |
|---:|---|---|
| 1 | RFC-012 | Credential Vault |
| 2 | RFC-013 | Expandir / Recolher Tudo |
| 3 | RFC-010 | Recentes / Histórico |
| 4 | RFC-011 | Tags e Agrupamentos |

---

## 11. Convenções de Desenvolvimento

### 11.1 Plataforma de desenvolvimento e seleção de modelos

#### Plataforma principal e responsabilidades

O **Google Antigravity IDE** é a plataforma principal de desenvolvimento do PRDC, utilizada para exploração do repositório, implementação, debugging, revisão de código, builds, testes, benchmarks, manutenção da documentação e operações Git expressamente autorizadas.

O chat auxiliar do projeto atua como copiloto técnico e estratégico: planejamento, arquitetura, elaboração e revisão de RFCs, engenharia de prompts, auditoria de evidências, análise de riscos e decisões de governança. A execução no Antigravity deve respeitar o escopo aprovado e os Quality Gates deste documento.

#### Política de seleção dinâmica

Selecionar o modelo mais adequado a cada tarefa dentre os modelos **efetivamente disponíveis no Google Antigravity IDE**, independentemente do provedor. Não fixar versões de modelos como dependências permanentes do projeto.

Considerar, conforme a natureza da tarefa:

- Complexidade técnica e risco arquitetural.
- Capacidade de raciocínio, qualidade de código C# e debugging.
- Análise de múltiplos arquivos, contexto e utilização de ferramentas.
- Velocidade de execução, cotas e créditos disponíveis.
- Necessidade de revisão independente e de evidências verificáveis.
- Disponibilidade efetiva do modelo e do nível de raciocínio na IDE.

Consultar, quando necessário, as referências oficiais:

- [Modelos do Antigravity](https://antigravity.google/docs/models)
- [Changelog do Antigravity](https://antigravity.google/docs/changelog)
- [Planos do Antigravity](https://antigravity.google/docs/plans/)

Não confundir disponibilidade em APIs, outras IDEs ou produtos dos provedores com disponibilidade no Antigravity. Considerar diferenças de plano, região, rollout e políticas corporativas. Confirmar pelo seletor da IDE ou por comando oficial, quando disponível. Informar limitações quando não for possível verificar a disponibilidade na conta utilizada.

Não recomendar modelos descontinuados quando houver alternativas adequadas disponíveis. Atualizar as recomendações conforme a evolução do catálogo, evitando alterações desnecessárias nas regras arquiteturais do PRDC.

#### Referências de seleção — 01/12/2026

As referências abaixo refletem a orientação adotada nas instruções personalizadas do projeto. São recomendações condicionadas à confirmação da disponibilidade dos modelos e respectivos níveis de raciocínio no Antigravity. Não constituem verificação independente do catálogo atual, da conta do usuário, de cotas ou de superioridade em benchmarks específicos do PRDC.

##### Gemini 4 Neon

**Priorizar para:**

- RFCs, arquitetura, planejamento e análise de impacto.
- Implementações estruturais e alterações em múltiplos arquivos ou componentes.
- WinForms, MSTSC ActiveX, COM Interop e WebView2.
- Alterações envolvendo `SessionContext` e `WorkspaceManager`.
- Debugging complexo e gerenciamento avançado de sessões.

**Nível de raciocínio de referência:** High para tarefas complexas; Extra quando decisões críticas, Multi-Window ou problemas difíceis de ciclo de vida justificarem maior profundidade, desde que esses níveis estejam disponíveis.

##### Gemini 4 Carbon

**Priorizar para:**

- Segurança e Credential Vault.
- Concorrência, deadlocks e race conditions.
- Atomicidade e persistência avançada.
- Problemas difíceis de ciclo de vida, debugging e verificação aprofundada.

**Nível de raciocínio de referência:** High quando a criticidade justificar e estiver disponível.

##### Gemini 4 Hydrogen

**Priorizar para:**

- Correções localizadas e manutenção cotidiana.
- Implementações simples, testes unitários e scripts auxiliares.
- Documentação, changelog e README.
- Pequenas melhorias dentro do escopo aprovado.

**Nível de raciocínio de referência:** Medium como padrão; High quando necessário e disponível.

##### Claude Sonnet 5.5 (Thinking)

**Considerar como alternativa para:**

- Implementação de código C# e debugging.
- Correção de bugs e testes.
- Revisão de código e implementações de média complexidade.

##### Claude Opus 5.5 (Thinking)

**Considerar para:**

- Revisão independente de arquitetura e RFCs.
- Auditoria de código crítico e segurança.
- Segunda opinião em decisões de alto risco.
- Debugging e revisão de implementações C# complexas.

#### Matriz de seleção por tarefa

A matriz é orientativa, não um ranking absoluto. Ajustar as escolhas à tarefa, aos resultados observados no PRDC e aos modelos e níveis efetivamente disponíveis.

| Tarefa | Modelo principal de referência | Alternativa de referência |
|---|---|---|
| RFCs, arquitetura e planejamento | Gemini 4 Neon (High) | Claude Opus 5.5 (Thinking) |
| Multi-Window e decisões arquiteturais críticas | Gemini 4 Neon (Extra) | Claude Opus 5.5 (Thinking) |
| Implementação multi-arquivo, WinForms, COM, ActiveX e WebView2 | Gemini 4 Neon (High) | Claude Sonnet 5.5 (Thinking) |
| Segurança, Credential Vault, concorrência e atomicidade | Gemini 4 Carbon (High) | Claude Opus 5.5 (Thinking) |
| Persistência avançada e debugging difícil | Gemini 4 Carbon (High) | Gemini 4 Neon (High ou Extra) |
| Correções localizadas, testes unitários e scripts | Gemini 4 Hydrogen (Medium) | Claude Sonnet 5.5 (Thinking) |
| Documentação, README e changelog | Gemini 4 Hydrogen (Medium) | Claude Sonnet 5.5 (Thinking) |
| Revisão arquitetural e auditoria independente | Claude Opus 5.5 (Thinking) | Gemini 4 Neon ou Carbon (High), conforme o risco |

Quando o modelo ou o nível recomendado não estiver disponível, selecionar alternativa compatível e justificar a escolha. Para revisão independente, preferir um modelo distinto daquele responsável pela implementação, quando viável.

Não utilizar raciocínio máximo indiscriminadamente. Equilibrar qualidade, risco, velocidade e consumo de cotas. Não tratar benchmarks genéricos como prova de superioridade específica em WinForms, COM, ActiveX ou WebView2; validar a adequação no PRDC por meio de evidências.

#### Orchestrator

Quando efetivamente disponível, considerar o Orchestrator para:

- Implementação multi-arquivo de RFCs previamente aprovadas.
- Debugging com múltiplas etapas.
- Execução coordenada de builds, testes e homologação.

**Combinação de referência, condicionada às opções disponíveis:**

- Planejador: Gemini 4 Neon.
- Executor: Gemini 4 Hydrogen.

Outras combinações podem ser utilizadas quando justificadas. Respeitar as opções, níveis de raciocínio e limites do plano. O Orchestrator é um mecanismo de coordenação, não um modelo independente.

Para decisões arquiteturais críticas, preferir análise direta por um modelo de raciocínio avançado e considerar revisão independente. Não confundir orquestração com aprovação automática de alterações, nem permitir que a divisão de tarefas amplie o escopo autorizado.

### 11.2 Padrão obrigatório para prompts

Todo prompt destinado ao ambiente de desenvolvimento deve iniciar com:

```text
====================================================================
MODELO RECOMENDADO
====================================================================

Plataforma preferencial:
Google Antigravity IDE

Modo de execução:
[Direto ou Orchestrator]

Modelo principal:
[Modelo e nível de raciocínio, se aplicável]

Modelo alternativo:
[Modelo e nível de raciocínio, se aplicável]

Justificativa:
[Complexidade, risco, qualidade, velocidade e cotas]

====================================================================
```

Ao recomendar Orchestrator, identificar separadamente planejador e executor, respeitando as combinações disponíveis. Se a disponibilidade não estiver confirmada, explicitar a condição da recomendação e prever uma alternativa de execução direta.

Os prompts devem ser objetivos, autocontidos e prontos para execução no Antigravity. Incluir, conforme o escopo:

1. Papel do agente.
2. Objetivo.
3. Contexto e referências oficiais do projeto.
4. Escopo.
5. Fora de escopo.
6. Restrições técnicas e de segurança.
7. Atividades a executar.
8. Estratégia de testes e validação.
9. Critérios de aceite.
10. Formato do relatório final.
11. Quality Gate.

Diferenciar explicitamente análise, planejamento, implementação, correção, auditoria e homologação. Prompts analíticos não autorizam implementação. Informar permissões e restrições de alteração do repositório e não autorizar operações Git sem aprovação explícita do usuário.

Exigir evidências e distinguir fatos, inferências, hipóteses, testes não executados e limitações do ambiente. Não incluir credenciais, segredos ou dados corporativos sensíveis nos prompts ou relatórios.

### 11.3 Padrão para novas RFCs

Toda nova RFC deve conter:

1. Objetivo.
2. Contexto.
3. Escopo.
4. Fora de escopo.
5. Arquitetura recomendada.
6. Impacto nos componentes existentes.
7. Fluxos operacionais.
8. Riscos.
9. Estratégia de testes.
10. Métricas ou SLAs.
11. Roadmap de implementação.
12. Critérios de aceite.
13. Complexidade (Baixa, Média ou Alta).
14. Modelo recomendado no Antigravity, incluindo nível de raciocínio, alternativa e justificativa quando aplicável.

Para funcionalidades de alto risco arquitetural, considerar uma PoC técnica antes da implementação definitiva. Respeitar o roadmap, o escopo aprovado e as restrições de Feature Freeze. A elaboração ou revisão de uma RFC não autoriza sua implementação.

### 11.4 Regras arquiteturais permanentes

- Considerar a arquitetura existente, os contratos e os impactos antes de propor alterações.
- Priorizar evolução incremental, simplicidade, estabilidade, desempenho e manutenção.
- Preservar compatibilidade com C#, WinForms, .NET 10, MSTSC ActiveX, COM e WebView2.
- Avaliar impactos em `IConnectionSource`, `RdgFileSource`, `GuacamoleInventorySource`, `SessionContext`, `WorkspaceManager`, `FavoriteManager`, `SearchCatalogManager`, `WebView2EnvironmentPool` e `GuacamolePortalManager`.
- Não duplicar `SessionContext`.
- Não recriar sessões ao mover abas ou janelas; preservar identidade, ownership e vínculo com a origem.
- Não armazenar credenciais em texto puro.
- Não armazenar senhas, tokens, cookies ou `GUAC_AUTH` em `workspace.json`.
- Não persistir sessões ativas ou handles nativos no workspace.
- Priorizar Windows Credential Manager para autenticação persistente; persistir apenas referências seguras de credenciais.
- Priorizar escrita atômica em arquivos de configuração.
- Preservar compatibilidade futura do schema.
- Garantir recuperação segura de arquivos corrompidos.
- Manter suporte a bases de até 20.000 conexões.
- Preservar Multi-RDG e Multi-Guacamole.
- Preservar isolamento WebView2 por portal, favoritos globais, busca global, Quick Open, indexação incremental e persistência.
- Considerar múltiplos monitores e diferentes escalas DPI.
- Considerar UI Thread, STA, thread affinity, COM Interop, ciclo de vida dos controles, memória, handles, eventos e descarte de recursos.
- Não adicionar dependências, abstrações ou refatorações desnecessárias.
- Evitar alterações funcionais fora do escopo de cada RFC.
- Não expor segredos ou dados corporativos em prompts, logs ou relatórios; preferir dados sintéticos ou anonimizados.
- Executar testes de regressão antes de commits e releases.
- Manter documentação sincronizada com a arquitetura implementada.

### 11.5 Quality Gates e Políticas Operacionais

#### Política de execução orientada à entrega e LOCAL FIRST

- **Execução orientada à entrega:** Pacotes de trabalho autorizados devem ser executados de ponta a ponta (implementação, testes, correção de defeitos dentro do escopo e revalidação), interrompendo apenas diante de bloqueadores reais, riscos relevantes ou necessidade de ampliação de escopo.
- **Política LOCAL FIRST:** Builds, restauração, suíte completa de regressão (`tests/PRDC.Tests`) e benchmarks (`tools/PRDC.Benchmarks`) são executados **prioritariamente no ambiente local** antes de qualquer validação em nuvem.
- **Uso parcimonioso do GitHub Actions:** O workflow `.github/workflows/build.yml` permanece versionado com `workflow_dispatch` manual e gatilhos automáticos (`push` e `pull_request`) desabilitados para evitar consumo desnecessário de cota.

Avaliar os critérios aplicáveis à natureza, ao risco e ao escopo de cada alteração:

| Dimensão | Critério de validação |
|---|---|
| Build | Build Release (`PRDC.sln`) com 0 erros e 0 warnings de compilação (reportar `NU1900` ambiental offline separadamente sem desabilitar NuGet Audit). |
| Testes | Mínimo de **108 testes offline obrigatórios** (`TestCategory!=Environment`) aprovados com `.trx` válido, 0 falhas e 0 ignorados via MTP nativo. |
| Regressão | Preservação das funcionalidades, contratos e dos defeitos corrigidos (`BUG-01` a `BUG-08`). |
| Performance | Medições reproduzíveis em Release x64 via `tools/PRDC.Benchmarks`, incluindo bases de 10.000/20.000 conexões e perfil de memória. |
| Recursos | Avaliação de memória, handles, eventos, descarte (`MainForm`, `QuickOpenOverlayForm`, `RdpSession`) e limpeza de temporários (`%TEMP%\PRDC.Tests`, `%TEMP%\PRDC.Benchmarks`). |
| Sessões | Preservação da identidade, ownership, vínculo com a origem (`SessionContext`) e ciclo de vida das sessões. |
| Persistência | Integridade, atomicidade, recuperação e compatibilidade do schema. |
| Segurança | Proteção de credenciais e dados sensíveis, isolamento dos portais, validação fail-closed de URIs Guacamole e NuGet Audit online antes da release final. |
| Compatibilidade | Homologação presencial em Windows x64 real (ActiveX `mstscax.dll`, WebView2 Runtime, múltiplos monitores, DPI e empacotamento self-contained). |
| Arquitetura | Respeito ao escopo aprovado e às decisões arquiteturais vigentes. |
| Documentação | Sincronização completa (`docs/`, `README.md`, `CHANGELOG.md`, `PRDC_MASTER_CONTEXT_v1.4.0.md`, `PRDC_HOMOLOGATION_CHECKLIST_v1.4.0.md`). |

Não declarar testes, builds, benchmarks ou homologações aprovados sem execução comprovada. Não considerar o relatório de um agente de IA, isoladamente, como evidência suficiente de aceite.

Registrar os resultados efetivamente verificados, a origem das informações, as inferências, as hipóteses, as pendências e as limitações do ambiente. Quando algum critério obrigatório não puder ser validado, registrar a pendência e não emitir GO definitivo enquanto ela bloquear o aceite.

### 11.6 Governança do desenvolvimento

Para alterações relevantes, adotar o fluxo:

1. Definir objetivo e escopo.
2. Analisar arquitetura, impactos e riscos.
3. Elaborar ou revisar a RFC.
4. Obter aprovação da proposta.
5. Gerar prompt para o Antigravity.
6. Implementar exclusivamente o escopo autorizado.
7. Executar build, testes e validações aplicáveis.
8. Revisar criticamente resultados e evidências.
9. Corrigir e revalidar os problemas identificados.
10. Emitir parecer GO ou NO-GO.
11. Realizar operações Git somente mediante autorização explícita.
12. Atualizar a documentação.

Adequar o fluxo à complexidade da tarefa, evitando burocracia desnecessária em correções simples. Não autorizar commits, pushes, merges, tags ou releases sem aprovação explícita do usuário.

Antes de iniciar uma alteração, verificar versão, estado atual do repositório e Feature Freeze. Respeitar integralmente a governança da release definida na seção 13. Não avançar quando houver bloqueadores críticos na etapa atual.

As decisões devem priorizar simplicidade, evidências, estabilidade, segurança, performance medida, evolução incremental e validação antes da aprovação.

---

## 12. Estado Atual e Pendências de Homologação

| Indicador | Resultado |
|---|---|
| **Versão** | `PRDC 1.4.0` (`PRDC.csproj` atualizado; tag pretendida `v1.4.0`) |
| **Testes automatizados offline** | **108/108 aprovados** em execuções consecutivas (MTP 2.5.3 / TRX válido) |
| **Registro histórico não reproduzido** | 488/488 reportados pré-RC1 (sem suíte/relatório histórico no repositório) |
| **Build** | Release x64 (`PRDC.sln`) |
| **Erros de build** | 0 |
| **Warnings de build** | 0 (`NU1900` resolvido via NuGet Audit online local) |
| **NuGet Audit (diretas e transitivas)** | 0 vulnerabilidades nos 3 projetos (`PRDC`, `PRDC.Tests`, `PRDC.Benchmarks`) |
| **Homologação manual (`02/12/2026`)** | **APROVADA pelo mantenedor** (RDP ActiveX, Guacamole, Workspace, Sessões, Interface/Performance, DPI/Múltiplos Monitores, Liberação de recursos, FD e SC) |
| **Feature Freeze** | **ATIVO até conclusão da publicação autorizada** |
| **Status** | Pronta para commit consolidado, empacotamento definitivo e publicação da tag `v1.4.0` |

### 12.1 Pendências para publicação da versão 1.4.0

1. Commit autorizado na branch `main` com a relação final de arquivos elegíveis (incluindo `docs/project/`).
2. Geração dos pacotes definitivos (`PRDC-v1.4.0-win-x64.zip` e `PRDC-v1.4.0-win-x64-self-contained.zip`) e `SHA256SUMS.txt` a partir do commit final, com validação de execução.
3. Criação/push da tag `v1.4.0` e publicação da GitHub Release com release notes e checksums (após o que o Feature Freeze poderá ser formalmente encerrado para início da `RFC-007`).

---

## 13. Governança da Release

### 13.1 Alterações permitidas durante o Feature Freeze

- Correções de bugs.
- Ajustes de estabilidade.
- Ajustes de documentação.
- Correções identificadas durante a homologação.
- Ajustes de empacotamento.

### 13.2 Alterações bloqueadas durante o Feature Freeze

- Novas funcionalidades.
- Novas RFCs em implementação.
- Refatorações fora do escopo.
- Alterações arquiteturais.
- Mudanças que não sejam necessárias para homologação.

---

## 14. Fonte Oficial de Contexto

Este documento deve ser tratado como a fonte oficial de contexto do projeto PRDC para:

- Novas RFCs.
- Conversas futuras.
- Prompts de implementação.
- Revisões arquiteturais.
- Onboarding técnico.
- Uso no Google Antigravity IDE.
- Uso em GPT.
- Uso em Gemini.
- Uso em Microsoft Copilot.
- Uso em outras ferramentas de desenvolvimento assistido por IA.

### 14.1 Resolução de divergências

Caso exista divergência entre uma conversa anterior e este documento, deve-se:

1. Verificar o código atual do repositório.
2. Verificar a documentação versionada.
3. Considerar o código e a documentação versionada como fontes de verdade.
4. Atualizar este documento caso a arquitetura oficial tenha evoluído.

### 14.2 Utilização no ambiente de desenvolvimento

- O Google Antigravity IDE é a plataforma principal de desenvolvimento do PRDC.
- O chat auxiliar é utilizado para planejamento, arquitetura, RFCs, engenharia de prompts, auditoria e governança, conforme as convenções da seção 11.
- O código atual e a documentação versionada prevalecem sobre informações históricas quando houver divergência comprovada.
- Os modelos de referência e níveis de raciocínio devem ser reavaliados conforme a disponibilidade e a evolução do Antigravity, sem alterar automaticamente a arquitetura, o roadmap ou o estado da release.
- Atualizações de contexto ou de convenções de desenvolvimento não equivalem a aprovação de RFC, homologação, mudança de versão ou encerramento do Feature Freeze.

---