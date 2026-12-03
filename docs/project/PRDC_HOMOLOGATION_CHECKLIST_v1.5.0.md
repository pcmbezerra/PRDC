# PRDC v1.5.0 — Checklist de Homologação em Windows x64 Real

> **Status da Release:** `PRDC 1.5.0` — **PUBLICADA em `03/12/2026` (`v1.5.0` em `9fcf5c2`; [GitHub Release](https://github.com/pcmbezerra/PRDC/releases/tag/v1.5.0)); Feature Freeze ENCERRADO**.
> **Premissa:** Não utilizar dados ou arquivos `.rdg` reais de produção nem credenciais pessoais no repositório. Executar exclusivamente em endpoints autorizados.

---

## 0. Pré-requisitos e Regressão Automatizada (Evidências Locais)

- [x] Sistema operacional Windows x64 alvo validado localmente (`Microsoft Windows 11 Pro`, Build `26300`, X64).
- [x] Controle ActiveX RDP presente (`C:\Windows\System32\mstscax.dll`).
- [x] Microsoft Edge WebView2 Evergreen Runtime instalado (`158.0.4370.45`).
- [x] NuGet Audit online executado com **0 vulnerabilidades conhecidas** e **0 warnings `NU1900`**.
- [x] Build Release x64 (`PRDC.sln`) com **0 erros** e **0 warnings de compilação**.
- [x] Suíte offline obrigatória aprovada (`129/129`, duas rodadas consecutivas com MTP e TRX válido, `0` falhas, `0` ignorados, `%TEMP%\PRDC.Tests` limpo):
  - Baseline publicada `v1.4.0` preservada: `108` testes.
  - Novos testes `RFC-007`: `21` testes (`10` Pacote 1 + `11` Pacote 2, incluindo stress de `100` transferências cross-window e `20.000` conexões).
- [x] Comparação controlada de performance (`v1.4.0` isolada vs `1.5.0`) sem regressão (`PopulateTree_10kServers`: `1.000,69 ms` vs `1.090,60 ms` na `v1.4.0`).

---

## 1. PoC Diagnóstica Isolada (`tools/PRDC.MultiWindowPoC`)

- [x] Execução automatizada (`--auto --transfers 100`): **17/17 checks aprovados** (`300` transferências sem falhas).
- [x] Homologação manual da PoC pelo mantenedor em `02/12/2026`: **9/9 grupos aprovados**.

---

## 2. RFC-007 — Pacote 1 (Reordenação de Abas e Fundação Arquitetural)

- [x] `SessionManager` e `SessionHostContainer` preservando `SessionContext`, `SessionId` e hosts nativos sem duplicação.
- [x] Reordenação de abas intra-janela (esquerda/direita, seleção da aba movida, cancelamento por `Esc`/fora de faixa, botão `×`).
- [x] **Homologação manual Pacote 1 pelo mantenedor em `02/12/2026`: 7/7 aprovada.**

---

## 3. RFC-007 — Pacote 2 (Multi-Window) — Homologação Manual Aprovada em `02/12/2026` (`9/9`)

- [x] **Multi-Window RDP:** destaque para nova janela, movimentação entre janelas e retorno à janela principal sem desconectar ou recriar sessão `mstscax.dll`.
- [x] **Multi-Window Guacamole:** destaque, movimentação e retorno entre janelas preservando túnel `guacd` e isolamento estrito entre portais distintos (`PortalId`).
- [x] **Drag-and-drop:** reordenação em janelas secundárias, arraste entre janelas com indicador visual, tear-off para nova janela, cancelamento por `Esc` e botão `×`.
- [x] **Interação e WebView2:** foco, teclado, mouse, clipboard, resize remoto e popups/dropdowns após movimentar janela (`ReparentableWebView2` sem reflexão privada).
- [x] **Múltiplos monitores e DPI:** movimentação de janelas secundárias entre monitores com escalas DPI diferentes (`HighDpiMode.SystemAware` preservado).
- [x] **Quick Open e Favoritos:** acionamento via Árvore, Favoritos e `Ctrl+P` ativando a janela secundária hospedeira existente sem duplicar abas.
- [x] **Ciclo de vida das janelas:** fechamento automático de janelas secundárias vazias e devolução segura de sessões à janela principal ao fechar janela secundária.
- [x] **Gerenciamento de sessões:** comandos individuais (`Ctrl+W`, `Ctrl+Shift+R`, `Ctrl+Shift+D`, logoff), bloqueio de estados inseguros e fechamento seletivo por origem across windows.
- [x] **Liberação de recursos:** encerramento global sem prompts duplicados e ausência de processos `PRDC.exe` / `msedgewebview2.exe` residuais.

---

## 4. Regressão das Capacidades Herdadas da `v1.4.0`

- [x] Funcionalidades herdadas preservadas na suíte automatizada (`108/108` da baseline `v1.4.0` preservados) e validadas durante a homologação `1.5.0` (Multi-RDG, Multi-Guacamole, `workspace.json` schema `v1`, Favoritos Globais, Busca Global 20.000 conexões, `BUG-01` a `BUG-08` e hardening `IsAllowedUri`).

---

## 5. Empacotamento Definitivo e Hashes `SHA-256` (`v1.5.0` — A Executar Após Commit Autorizado)

Comandos previstos para geração após o commit consolidado na branch `main`:

```powershell
# 1. Pacote Framework-Dependent (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained false `
  --output artifacts/publish/PRDC-v1.5.0-win-x64

# 2. Pacote Self-Contained Single-File (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  --output artifacts/publish/PRDC-v1.5.0-win-x64-self-contained

# 3. Compactação ZIP e SHA-256
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path "artifacts/publish/PRDC-v1.5.0-win-x64").Path, (Join-Path (Resolve-Path "artifacts").Path "PRDC-v1.5.0-win-x64.zip"), [System.IO.Compression.CompressionLevel]::Optimal, $false)
[System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path "artifacts/publish/PRDC-v1.5.0-win-x64-self-contained").Path, (Join-Path (Resolve-Path "artifacts").Path "PRDC-v1.5.0-win-x64-self-contained.zip"), [System.IO.Compression.CompressionLevel]::Optimal, $false)
Get-FileHash artifacts/PRDC-v1.5.0-win-x64.zip, artifacts/PRDC-v1.5.0-win-x64-self-contained.zip -Algorithm SHA256 | Format-Table -AutoSize
```

- [x] Gerar `PRDC-v1.5.0-win-x64.zip` a partir do commit autorizado `9fcf5c275f1c9fa502ff23aa3633e0b7c9daaaea` (`1.049.745` bytes).
- [x] Gerar `PRDC-v1.5.0-win-x64-self-contained.zip` a partir do commit autorizado `9fcf5c275f1c9fa502ff23aa3633e0b7c9daaaea` (`46.816.116` bytes).
- [x] Gerar e validar `SHA256SUMS.txt` (`PRDC-v1.5.0-win-x64.zip`: `82d54db7cd246d88f04763bc5f41ab9e821f8e625888f001a868ab88e719ef95`; `PRDC-v1.5.0-win-x64-self-contained.zip`: `ada71ddfef3035b01bab238fa2ccbbd099d4697960482f1079ecfead3752d55f`).
- [x] Validar estrutura limpa dos ZIPs (`x64`, `ProductVersion=1.5.0+9fcf5c275f1c9fa502ff23aa3633e0b7c9daaaea`, `FileVersion=1.5.0.0`, sem arquivos de teste/logs/dados locais) e execução smoke após empacotamento definitivo.
- [x] Criar tag anotada `v1.5.0` (`9fcf5c275f1c9fa502ff23aa3633e0b7c9daaaea`) e publicar GitHub Release `v1.5.0` (`draft=false`, `prerelease=false`, 3 anexos publicados em `03/12/2026`).
