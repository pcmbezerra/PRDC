# PRDC Multi-Window Diagnostic PoC (`tools/PRDC.MultiWindowPoC`)

Ferramenta diagnóstica isolada criada na Fase 0A da `RFC-007` para validar a viabilidade técnica de movimentação de sessões RDP (`mstscax.dll` via `AxHost`) e WebView2 (`Microsoft.Web.WebView2.WinForms.WebView2`) entre janelas WinForms na mesma thread STA sem desconexão, recriação ou perda de contexto.

> [!NOTE]
> Este projeto permanece **intencionalmente fora da `PRDC.sln`** e não deve ser incorporado ao empacotamento final do PRDC.

## Requisitos

- Windows x64 (`net10.0-windows`) e .NET 10 SDK.
- Controle ActiveX RDP nativo (`mstscax.dll`).
- Microsoft Edge WebView2 Evergreen Runtime.

## Compilação

```powershell
dotnet restore tools/PRDC.MultiWindowPoC/PRDC.MultiWindowPoC.csproj
dotnet build tools/PRDC.MultiWindowPoC/PRDC.MultiWindowPoC.csproj --configuration Release --no-restore
```

## Execução

### 1. Bateria automatizada offline (padrão: 100 transferências por tecnologia)

Executa validações locais determinísticas utilizando um servidor HTTP/WebSocket em loopback (`127.0.0.1`) e perfis WebView2 temporários sob `%TEMP%\PRDC.MultiWindowPoC\`, removidos ao final da execução:

```powershell
tools\PRDC.MultiWindowPoC\bin\Release\net10.0-windows\PRDC.MultiWindowPoC.exe --auto --transfers 100
```

Opcionalmente, grava um relatório JSON estruturado em disco (recomenda-se diretório ignorado pelo Git, como `artifacts/poc-rfc007/`):

```powershell
tools\PRDC.MultiWindowPoC\bin\Release\net10.0-windows\PRDC.MultiWindowPoC.exe --auto --transfers 100 --json-out artifacts\poc-rfc007\poc-results-latest.json
```

### 2. Modo interativo (endpoints autorizados)

Inicia uma janela gráfica simples para testar destaque, retorno, rollback e stress de 100 transferências contra servidores RDP ou portais Guacamole autorizados informados em tempo de execução (sem persistência de credenciais ou URLs em disco):

```powershell
tools\PRDC.MultiWindowPoC\bin\Release\net10.0-windows\PRDC.MultiWindowPoC.exe
```

## Segurança e armazenamento temporário

- Não armazena senhas, tokens ou endpoints privados no código-fonte nem em disco.
- Perfis WebView2 temporários da execução são criados sob `%TEMP%\PRDC.MultiWindowPoC\` e descartados no encerramento.
