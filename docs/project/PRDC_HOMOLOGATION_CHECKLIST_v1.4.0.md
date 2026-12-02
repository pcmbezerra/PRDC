# PRDC v1.4.0 — Checklist de Homologação em Windows x64 Real

> **Status da Release:** `PRDC 1.4.0` — **PUBLICADA (`v1.4.0` em `f1f2582`); Feature Freeze ENCERRADO em `02/12/2026`**.
> **Premissa:** Não utilizar dados ou arquivos `.rdg` reais de produção nem credenciais pessoais no repositório. Executar exclusivamente em endpoints autorizados.

---

## 0. Pré-requisitos de Ambiente e Regressão Automatizada (Evidências Locais)

- [x] Sistema operacional Windows x64 alvo validado localmente (`Microsoft Windows 11 Pro`, Build `26300`, X64).
- [x] Controle ActiveX RDP presente (`C:\Windows\System32\mstscax.dll` verificado presente).
- [x] Microsoft Edge WebView2 Evergreen Runtime instalado (`158.0.4370.45` verificado localmente).
- [x] NuGet Audit online executado localmente com **0 vulnerabilidades conhecidas** e **0 warnings `NU1900`** (`PRDC`, `PRDC.Tests`, `PRDC.Benchmarks`).
- [x] Build Release (`PRDC.sln`) com **0 erros** e **0 warnings de compilação**.
- [x] Suíte offline obrigatória aprovada (`108/108`, sem `Failed`/`Skipped`, `%TEMP%\PRDC.Tests` limpo).

---

## 1. RDP ActiveX (`RdpClientHost` / `mstscax.dll`)

- [ ] **Conexão:** Abrir servidor `.rdg` autorizado e validar transição `Disconnected -> Connecting -> Connected -> LoggedIn` (círculo verde na árvore e na aba).
- [ ] **Reconexão (`Ctrl+Shift+R`):** Reconectar sessão existente e validar recriação limpa do host ActiveX sem duplicar abas.
- [ ] **Desconexão (`Ctrl+Shift+D`):** Desconectar transporte mantendo sessão Windows no servidor e aba local desconectada (`Disconnected`).
- [ ] **Logoff (`Sessão > Fazer logoff`):** Confirmar encerramento não-bloqueante da sessão Windows remota preservando a aba local.
- [ ] **Fechamento de aba (`×` ou `Ctrl+W`) e encerramento:** Confirmar prompt apenas quando sessão ativa e liberação imediata de `RdpClientHost` e miniatura (`Thumbnail`).
- [ ] **Fallback de versão COM e diálogo nativo:** Validar que diálogos de credenciais/certificado permanecem nativos do Windows e que falhas COM são tratadas sem crash.

---

## 2. Apache Guacamole (`GuacamoleSessionHost` / `WebView2`)

- [ ] **Autenticação (`Ctrl+Shift+G`):** Login em portal Apache Guacamole autorizado, carga do inventário, persistência em `%LOCALAPPDATA%\PRDC\Portals\{portalId:N}\portal.json` e `inventory.json`, sem gravar senha ou token em texto puro.
- [ ] **Túnel `guacd` e estados:** Abertura de conexão RDP via Guacamole (protocolo suportado pelo produto) em aba WebView2, transição de estado pelo endpoint `/api/session/tunnels/.../protocol` e captura do redimensionamento dinâmico (debounce `250 ms`).
- [ ] **Múltiplos portais e isolamento:** Conectar simultaneamente a dois portais distintos; confirmar que cookies/`GUAC_AUTH`/cache ficam isolados em `%LOCALAPPDATA%\PRDC\WebView2\portals\{portalId:N}\` sem vazamento de sessão entre portais.
- [ ] **Atualização e remoção (`Ctrl+Shift+U` / `Remover inventário`):** Validar atualização de inventário mantendo favoritos e limpeza correta de diretório do portal/WebView2 ao remover inventário.

---

## 3. Hardening de URIs Guacamole (Regressão `BUG-02` / `BUG-03`)

- [ ] Navegação legítima dentro da origem/prefixo (`/guacamole/`, `#/client/...`, `/api/tokens`, `/api/session/tunnels/.../protocol`, query/fragment com parâmetros codificados) continua funcionando normalmente.
- [ ] Redirecionamentos ou tentativas externas (outro host, esquema `http` quando base `https`, outra porta, path traversal `..`/`%2e%2e`/`..;`, `UserInfo` na autoridade) são bloqueados pelo WebView2 (`NavigationStarting` cancelado).
- [ ] Se o portal corporativo possuir redirecionamento SSO/IdP fora da origem configurada, registrar decisão antes da homologação final (comportamento fail-closed esperado pela baseline atual).

