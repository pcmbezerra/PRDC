# RFC-007 — Multi-Window & Tab Management (Especificação e Registro de Encerramento)

| Campo | Valor |
|---|---|
| **RFC** | `RFC-007` |
| **Baseline inicial** | `PRDC 1.4.0` (`v1.4.0` em `f1f2582`, `main` em `a804979`) |
| **Versão alvo consolidada** | `PRDC 1.5.0` (preparada em Feature Freeze) |
| **Status** | **CLOSED** (Pacotes 1 e 2 implementados, validados e homologados; Pacote 3 dispensado como etapa independente) |
| **PoC diagnóstica isolada** | `tools/PRDC.MultiWindowPoC/` (fora da `PRDC.sln`; ver `tools/PRDC.MultiWindowPoC/README.md`) |
| **Validação da PoC** | `17/17` verificações automatizadas (`300` transferências) + homologação manual `9/9` aprovada pelo mantenedor em `02/12/2026` |
| **Homologação manual Pacote 1** | `7/7` aprovada pelo mantenedor em `02/12/2026` |
| **Homologação manual Pacote 2** | `9/9` aprovada pelo mantenedor em `02/12/2026` (Multi-Window RDP, Multi-Window Guacamole, Drag-and-drop, Interação e WebView2, Múltiplos monitores e DPI, Quick Open e Favoritos, Ciclo de vida das janelas, Gerenciamento de sessões, Liberação de recursos) |
| **Baseline de testes** | Publicada `v1.4.0`: `108` testes \| Desenvolvimento atual (`v1.5.0`): `129` testes (`108` baseline + `10` Pacote 1 + `11` Pacote 2) |

---

## 1. Objetivo

Permitir o gerenciamento avançado de abas e múltiplas janelas de sessão no PRDC (reordenação intra-janela, destaque para janelas secundárias, movimentação entre janelas e monitores, e retorno à janela principal) **sem desconectar, reconectar silenciosamente, recriar ou duplicar sessões RDP (`mstscax.dll`) ou Apache Guacamole (`WebView2`)**.

---

## 2. Decisões Arquiteturais Validadas pela PoC e Consolidadas em Produção

1. **Contêiner estável por sessão (`SessionHostContainer`):**
   - Cada `RdpSession` possui relação **1:1** com um `SessionHostContainer : UserControl` (`Dock = DockStyle.Fill`) que detém o controle nativo (`RdpClientHost` ou `GuacamoleSessionHost`).
   - A `TabPage` é tratada como visualização descartável: movimentações e reordenações reparentam apenas o `SessionHostContainer` para a nova `TabPage` (garantindo handle criado antes do reparenting quando aplicável) antes de descartar a `TabPage` antiga vazia (`Controls.Count == 0`).
2. **Thread STA única:**
   - A janela principal (`MainForm`) e as janelas secundárias (`SessionWindowForm`) executam na **mesma thread STA de UI**, preservando `Application.Run(new MainForm())` e evitando marshaling cross-thread COM/ActiveX e `CoreWebView2`.
3. **`TabControl` nativo:**
   - Mantém-se `System.Windows.Forms.TabControl` nativo com `OwnerDrawFixed`, sem introdução de bibliotecas externas de docking nem novas dependências NuGet.
4. **Sincronização de posição no `WebView2` sem reflexão privada:**
   - `GuacamoleSessionHost` utiliza subclasse mínima interna `ReparentableWebView2 : WebView2` expondo `OnParentChanged(EventArgs.Empty)` e `OnLocationChanged(EventArgs.Empty)` (métodos `protected` oficiais de `Control`) combinada ao rebind limpo de `Move`/`LocationChanged` da janela pai atual (e desinscrição garantida no `Dispose()`).
5. **Modelo DPI mantido (`HighDpiMode.SystemAware`):**
   - Preserva-se `ApplicationConfiguration.Initialize()` (`SystemAware`); migração para `PerMonitorV2` permanece fora do escopo desta RFC.
6. **Simplicidade estrutural:**
   - Sem Service Locator, Event Bus, DI Container ou abstrações paralelas; `SessionManager` centraliza o ciclo de vida das sessões e `WindowManager` centraliza a associação 1:1 com janelas.

---

## 3. Ownership e Invariantes das Sessões

