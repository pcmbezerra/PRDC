# Guia do Usuário — PRDC (v1.6.0)

Bem-vindo ao Guia Oficial do Usuário do **PRDC (Remote Desktop Connection Manager)**. Este documento apresenta todas as funcionalidades, atalhos e fluxos operacionais para administração ágil de conexões remotas.

---

## 1. Tabela de Atalhos de Teclado

O PRDC foi projetado para permitir operação rápida orientada a teclado:

| Atalho | Ação | Contexto de Uso |
| :--- | :--- | :--- |
| **`Ctrl+P`** | Abrir Busca Global / Quick Open | Global em qualquer tela da aplicação |
| **`Ctrl+D`** | Adicionar / Remover dos Favoritos | Servidor ou favorito selecionado na árvore |
| **`Ctrl+G`** | Ir para a Origem (em Favorito) / Adicionar Grupo | Na árvore: favorito → ir para origem; nó normal / menu Editar → adicionar grupo |
| **`Ctrl+A`** | Adicionar Servidor | Menu Editar / árvore |
| **`F2`** | Renomear / Definir Apelido ou Editar Nó | Favorito (apelido) ou grupo/servidor selecionado na árvore |
| **`Alt+Enter`** | Editar Item Selecionado | Menu Editar (arquivo, grupo, servidor ou favorito) |
| **`Delete`** | Remover Grupo, Servidor ou Favorito | Item selecionado na árvore |
| **`Ctrl+N`** | Criar Novo Arquivo RDG | Menu Arquivo |
| **`Ctrl+O`** | Abrir Arquivo RDG no Workspace | Menu Arquivo |
| **`Ctrl+S`** | Salvar Documento Ativo | Menu Arquivo |
| **`Ctrl+Shift+S`** | Salvar Todos os Documentos Abertos | Menu Arquivo |
| **`Ctrl+Shift+G`** | Fazer Login no Apache Guacamole | Menu Arquivo |
| **`Ctrl+Shift+U`** | Atualizar Inventário Guacamole | Menu Arquivo (portal selecionado ou ativo) |
| **`Ctrl+Shift+R`** | Reconectar Sessão | Menu Sessão |
| **`Ctrl+Shift+D`** | Desconectar Sessão Remota Ativa | Menu Sessão |
| **`Ctrl+W`** | Fechar Aba de Sessão Atual | Menu Sessão |
| **`F11`** | Alternar Modo Tela Cheia | Global |
| **`Esc`** | Fechar Quick Open ou Sair de Tela Cheia | Overlay de busca ou tela cheia ativa |
| **`Enter`** | Conectar ao Item Selecionado | Quick Open (`Ctrl+P`) ou árvore de conexões com foco |
| **`Ctrl+Enter`** | Localizar na Árvore (no Quick Open) / Conectar (na janela principal) | No Quick Open (`Ctrl+P`): ir para origem; no Menu Sessão: conectar |
| **`Alt+F4`** | Sair da Aplicação | Menu Arquivo |

---

## 2. Fluxos de Trabalho

### 2.1. Workspace Multiorigem
O PRDC opera sobre o conceito de **Workspace Multiorigem**, permitindo que múltiplos arquivos de infraestrutura coexistam na mesma janela.

- **Abrindo Múltiplas Origens:**
  - Use `Ctrl+O` para abrir um ou mais arquivos `.rdg` (ex.: `DataCenter_SP.rdg` e `Cloud_AWS.rdg`).
  - Cada arquivo aparece como uma raiz independente na árvore de conexões.
- **Salvamento Individual vs. Global:**
  - `Ctrl+S`: Salva exclusivamente as modificações do arquivo selecionado no momento.
  - `Ctrl+Shift+S`: Salva em lote todas as origens que possuem alterações pendentes (`*`).
- **Persistência Automática:**
  - Ao fechar o PRDC, a lista de arquivos abertos, portais Guacamole conectados, largura dos painéis e posição da janela são salvos atomicamente em `%LOCALAPPDATA%\PRDC\workspace.json`.
  - Ao reabrir a aplicação, todas as origens e preferências visuais são restauradas instantaneamente.