---

## 4. Workspace Multiorigem, Favoritos Globais e Quick Open

- [ ] **Múltiplos `.rdg` + Guacamole:** Abrir múltiplos arquivos `.rdg` e portais simultaneamente; validar deduplicação por caminho ao reabrir o mesmo `.rdg` e salvamento individual (`Ctrl+S`) vs global (`Ctrl+Shift+S`).
- [ ] **Favoritos (`Ctrl+D`, `F2`, `Ctrl+G`, `Delete`):**
  - [ ] Regressão **BUG-01**: Adicionar favoritos homônimos em duas origens `.rdg` ainda não salvas em disco sem colisão.
  - [ ] Renomear favorito (`F2`) sem alterar o `.rdg` original; usar `Ctrl+G` em favorito para ir até o nó de origem.
  - [ ] Simular origem/arquivo ausente e validar sinalização de favorito órfão sem perda da entrada ou crash.
- [ ] **Quick Open (`Ctrl+P`):** Buscar por nome, IP e termos múltiplos; validar prioridade de favoritos, `Enter` para conectar ao host real, `Ctrl+Enter` para selecionar nó na árvore e `Esc` para fechar o overlay.

---

## 5. Seleção, Alternância de Abas e `SessionContext`

- [ ] Regressão **BUG-08**: Alternar entre abas de sessão de origens diferentes (incluindo servidores homônimos) e confirmar que `ActiveSource` acompanha a aba selecionada sem duplicar conexões.
- [ ] Regressão **BUG-06**: Fechar aba individual ou todas as sessões de uma origem (`Fechar arquivo`) validando que as abas restantes permanecem funcionais e sem erros de índice.
- [ ] Validar que fechar uma origem encerra exclusivamente as sessões pertencentes a ela.

---

## 6. Persistência e Encerramento Seguro

- [ ] Salvar e fechar o PRDC com múltiplas origens, favoritos, layout (tamanho/posição da janela, painel oculto/visível/auto-hide, divisor); reabrir e verificar restauração fiel de `%LOCALAPPDATA%\PRDC\workspace.json`.
- [ ] Testar recuperação de `workspace.json` corrompido (quarentena `workspace.json.corrupt.*`) e esquema futuro (`IsRecoveryMode` sem sobrescrever) **exclusivamente em ambiente descartável com dados sintéticos**, sem alterar arquivos reais de workspace.
- [ ] Validar prompt de alterações pendentes (`ConfirmDiscardChanges`) ao tentar fechar com `.rdg` modificado (`*`).

---

## 7. Renderização da Árvore, DPI, Temas e Múltiplos Monitores

- [ ] Regressão **BUG-07**: Expandir, recolher, alternar temas (`Claro`, `Escuro`, `Usar tema do Windows`) e abrir/fechar arquivos sem erros GDI+ ou falhas de pintura em `DrawTreeNode`.
- [ ] **Responsividade interativa (startup e árvore):** Validar tempo percebido de abertura do `PRDC.exe` e fluidez ao expandir/rolar/navegar a árvore de conexões com múltiplas origens em sessão interativa real do Windows.
- [ ] Testar em múltiplos monitores com escalas DPI diferentes (ex.: `100%` e `125%`/`150%`), movendo a janela entre monitores e restaurando bounds salvos em `workspace.json`.
- [ ] Validar modo Tela Cheia (`F11` e retorno por `Esc`/`F11`) e painel de conexões (`Mostrar`, `Ocultar`, `Ocultar automaticamente`).

---

## 8. Liberação de Recursos COM, WebView2, Timers e Eventos

