# PRDC Master Context v1.6.0

> Este documento é a fonte oficial de contexto do projeto PRDC a partir da preparação final da versão `1.6.0` (preservando os registros históricos de `v1.4.0` em `PRDC_MASTER_CONTEXT_v1.4.0.md` e `v1.5.0` em `PRDC_MASTER_CONTEXT_v1.5.0.md`).

---

## 1. Status do Projeto

| Campo | Valor |
|---|---|
| **Versão atual** | `PRDC 1.6.0` (release estável publicada em `08/12/2026` — tag `v1.6.0` em `ead508f`) |
| **Release GitHub** | [v1.6.0](https://github.com/pcmbezerra/PRDC/releases/tag/v1.6.0) |
| **Release anterior** | [v1.5.0](https://github.com/pcmbezerra/PRDC/releases/tag/v1.5.0) (tag em `9fcf5c2`, publicada em `03/12/2026`) |
| **Commit da release / Tag** | `ead508f54e6c05f680644989d376b6dbdcce1171` / tag anotada `v1.6.0` (`22c849bebd076ee6c6ef6971d7aef07a979b6766`) |
| **Status** | **Release estável `1.6.0` publicada** |
| **Feature Freeze** | **ENCERRADO** (após publicação confirmada da `v1.6.0` em `08/12/2026`; próximas RFCs elegíveis mediante autorização explícita) |
| **RFC-014 / 014.1 / 014.2** | **CLOSED** (funcionalmente encerradas e homologadas pelo mantenedor em `08/12/2026`) |
| **Defeitos `BUG-09`, `BUG-10`, `BUG-11`** | **CLOSED** (nenhum defeito conhecido em aberto) |
| **Política de CI/Execução** | **LOCAL FIRST** (`.github/workflows/build.yml` restrito a `workflow_dispatch`) |

---

## 2. Entregas Consolidadas (`1.6.0`)

### 2.1 RFCs concluídas na série `1.6.0`

#### RFC-014: Importação de Arquivos `.rdp` (`CLOSED`)
- Especificação e matriz completa: `docs/project/RFC-014_RDP_IMPORT.md`.
- **Parser isolado e determinístico (`RdpFileParser`):** leitura sem dependências externas nem invocação de `mstsc.exe`, suporte a UTF-16 LE/BE, UTF-8 e ANSI/Latin1, preservação de IPv6 (`[2001:db8::1]:3389`), rejeição de hosts numéricos ambíguos, detecção de conflitos `full address` vs `server port`, canonicização para deduplicação e redação imediata de atributos sensíveis/binários (`password*`, `secret*`, `token*`, `cookie*`, `ticket*`, `passcode*`, `otp*`, `pcb`, `pin`, `:b:`).
- **Mapeamento conservador (`RdpImportMapper`):** classificação em `Compatible`, `Informational` e `CriticalBlocking`, bloqueando por padrão incompatibilidades de porta (`!= 3389`), transporte, `Restricted Admin`, `RemoteApp` e downgrade de segurança.
- **Prévia não mutante e commit transacional (`RdpImportPreviewDialog` + `RdpImportService`):** importação individual, múltipla e recursiva de pastas (subpastas convertidas em grupos RDG), processamento assíncrono (`PreparedRdpBatch`) com cancelamento cooperativo, criação staged de `<Novo arquivo RDG...>`, resolução de duplicidades e rollback atômico preservando sessões abertas, Favoritos e Quick Open (`Ctrl+P`).

#### RFC-014.1: RD Gateway Fail-Closed (`CLOSED`)
- `RdpGatewaySettings` e persistência em `<gatewaySettings>` do formato RDG (sem credenciais/segredos).
- Aplicação obrigatória em `RdpClientHost.ConfigureTransportSettings` via `IMsRdpClientTransportSettings` / `IMsRdpClientTransportSettings2` (`GatewayUsageMethod = 1`, `GatewayProfileUsageMethod = 1`, `GatewayHostname`, `GatewayCredsSource`, `GatewayCredSharing`), com verificação `GatewayIsSupported != 0` e read-back antes de `Connect()`. Qualquer divergência aborta a conexão sem fallback direto.

#### RFC-014.2: RD Connection Broker & Server Redirection (`CLOSED`)
- `RdpConnectionRoutingSettings` e persistência em `<connectionSettings>` (`loadBalanceInfo` opaco e `useRedirectionServerName`).
- Aplicação via `IMsRdpClientAdvancedSettings.LoadBalanceInfo` (BSTR binário exato via `SysAllocStringByteLen` + `IDispatch` nativo) e `IMsRdpPreferredRedirectionInfo.UseRedirectionServerName` (IID `FDD029F9-9574-4DEF-8529-64B521CCCAA4`) com read-back obrigatório antes de `Connect()`.

### 2.2 Defeitos corrigidos e encerrados (`1.6.0`)

- **BUG-09 (`CLOSED`):** Erro estendido `1040` (`0x410`) em Connection Brokers reais quando `LoadBalanceInfo` possuía comprimento ímpar. Corrigido com alocação BSTR binária exata via `SysAllocStringByteLen` e `IDispatchRaw`, sem adicionar espaços/padding ao identificador da coleção RDS.
- **BUG-10 (`CLOSED`):** Botões `Importar` e `Cancelar` inacessíveis em determinadas resoluções/temas na prévia de importação. Corrigido no layout do rodapé de `RdpImportPreviewDialog` (`TableLayoutPanel` + `FlowLayoutPanel`).
- **BUG-11 (`CLOSED`):** Atalhos `Ctrl+Shift+R` e `Ctrl+Shift+D` não funcionavam quando o foco estava dentro de uma sessão RDP conectada. Diagnóstico empírico comprovou que `mstscax.dll` cria `IHWindowClass` em thread nativa dedicada fora do message loop STA do WinForms. Corrigido com `RdpInputWindowInterceptor` (`NativeWindow`) escopado exclusivamente ao HWND `IHWindowClass` de cada `RdpClientHost`, sem hooks globais (`WH_KEYBOARD_LL`), sem polling e sem alterar `KeyboardHookMode`, com despacho isolado por sessão/janela proprietária.

### 2.3 Limitações Conhecidas da Importação `.rdp`

- **Assinatura digital do `.rdp` (`signscope` / `signature`):** não é transportada para o formato `.rdg`. A validação criptográfica de identidade e certificados TLS/CredSSP pelo cliente RDP (`mstscax.dll`) permanece integralmente ativa; apenas a assinatura do publicador do arquivo `.rdp` original não possui equivalente persistente no schema RDG.
- **Porta TCP fixa `3389`:** arquivos `.rdp` com porta explícita diferente de `3389` permanecem bloqueados por padrão para preservar o contrato atual do `RdpClientHost`.
- **Credenciais embutidas e Entra ID/Restricted Admin:** senhas/tokens são redigidos imediatamente no parser; `restrictedadmin mode=1`, `redirectedauthentication=1`, `enablerdsaadauth=1`, `RemoteApp` e `alternate shell` são bloqueados por segurança.

---

## 3. Arquitetura Efetivamente Implementada (`1.6.0`)

| Componente | Responsabilidade |
|---|---|
| `MainForm` | Janela primária (`ISessionWindowHost`), árvore, workspace, menus, atalhos e encerramento global. |
| `SessionManager` / `SessionHostContainer` / `WindowManager` | Registro único de sessões, contêiner 1:1 estável e gestão Multi-Window STA (`SessionWindowForm`, `SessionTransferCoordinator`, `SessionTabStripController`). |
| `RdpClientHost` + `RdpInputWindowInterceptor` | Host ActiveX (`mstscax.dll`), cascata `MsRdpClient11`–`6`, RD Gateway fail-closed, `LoadBalanceInfo` BSTR binário + `UseRedirectionServerName`, e interceptação nativa de `Ctrl+Shift+R`/`D` em `IHWindowClass`. |
| `RdpFileParser` / `RdpImportMapper` / `RdpImportService` / `RdpImportPreviewDialog` | Pipeline assíncrono, não mutante e transacional de importação `.rdp` → `.rdg` com redação de segredos e rollback atômico. |
| `RdpGatewaySettings` / `RdpConnectionRoutingSettings` | Resolução hierárquica de `<gatewaySettings>` e `<connectionSettings>` (herança RDG `inherit="FromParent"` vs `None`) sem segredos. |
| `GuacamoleSessionHost` / `WebView2EnvironmentPool` / `GuacamolePortalManager` | Sessões Guacamole isoladas por `PortalId`, cache transacional e validação fail-closed (`IsAllowedUri`). |
| `WorkspaceManager` / `FavoriteManager` / `SearchCatalogManager` | Persistência atômica (`workspace.json`, schema `v1`), favoritos globais e busca Top-K (20k). |

---

## 4. Indicadores de Qualidade e Homologação (`1.6.0`)

- **Build Release x64 (`PRDC.sln`):** `0` erros, `0` warnings.
- **NuGet Audit online:** executado sobre `PRDC.sln` (incluindo dependências transitivas) e `tools/PRDC.MultiWindowPoC`: **0 vulnerabilidades conhecidas**.
- **Empacotamento definitivo publicado (`win-x64`, commit `ead508f54e6c05f680644989d376b6dbdcce1171`):**
  - `PRDC-v1.6.0-win-x64.zip` (`1.108.859` bytes) — SHA-256 `8dcdd19038b66c7b65f0434647b3a55fbd4b4ef5ebc496161573810e3cb0d998`
  - `PRDC-v1.6.0-win-x64-self-contained.zip` (`46.879.350` bytes) — SHA-256 `8ddea3d1c8e5a81b3072b5f1ae4370f2e105aad6aeff0eb3f006abb98aafca4b`
  - `SHA256SUMS.txt` (`197` bytes) — SHA-256 `80a74d0b22828f800f50f71dae4e615f429505f2e5fce97b9c1ede53e692df8a`
- **Baseline final de testes (`tests/PRDC.Tests`):** **157/157 testes obrigatórios aprovados** (`129` preservados da `v1.5.0` + `28` novos testes da `RFC-014` / `014.1` / `014.2` / `BUG-09` / `BUG-10` / `BUG-11`), validados em duas rodadas consecutivas offline (`--filter "TestCategory!=Environment"`, `0` falhas, `0` ignorados, TRX válido).
- **Homologação manual aprovada pelo mantenedor em `08/12/2026`:**
  - Importação e compatibilidade (individual, múltipla, recursiva, grupo de destino, duplicidades, cancelamento/integridade, segurança/incompatibilidades, responsividade, Quick Open/Favoritos, persistência RDG, regressão): **APROVADO**.
  - Gateway e Connection Broker (arquivo corporativo via MSTSC, conformidade de assinatura, reconhecimento Gateway/Broker, autenticação/conexão real, reconexão, isolamento, Multi-Window, encerramento): **APROVADO**.
  - `BUG-09` (erro `1040` resolvido em ambiente real) e `BUG-10` (botões `Importar`/`Cancelar`): **APROVADO**.
  - `BUG-11` (homologação física **9/9**: teclado remoto, reconexão/desconexão em janela principal, secundária e tela cheia, isolamento/execução única, encerramento e estabilidade): **APROVADO**.
  - **Pacotes candidatos `win-x64` (`4/4`):** homologação dos pacotes Framework-Dependent e Self-Contained Single-File aprovada pelo mantenedor em `08/12/2026`.

---

## 5. Persistência, Schema e Dependências

- **Schema:** inalterado (`schemaVersion = 1` em `%LOCALAPPDATA%\PRDC\workspace.json`).
- **Dependências NuGet (`PRDC.csproj`):** `Microsoft.Web.WebView2` `1.0.4314.35` (nenhuma nova dependência na `1.6.0`).

---

## 6. Próxima Etapa (Pós-Publicação da `1.6.0`)

- **Feature Freeze ENCERRADO** após publicação confirmada da release estável `PRDC 1.6.0` (`v1.6.0` em `ead508f54e6c05f680644989d376b6dbdcce1171`).
- **Próxima RFC planejada:** **RFC-009 — Movimentação de Hosts e Subgrupos**, condicionada à autorização explícita futura do mantenedor.