- **Recuperação de Falhas:**
  - Caso ocorra uma queda de energia ou fechamento inesperado durante o salvamento, o PRDC isola cópias corrompidas em quarentena (`workspace.json.corrupt.*`) e inicializa um novo workspace seguro sem travar o sistema.

---

### 2.2. Gestão de Favoritos Globais (`★ Favoritos`)
A coleção de favoritos permite acesso direto aos servidores críticos do seu dia a dia, mesmo que estejam distribuídos em arquivos ou portais diferentes.

- **Favoritando um Servidor:**
  - Localize o servidor na árvore (seja em um arquivo `.rdg` ou em um portal Guacamole).
  - Pressione `Ctrl+D` ou clique com o botão direito e escolha **Adicionar aos Favoritos**.
  - O servidor passa a figurar sob a raiz **★ Favoritos (n)** no topo da árvore.
- **Definindo Apelidos (`F2`):**
  - Selecione o favorito e pressione `F2`.
  - Digite um nome amigável (ex.: `Banco de Produção Primário`).
  - Esse apelido é exclusivo do seu favorito e não altera o arquivo `.rdg` original.
- **Navegando até a Origem (`Ctrl+G`):**
  - Para encontrar onde o servidor favorito está localizado fisicamente na estrutura da sua infraestrutura, selecione-o e pressione `Ctrl+G` (ou clique em **Ir para a Origem**). A árvore expande automaticamente e foca no nó original.
- **Tratamento de Órfãos:**
  - Se um arquivo `.rdg` for renomeado ou excluído do disco, o favorito correspondente é marcado com o indicador de alerta `(Origem ausente)` ou `(Não encontrado)`. O favorito não é apagado, permitindo recuperação posterior quando o arquivo for restabelecido.

---

### 2.3. Busca Global e Quick Open (`Ctrl+P`)
O Quick Open permite localizar e abrir qualquer conexão em microssegundos sem navegar manualmente por árvores complexas.

- **Pesquisa Inteligente Multitermo:**
  - Pressione `Ctrl+P` para abrir a caixa flutuante.
  - Digite termos parciais separados por espaço. Exemplos:
    - `banco prod`: localiza conexões que contenham "banco" e "prod" no nome ou no grupo.
    - `192.0.2`: localiza servidores pelo endereço IP ou DNS.
    - `guac linux`: localiza servidores Linux hospedados em portais Guacamole.
  - Servidores favoritados recebem prioridade máxima no ranqueamento e aparecem no topo.
- **Ações Imediatas:**
  - **Pressione `Enter`:** O PRDC inicia a conexão imediatamente com o host correto (ActiveX nativo ou Guacamole WebView2).
  - **Pressione `Ctrl+Enter`:** O Quick Open fecha, a árvore de conexões expande os grupos pai e seleciona visualmente o nó na lista.
  - **Pressione `Esc`:** Fecha a barra de pesquisa sem realizar nenhuma ação.

---

### 2.4. Integração Corporativa com Apache Guacamole
O PRDC conecta-se diretamente a servidores Apache Guacamole via API REST e executa sessões através do túnel `guacd` nativo em abas WebView2.

- **Conectando a um Portal Guacamole:**
  - Pressione `Ctrl+Shift+G` (ou acesse `Arquivo > Login no Guacamole...`).
  - Informe a URL base (ex.: `https://guac.minhaempresa.com.br/guacamole/`) e suas credenciais.
  - O PRDC importa automaticamente os grupos e conexões autorizados para o seu usuário.
- **Persistência de Cache e Acesso Offline:**
  - O inventário importado é gravado em cache transacional em `%LOCALAPPDATA%\PRDC\Portals\{portalId}\inventory.json`.
  - Nas próximas inicializações, o inventário é carregado instantaneamente do disco sem necessidade de conexão imediata com a rede.
- **Atualização de Inventário (`Ctrl+Shift+U`):**
  - Para sincronizar novos servidores criados no Guacamole, selecione o nó raiz do portal e pressione `Ctrl+Shift+U`.