- [ ] Regressão **BUG-04** e **BUG-05**: Abrir sessões RDP + Guacamole, usar `Ctrl+P`, alternar tema do Windows/PRDC e fechar janelas/abas repetidamente; confirmar via Gerenciador de Tarefas/Process Explorer ausência de processos órfãos WebView2/COM após encerrar o PRDC.
- [ ] Confirmar que `Application.Exit`/encerramento termina o processo `PRDC.exe` imediatamente sem threads ou timers pendentes.

---

## 9. Empacotamento Framework-Dependent e Self-Contained (Release Final `1.4.0`)

> [!NOTE]
> Os pacotes candidatos `1.4.0-rc1` (`artifacts/homologation/PRDC-v1.4.0-rc1-homolog-*`) foram aprovados pelo mantenedor em `02/12/2026`. Os pacotes definitivos da release estável `1.4.0` devem ser gerados a partir do commit final autorizado na branch `main` antes da publicação da tag `v1.4.0`.

```powershell
# 1. Pacote Definitivo Framework-Dependent (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained false `
  --output artifacts/publish/PRDC-v1.4.0-win-x64

# 2. Pacote Definitivo Self-Contained Single-File (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  --output artifacts/publish/PRDC-v1.4.0-win-x64-self-contained
```

- [x] Execução do pacote candidato **framework-dependent** aprovada pelo mantenedor em `02/12/2026`.
- [x] Execução do pacote candidato **self-contained** aprovada pelo mantenedor em `02/12/2026`.

---

## 10. Integridade dos Pacotes e SHA-256

Gerar compactados ZIP definitivos e hashes `SHA-256` a partir do commit final da tag `v1.4.0`:

```powershell
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path "artifacts/publish/PRDC-v1.4.0-win-x64").Path, (Join-Path (Resolve-Path "artifacts").Path "PRDC-v1.4.0-win-x64.zip"), [System.IO.Compression.CompressionLevel]::Optimal, $false)
[System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path "artifacts/publish/PRDC-v1.4.0-win-x64-self-contained").Path, (Join-Path (Resolve-Path "artifacts").Path "PRDC-v1.4.0-win-x64-self-contained.zip"), [System.IO.Compression.CompressionLevel]::Optimal, $false)
Get-FileHash artifacts/PRDC-v1.4.0-win-x64.zip, artifacts/PRDC-v1.4.0-win-x64-self-contained.zip -Algorithm SHA256 | Format-Table -AutoSize
```

- [x] Regerar os hashes `SHA-256` finais a partir do commit taggeado `v1.4.0` (`f1f2582`) e publicar `SHA256SUMS.txt` junto aos ZIPs (`PRDC-v1.4.0-win-x64.zip`: `3FAC40AB15E8CDFDD2B553F99AE8F2087DCF4BA657DA248321C40A156EFDB7D0`; `PRDC-v1.4.0-win-x64-self-contained.zip`: `A420AD238F075ABEBCC542EEB1E6200BC039084B044BF7216DCDC7963C223C54`).
- [x] Ausência de arquivos de teste, logs ou dados locais validada na estrutura dos ZIPs candidatos RC1.

---

## Consolidação da Homologação (02/12/2026)

- **Evidências Automatizadas Locais:** Build Release `0` erros/`0` warnings, NuGet Audit online `0` vulnerabilidades, suíte `PRDC.Tests` `108/108` aprovados (MTP + TRX), benchmarks `PRDC.Benchmarks` executados em Release x64 e pacotes candidatos RC1 verificados.
- **Homologação Manual Aprovada pelo Mantenedor em `02/12/2026`:**
  - `[x]` RDP ActiveX
  - `[x]` Guacamole
  - `[x]` Workspace
  - `[x]` Gerenciamento de sessões
  - `[x]` Interface e performance
  - `[x]` DPI e múltiplos monitores
  - `[x]` Liberação de recursos
  - `[x]` Pacote framework-dependent
  - `[x]` Pacote self-contained
- **Resultado Final:** `[x] APROVADO E PUBLICADO — RELEASE v1.4.0` ([GitHub Release](https://github.com/pcmbezerra/PRDC/releases/tag/v1.4.0)).