| Invariante | Regra obrigatória |
|---|---|
| **Fonte única de verdade (sessões)** | `SessionManager` é o único registro de sessões abertas (`_sessionsByServer` por referência de `XElement` + índice `_sessionsById` sincronizado). |
| **Associação exclusiva 1:1 (janelas)** | `WindowManager` garante uma única localização visual (`ISessionWindowHost`) por `SessionId`. |
| **Unicidade e isolamento** | No máximo uma `RdpSession` por `ServerElement`, preservando isolamento entre origens distintas via `SessionContext` (`SessionId`, `SourceId`, `ServerElement`). |
| **Identidade imutável** | `SessionId`, `SourceId`, `ServerElement`, `RdpSession`, `SessionHostContainer` e os hosts nativos (`RdpClientHost`/`GuacamoleSessionHost`) permanecem idênticos durante reordenação e movimentação entre janelas. |
| **Lifetime desacoplado de `TabPage`** | Descartar uma `TabPage` visual durante movimentação **nunca** descarta `SessionHostContainer`, `RdpClientHost` ou `GuacamoleSessionHost` (`DisposeDetachedTabPage` falha se `Controls.Count > 0`). |
| **Descarte idempotente** | `SessionHostContainer.Dispose`, `RdpSession.Dispose`, `SessionManager.CloseSession` e `SessionWindowForm.Dispose` são idempotentes e seguros no encerramento individual, por origem ou global. |
| **Isolamento Guacamole** | `WebView2EnvironmentPool` por `PortalId` e validação fail-closed `GuacamoleSessionHost.IsAllowedUri` permanecem intactos em todas as janelas. |

---

## 4. Componentes Entregues

### Pacote 1 (Homologado — `7/7` em `02/12/2026`)
- **`SessionManager` (`src/PRDC/SessionManager.cs`):** registro, unicidade, reutilização, consulta por servidor/`SessionId`/host/origem/subárvore, sincronização de nomes de origem, desconexão coletiva e descarte idempotente.
- **`SessionHostContainer` (`src/PRDC/SessionHostContainer.cs`):** contêiner `UserControl` 1:1 estável com `RdpClientHost` ou `GuacamoleSessionHost`.
- **`RdpSession` (`src/PRDC/MainForm.cs`):** integra `SessionHostContainer`, `Page` descartável controlada e `IsClosing`.
- **`GuacamoleSessionHost` (`src/PRDC/GuacamoleSessionHost.cs`):** `ReparentableWebView2` + `NotifyHostWindowChanged(Form?)` sem reflexão privada.

### Pacote 2 (Homologado — `9/9` em `02/12/2026`)
- **`ISessionWindowHost` e `WindowManager` (`src/PRDC/WindowManager.cs`):** gerencia janela principal e janelas secundárias na mesma thread STA, fechamento automático de secundárias vazias, hit-test Z-order (`WindowFromPoint` + fallback `Bounds`), ativação de sessão existente na janela hospedeira e encerramento global coordenado pela `MainForm`.
- **`SessionTransferCoordinator` (`src/PRDC/SessionTransferCoordinator.cs`):** coordena transacionalmente reordenação intra-janela e transferências entre janelas, bloqueando estados inseguros (`IsClosing`, `IsLogOffPending`, `Connecting` cross-window, shutdown global) e reentrância por `SessionId`, garantindo rollback atômico e preservando o host vivo caso o rollback falhe.
- **`SessionTabStripController` (`src/PRDC/SessionTabStripController.cs`):** componente único compartilhado entre `MainForm` e `SessionWindowForm` para desenho `OwnerDrawFixed`, botão `×`, menu de contexto (`Destacar para nova janela`, `Mover para janela`, `Retornar para janela principal`, comandos de sessão) e drag-and-drop intra-janela, cross-window e tear-off com cancelamento seguro (`Esc`, perda de captura, botão direito, destino fechado ou soltura inválida).
- **`SessionWindowForm` (`src/PRDC/SessionWindowForm.cs`):** janela secundária leve na mesma thread STA com sincronização de tema, atalhos (`Ctrl+W`, `Ctrl+Shift+R`, `Ctrl+Shift+D`, `Ctrl+P`, `Esc`) e devolução automática de abas à janela principal em `OnFormClosing` (cancelando o fechamento caso alguma devolução falhe).

---

## 5. Resultados de Validação e Performance

- **Suíte automatizada offline:** `129/129` testes aprovados em duas execuções consecutivas (MTP + TRX válido), preservando integralmente os `108` testes da baseline `v1.4.0` e adicionando `21` novos testes (`10` do Pacote 1 + `11` do Pacote 2), incluindo stress de `100` transferências cross-window (`50` RDP + `50` Guacamole) e dataset de `20.000` conexões.
- **Comparação controlada de performance (`v1.4.0` isolada vs código atual fora do sandbox):** `PopulateTree_10kServers` P50 = `1.000,69 ms` vs `1.090,60 ms` na `v1.4.0` (`-8,2%`), comprovando ausência de regressão introduzida pela RFC-007.
- **Fora do escopo da RFC-007 (próximos ciclos):** persistência de distribuição de janelas/layout (`RFC-008`), movimentação na árvore (`RFC-009`) e migração para `PerMonitorV2`.
