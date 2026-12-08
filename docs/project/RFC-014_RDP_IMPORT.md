# RFC-014 — Importação de Arquivos `.rdp`

| Campo | Valor |
|---|---|
| **RFC** | `RFC-014` + `RFC-014.1` (RD Gateway) + `RFC-014.2` (RD Connection Broker & Server Redirection) |
| **Baseline publicada** | `PRDC 1.5.0` (`v1.5.0` em `9fcf5c2`, `129` testes publicados; `main` em `4e71637`) |
| **Versão publicada** | `PRDC 1.6.0` (`v1.6.0` em `ead508f`, publicada em `08/12/2026`) |
| **Status** | **CLOSED** (`RFC-014` + Hardening + `RFC-014.1` + `RFC-014.2` + `BUG-09`/`10`/`11` homologados em `08/12/2026`) |

---

## 1. Objetivo

Permitir a importação individual, múltipla e recursiva de diretórios contendo arquivos `.rdp` (Microsoft Remote Desktop Connection / MSTSC), convertendo configurações compatíveis em conexões RDG nativas do PRDC com pré-visualização não mutante, bloqueio por padrão de incompatibilidades críticas de destino/transporte/segurança, detecção de duplicidades, rollback transacional completo e isolamento estrito de credenciais.

---

## 2. Escopo, Fidelidade e Fluxos

1. **Parser isolado e determinístico (`RdpFileParser`):**
   - Leitura sem dependências externas, sem invocação de `mstsc.exe` e sem abertura de conexões.
   - Suporte a UTF-16 LE/BE (com/sem BOM), UTF-8 (com/sem BOM) e fallback legado Latin1/ANSI, CRLF e LF.
   - Estrutura `propriedade:tipo:valor` preservando dois-pontos no valor (ex.: IPv6 `[2001:db8::1]:3389` ou `[fe80::1%12]:3389`).
   - Rejeição de hosts numéricos ambíguos (ex.: inteiros decimais puros), detecção de conflitos entre `full address` e `server port`, canonicização de endereços IPv4/IPv6 para deduplicação e regra determinística *last-valid-wins* para propriedades repetidas.
   - Redação imediata no parser (`RawValue = ""`) para todas as propriedades sensíveis (`password*`, `secret*`, `token*`, `cookie*`, `ticket*`, `passcode*`, `otp*`, `pcb`, `pin`) e para qualquer atributo binário (`:b:`).
2. **Mapeamento conservador e seguro RDP → RDG (`RdpImportMapper`):**
   - Distingue explicitamente o impacto de cada propriedade frente ao contrato real do `RdpClientHost` (`Server` em porta TCP `3389`, sem RD Gateway, `AuthenticationLevel = 2`, `EnableCredSspSupport = true`, `RedirectClipboard = true`, `SmartSizing = true`):
     - **Compatível (`Compatible`):** suportada nativamente ou equivalente ao comportamento efetivo do `RdpClientHost`.
     - **Informativa (`Informational`):** diferenças visuais/locais não críticas ou descarte seguro de credenciais; permite importação com aviso explícito na prévia.
     - **Crítica bloqueante (`CriticalBlocking`):** alterações de destino, porta, transporte/RD Gateway ou restrições de autenticação/segurança que seriam violadas ou enfraquecidas; **bloqueia por padrão a importação da conexão** (`RdpImportItemStatus.Blocked`), exibindo o motivo exato na prévia.
3. **Integridade transacional e responsividade (`RdpImportService`, `RdpImportPreviewDialog`, `MainForm`):**
   - Varredura e parsing executados assincronamente fora da thread STA (`PreparedRdpBatch`), com barra de progresso, suporte a `Esc`/botão `Cancelar`/fechamento da janela e encerramento cooperativo garantido.
   - Reconstrução do plano ao alternar RDG ou grupo de destino na prévia executada **100% em memória** (sem reler disco na thread STA).
   - Criação de novo RDG (`<Novo arquivo RDG...>`) mantida em estado **staged** até a confirmação e aplicação bem-sucedida, garantindo **zero mutação** em `_sources`, `_activeSource`, árvore ou catálogo em caso de cancelamento ou falha.
   - Preservação de seções herdadas existentes de arquivos `.rdg` do RDCMan (`logonCredentials`, `connectionSettings`, `gatewaySettings`, etc.), das identidades `XElement` existentes, de Favoritos, do Quick Open (`Ctrl+P`) e de sessões ativas em múltiplas janelas.

---

## 3. Matriz Definitiva de Compatibilidade RDP → PRDC (`1.6.0`)

