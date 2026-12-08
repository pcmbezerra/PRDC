# PRDC v1.6.0 — Checklist de Homologação em Windows x64 Real

> **Status da Release:** `PRDC 1.6.0` — **PUBLICADA em `08/12/2026` (`v1.6.0` em `ead508f`; [GitHub Release](https://github.com/pcmbezerra/PRDC/releases/tag/v1.6.0)); Feature Freeze ENCERRADO**.
> **Premissa:** Não utilizar dados, arquivos `.rdp`/`.rdg` reais de produção nem credenciais pessoais no repositório ou nos artefatos. Executar exclusivamente em endpoints autorizados.

---

## 0. Pré-requisitos, Revisão Focal e Regressão Automatizada (Evidências Locais)

- [x] Sistema operacional Windows x64 alvo validado localmente (`Microsoft Windows 11 Pro`, Build `26300`, X64).
- [x] Controle ActiveX RDP presente (`C:\Windows\System32\mstscax.dll`).
- [x] Revisão técnica focal concluída (ownership/liberação de BSTR e `VARIANT`, ciclo de vida cross-thread de `NativeWindow` em `IHWindowClass`, reconexão/descarte, isolamento, fail-closed de Gateway/Broker, sanitização de diagnósticos e integridade transacional).
- [x] NuGet Audit online executado sobre `PRDC.sln` (incluindo transitivas).
- [x] Build Release x64 (`PRDC.sln`) com **0 erros** e **0 warnings de compilação**.
- [x] Suíte offline obrigatória aprovada (`157/157`, duas rodadas consecutivas com MTP e TRX válido, `0` falhas, `0` ignorados, `%TEMP%\PRDC.Tests` limpo):
  - Baseline publicada `v1.5.0` preservada: `129` testes.
  - Novos testes `1.6.0` (`RFC-014` + `014.1` + `014.2` + `BUG-09` + `BUG-10` + `BUG-11`): `28` testes.
- [x] `git diff --check` aprovado (`exit 0`) e ausência de dados corporativos/credenciais verificada.

---

## 1. Homologação Manual — Importação `.rdp` (`RFC-014` + `BUG-10`) — Aprovada em `08/12/2026`

- [x] Importação individual, múltipla e recursiva (subpastas convertidas em grupos RDG): **APROVADO**.
- [x] Seleção de grupo de destino e criação staged de `<Novo arquivo RDG...>`: **APROVADO**.
- [x] Detecção de duplicidades: **APROVADO**.
- [x] Cancelamento cooperativo e integridade transacional (zero mutação ao cancelar): **APROVADO**.
- [x] Segurança, redação de segredos e bloqueio por padrão de incompatibilidades críticas: **APROVADO**.
- [x] Responsividade da interface durante varredura/prévia e `BUG-10` (botões `Importar` e `Cancelar` visíveis e funcionais): **APROVADO**.
- [x] Integração com Quick Open (`Ctrl+P`), Favoritos (`Ctrl+D`) e persistência RDG: **APROVADO**.
- [x] Regressão das funcionalidades existentes (`Multi-RDG`, `Multi-Guacamole`, `Multi-Window`): **APROVADO**.

---

## 2. Homologação Manual — RD Gateway e RD Connection Broker (`RFC-014.1` / `014.2` / `BUG-09`) — Aprovada em `08/12/2026`

- [x] Arquivo corporativo original validado via `MSTSC` e conformidade com política corporativa de assinatura verificada pelo mantenedor (ciente de que a assinatura `.rdp` não é transportada ao `.rdg`, mantendo validação TLS/CredSSP pelo `mstscax.dll`): **APROVADO**.
- [x] Importação, persistência RDG (`<gatewaySettings>` / `<connectionSettings>`) e reconhecimento de Gateway/Broker: **APROVADO**.
- [x] `BUG-09` resolvido em ambiente real: preservação binária exata de `LoadBalanceInfo` (`SysAllocStringByteLen` + `IDispatch`), eliminando erro estendido `1040`: **APROVADO**.
- [x] Autenticação e conexão real, reconexão, isolamento, Multi-Window e encerramento: **APROVADO**.

---

## 3. Homologação Física — Atalhos no ActiveX (`BUG-11`) — Aprovada em `08/12/2026` (`9/9`)

- [x] Encaminhamento normal do teclado dentro da sessão remota preservado: **APROVADO**.
- [x] Reconexão (`Ctrl+Shift+R`) e desconexão (`Ctrl+Shift+D`) com foco no ActiveX na janela principal: **APROVADO**.
- [x] Reconexão (`Ctrl+Shift+R`) e desconexão (`Ctrl+Shift+D`) com foco no ActiveX na janela secundária: **APROVADO**.
- [x] Reconexão (`Ctrl+Shift+R`) e desconexão (`Ctrl+Shift+D`) com foco no ActiveX em tela cheia (`F11`): **APROVADO**.
- [x] Isolamento entre sessões/janelas e execução única (sem disparo duplicado): **APROVADO**.
- [x] Encerramento limpo e estabilidade da aplicação: **APROVADO**.

---

## 4. Empacotamento Candidato e Definitivo (`win-x64`)

> **Distinção obrigatória:** Os pacotes gerados nesta etapa a partir do working tree são **artefatos candidatos** para homologação da distribuição `1.6.0`. Os **artefatos definitivos** deverão ser reproduzidos exclusivamente a partir do commit consolidado e autorizado da release antes da criação da tag `v1.6.0`.

```powershell
# 1. Pacote Framework-Dependent (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained false `
  --output artifacts/publish/PRDC-v1.6.0-win-x64

# 2. Pacote Self-Contained Single-File (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  --output artifacts/publish/PRDC-v1.6.0-win-x64-self-contained
```

- [x] Pacotes candidatos `PRDC-v1.6.0-win-x64.zip` e `PRDC-v1.6.0-win-x64-self-contained.zip` gerados e validados localmente (versão `1.6.0`, arquitetura `x64`, inicialização/encerramento, conteúdo limpo e hashes `SHA-256`).
- [x] Homologação dos pacotes candidatos (`4/4`) aprovada pelo mantenedor em `08/12/2026`.
- [x] Commit autorizado da release `1.6.0` (`ead508f54e6c05f680644989d376b6dbdcce1171`), reprodução definitiva dos pacotes a partir do commit, criação da tag anotada `v1.6.0` (`22c849bebd076ee6c6ef6971d7aef07a979b6766`) e publicação da GitHub Release (`draft=false`, `prerelease=false`, 3 anexos verificados em `08/12/2026`):
  - `PRDC-v1.6.0-win-x64.zip` (`1.108.859` bytes, SHA-256 `8dcdd19038b66c7b65f0434647b3a55fbd4b4ef5ebc496161573810e3cb0d998`)
  - `PRDC-v1.6.0-win-x64-self-contained.zip` (`46.879.350` bytes, SHA-256 `8ddea3d1c8e5a81b3072b5f1ae4370f2e105aad6aeff0eb3f006abb98aafca4b`)
  - `SHA256SUMS.txt` (`197` bytes, SHA-256 `80a74d0b22828f800f50f71dae4e615f429505f2e5fce97b9c1ede53e692df8a`)