- **Múltiplos Portais Concorrentes:**
  - Você pode conectar-se a múltiplos portais Guacamole distintos (ex.: Produção, Homologação e Nuvem). Cada portal opera com perfis de isolamento independentes.

---

### 2.5. Sessões Remotas, Múltiplas Janelas e Customização Visual
- **Gerenciamento e Reordenação de Abas (`RFC-007`):**
  - Cada conexão abre em uma aba dedicada sem duplicar sessões já abertas.
  - Arraste qualquer aba horizontalmente na barra de abas para reordená-la à esquerda ou à direita sem desconectar ou recriar a sessão RDP ou Guacamole. Pressione `Esc` antes de soltar (ou solte fora de área válida) para cancelar o arraste.
  - O botão `×` na aba ou `Ctrl+W` encerra a sessão individualmente.
  - Pressione `Ctrl+Shift+D` para desconectar a sessão em foco e `Ctrl+Shift+R` para reconectar (ambos os atalhos funcionam inclusive quando o foco do teclado está dentro da sessão RDP conectada, na janela principal, em tela cheia ou em janelas secundárias).
- **Múltiplas Janelas (`Multi-Window`):**
  - **Destacar aba:** clique com o botão direito sobre a aba → **Destacar para nova janela**, ou arraste a aba para uma área livre de qualquer monitor.
  - **Mover entre janelas e monitores:** arraste uma aba diretamente sobre a barra/janela de destino, ou use **Mover para janela >** no menu de contexto da aba. Janelas secundárias podem ser posicionadas livremente em outros monitores mantendo as sessões ativas.
  - **Retornar e fechar com segurança:** use **Retornar para janela principal** no menu da aba, ou feche a janela secundária pelo `×` — todas as sessões abertas nela são devolvidas automaticamente à janela principal sem desconexão. Janelas secundárias que ficarem vazias após movimentação fecham-se automaticamente.
  - **Ativação automática:** acionar uma conexão via Árvore, Favoritos ou Quick Open (`Ctrl+P`) quando ela já está aberta em uma janela secundária traz essa janela e a respectiva aba diretamente para foco.
- **Modo Tela Cheia (`F11`):**
  - Ideal para sessões de longa duração. Pressione `F11` para ocultar os menus e barras de status do PRDC. Para retornar, pressione `Esc` ou `F11`.

### 2.6. Importação de Arquivos `.rdp` (`RFC-014` / `RFC-014.1` / `RFC-014.2`)
- **Formas de importação (`Arquivo > Importar .rdp...` / `Importar pasta de .rdp...`):**
  - Importe um arquivo `.rdp` individual, múltiplos arquivos simultaneamente ou uma pasta inteira de forma recursiva (subpastas são convertidas automaticamente em grupos RDG).
- **Pré-visualização não mutante e segurança:**
  - Antes de alterar qualquer documento, a janela de prévia exibe o status de cada item (`Pronto`, `Com avisos`, `Duplicado` ou `Bloqueado`), permitindo escolher o arquivo `.rdg` e o grupo de destino (ou criar um novo RDG).
  - Credenciais embutidas (`password 51`, tokens, atributos binários) são descartadas imediatamente na leitura e nunca gravadas no `.rdg`.
  - Configurações de **RD Gateway** (`gatewayusagemethod:i:1`) e **RD Connection Broker** (`loadbalanceinfo`, `use redirection server name`) são preservadas em modo **fail-closed** (sem fallback para conexão direta).
  - **Limitação conhecida:** a assinatura digital do arquivo `.rdp` original (`signscope`/`signature`) não é transportada ao formato `.rdg`; a validação criptográfica de certificados TLS/CredSSP pelo cliente RDP (`mstscax.dll`) permanece integralmente ativa.
- **Temas Claro e Escuro:**
  - Acesse o menu `Exibir > Tema` e escolha entre `Claro`, `Escuro` ou `Usar tema do Windows`. A aplicação adapta-se em tempo real em todas as janelas sem necessidade de reinício.