| Propriedade / Cenário `.rdp` | Classificação | Impacto | Comportamento na Importação |
|---|---|---|---|
| `full address:s:<host>` (IPv4, Hostname, IPv6 literal com/sem colchetes, porta `3389` implícita ou explícita) | `SupportedImported` | **Compatível** | Importada para `server/properties/name` (IPv6 gravado sem colchetes para compatibilidade com `IMsTscAx.Server` e RDCMan). |
| Porta explícita `!= 3389` (em `full address` ou `server port:i:<N>`) ou conflito entre ambas | `Unsupported` / `Invalid` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: `RdpClientHost` conecta exclusivamente na porta `3389` (evita conexão silenciosa em destino/porta incorretos). |
| `gatewayusagemethod:i:0` ou `4` e `gatewayhostname:s:` vazio | `SupportedImported` | **Compatível** | Conexão direta sem RD Gateway (se importada sob grupo com Gateway herdado, grava `<gatewaySettings inherit="None"><enabled>False</enabled></gatewaySettings>`). |
| `gatewayusagemethod:i:1` + `gatewayhostname` válido (+ `gatewayprofileusagemethod:i:1` opcional) | `SupportedImported` | **Compatível (`RFC-014.1`)** | Persistida em `<gatewaySettings inherit="None">` (sem segredos) e aplicada via `IMsRdpClientTransportSettings` (`GatewayUsageMethod = 1`, `GatewayProfileUsageMethod = 1`) em modo **fail-closed** (sem fallback direto). |
| `gatewaycredentialssource` (`0` = UserPass, `1` = SmartCard, `4` = Any) com `gatewayusagemethod:i:1` | `SupportedImported` | **Compatível (`RFC-014.1`)** | Persistida em `<logonMethod>` e aplicada em `GatewayCredsSource`. Valor `5` (cookie) ou outros permanecem bloqueados. |
| `promptcredentialonce` (`0` ou `1`) com `gatewayusagemethod:i:1` | `SupportedImported` | **Compatível (`RFC-014.1`)** | Persistida em `<credSharing>` e aplicada em `IMsRdpClientTransportSettings2.GatewayCredSharing` (`0` por padrão quando ausente; nunca compartilha automaticamente). |
| `gatewayhostname` não vazio com `gatewayusagemethod` `0` ou `4` | `Unsupported` | **Informativa (Aviso)** | Importação permitida com aviso explícito (o próprio arquivo desativa o gateway). |
| `gatewayusagemethod` `{2, 3}`, `gatewayhostname` sem `gatewayusagemethod=1`, `gatewayprofileusagemethod=0` com gateway ativo, `kdcproxyname`, `rdgiskdcproxy=1` | `Unsupported` / `Invalid` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: evita detecção heurística/bypass local, dependência de GPO ou KDC Proxy sem equivalência segura. |
| `loadbalanceinfo` (`s:`, ex.: `tsv://...`) | `SupportedImported` | **Compatível (`RFC-014.2`)** | Preservada como dado opaco em `<connectionSettings inherit="None"><loadBalanceInfo>...</loadBalanceInfo></connectionSettings>` e aplicada em `IMsRdpClientAdvancedSettings.LoadBalanceInfo` com terminador `\r\n` e read-back defensivo fail-closed. |
| `use redirection server name` (`i:0\|1`) | `SupportedImported` | **Compatível (`RFC-014.2`)** | Persistida em `<connectionSettings inherit="None"><useRedirectionServerName>...</useRedirectionServerName></connectionSettings>` e aplicada via `IMsRdpPreferredRedirectionInfo` (IID `FDD029F9-9574-4DEF-8529-64B521CCCAA4`) com read-back defensivo fail-closed. |
| `gatewaybrokeringtype!=0`, `alternate full address` divergente, `gatewayaccesstoken` com gateway ativo | `Unsupported` / `SecurityBlocked` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: brokering avançado, destino alternativo divergente e pré-autenticação web por token não reproduzidos. |
| `signscope`, `signature` | `Unsupported` | **Informativa (Aviso)** | Assinatura digital do `.rdp` não é transportada para `.rdg`; a validação de certificados TLS/CredSSP pelo `mstscax.dll` permanece integralmente ativa. |
| `redirectclipboard:i:1` | `SupportedImported` | **Compatível** | Equivalente a `RedirectClipboard = true` do `RdpClientHost`. |
| `redirectclipboard:i:0` | `SecurityBlocked` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: o arquivo proíbe área de transferência, enquanto o `RdpClientHost` força `RedirectClipboard = true`. |
| `authentication level:i:2` | `SupportedImported` | **Compatível** | Equivalente a `AuthenticationLevel = 2` do `RdpClientHost`. |
| `authentication level:i:1` | `SecurityBlocked` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: exige recusa estrita sem opção de prosseguir em falha de autenticação do servidor (mais restritiva que o nível `2` do PRDC). |
| `authentication level:i:0` | `SecurityBlocked` | **Informativa (Aviso)** | Valor `0` descartado; PRDC eleva a segurança aplicando `AuthenticationLevel = 2`. |
| `authentication level:i:3` | `Unsupported` | **Informativa (Aviso)** | Requisito não especificado; PRDC aplica `AuthenticationLevel = 2`. |
| `enablecredsspsupport:i:1` / `negotiate security layer:i:1` | `SupportedImported` | **Compatível** | Equivalente a `EnableCredSspSupport = true` / TLS do `RdpClientHost`. |
| `enablecredsspsupport:i:0` / `negotiate security layer:i:0` | `SecurityBlocked` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: incompatível com `EnableCredSspSupport = true` e negociação segura exigidos pelo PRDC. |
| `restrictedadmin mode:i:1`, `redirectedauthentication:i:1`, `enablerdsaadauth:i:1` | `SecurityBlocked` / `Unsupported` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: evita downgrade silencioso de proteção contra exposição de credenciais (Restricted Admin / Remote Credential Guard) ou Entra ID Auth não suportado. |
| `alternate shell` (não vazio), `remoteapplicationmode:i:1`, `remoteapplicationprogram` (não vazio) | `SecurityBlocked` | **Crítica (Bloqueia conexão)** | Bloqueada por padrão: execução remota de programas/shells fora de sessão desktop padrão. |
| `password 51`, `:b:*`, `*password*`, `*secret*`, `*token*`, `*cookie*`, `*ticket*`, `*otp*`, `pcb`, `pin` | `SecurityBlocked` | **Informativa (Segredo redigido)** | Valor descartado imediatamente no parser (`RawValue = ""`); conexão permitida com logon interativo seguro pelo Windows. |
| `prompt for credentials*`, `disableconnectionsharing` | `SecurityBlocked` | **Informativa (Aviso)** | Controlado nativamente pelo fluxo interativo do PRDC/Windows. |
| `username`, `domain` | `Unsupported` | **Informativa (Aviso)** | Não persistidos no XML RDG atual (reservado para `RFC-012`); solicitados no logon RDP. |
| `desktopwidth`, `desktopheight`, `screen mode id`, `audiomode`, `redirectdrives`, `drivestoredirect`, `redirectprinters`, `administrativesession`, demais visuais/locais | `Unsupported` | **Informativa (Aviso)** | Importação permitida com aviso explícito; PRDC utiliza redimensionamento dinâmico (`SmartSizing`) e não redireciona discos/impressoras locais. |

---

## 4. Critérios de Aceite e Baselines de Testes

- **Distinção de baselines:**
  - Release publicada `v1.4.0`: `108` testes obrigatórios.
  - Release publicada `v1.5.0`: `129` testes obrigatórios.
  - Baseline `1.6.0` (`RFC-014` + Hardening + `RFC-014.1` + `RFC-014.2` + `BUG-09` / `BUG-10` / `BUG-11`): todos os `129` testes publicados + `28` novos testes dedicados (**`157/157`**) aprovados em duas rodadas consecutivas offline com TRX válido (`0` falhas, `0` ignorados).
  - **Correções consolidadas na homologação:** `BUG-09` (BSTR binário exato via `SysAllocStringByteLen` + `IDispatch` para `LoadBalanceInfo`, resolvendo erro `1040`), `BUG-10` (visibilidade dos botões `Importar`/`Cancelar` no rodapé da prévia) e `BUG-11` (interceptação nativa escopada em `IHWindowClass` para `Ctrl+Shift+R` e `Ctrl+Shift+D`).
- **Garantias verificadas (incluindo RFC-014.1 — RD Gateway):**
  1. Zero conversão silenciosa de destino, porta, gateway, roteamento/broker ou política de segurança/autenticação.
  2. Fail-closed no ActiveX (`mstscax.dll`): quando o RD Gateway é obrigatório (`GatewayUsageMethod = 1`), ausência de `IMsRdpClientTransportSettings`/`2`, `GatewayIsSupported == 0`, erro COM ou read-back divergente abortam **antes** de `Connect()`, impedindo fallback para conexão direta.
  3. Zero retenção ou gravação de credenciais/segredos em memória do modelo, XML (`<gatewaySettings>` sem `<userName>`/`<domain>`/`<password>`), resumos, tooltips ou erros.
  4. Isolamento entre sessões diretas e sessões com Gateway (inclusive na reconexão `ReplaceNativeHost()` e na herança RDG de grupos).
  5. Cancelamento limpo (inclusive durante progresso assíncrono e após selecionar `<Novo arquivo RDG...>`) e rollback integral de XML, `IsDirty`, catálogo e árvore após falhas.
  6. Integração preservada com Busca Global / Quick Open (`Ctrl+P`), Favoritos (`Ctrl+D`) e sessões abertas em múltiplas janelas.
