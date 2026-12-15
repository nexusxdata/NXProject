---
name: nxproject-backlogs
description: Use ao mexer na tela BackLogs do NXProject — a hierarquia inteira (Project → Grupo de EPIC → EPIC → Feature → Story → Task) em lista com colunas, aberta pelo botão BackLogs do TaskBoard — ou na leitura do backlog pela fachada (BuildBacklogAsync), na árvore/filtros (NxBacklogTree), no escopo de raízes (NxBacklogScope) ou no "Selecionar no TaskBoard". Diz o que existe, onde está e as regras que não podem ser quebradas.
---

# BackLogs

Tela que mostra o backlog como árvore com colunas, no visual do Backlog do Azure DevOps, para
**achar o item pelo lugar onde ele mora**. Existe porque o TaskBoard por estado fica difícil de ler
com muita Task aberta. Criada em dez/2026 (v1.2.0.40).

Vale para os três destinos — Azure DevOps, GitProject e Projeto Local — sempre pela fachada.

## Não confundir com o Backlog antigo

- **BackLogs** (`BacklogsWindow`) — esta tela, aberta pelo botão **BackLogs** da barra do TaskBoard,
  no destino do board.
- **Backlog (DevOps)** (`TfsBacklogWindow`) — tela antiga da tela principal, `TreeView` sem colunas,
  que mistura projetos de vários destinos do Portfólio.

São telas **separadas de propósito** (decisão do usuário): não mexer numa ao trabalhar na outra. O
que pode virar comum entre elas se decide depois. As duas usam a mesma leitura da fachada
(`INxBoardSource.BuildBacklogAsync`).

## Onde está

| Peça | Arquivo |
|---|---|
| A tela (colunas, ícones, menu, ações) | `NXProject.Community/Views/BacklogsWindow.xaml(.cs)` |
| Árvore, filtros, achatar, memória (`NxBacklogTree`, `NxBacklogFilter`, `NxBacklogViewState`) | `NXProject.Shared/Services/NxBacklogTree.cs` |
| Quais raízes ler para o destino (`NxBacklogScope`) | `NXProject.Shared/Services/NxBacklogScope.cs` |
| Leitura por destino (`BuildBacklogAsync`) | `NXProject.Shared/Services/NxBoardSource.cs` |
| Leitura do DevOps (WIQL recursivo + lotes) e `BacklogItem` | `NXProject.Shared/Services/TfsImportService.cs` |
| Botão, abrir uma por vez, Editar/Selecionar | `NXProject.Community/Views/TfsSprintWindow.xaml(.cs)` (`OnBacklogsClick`, `SelectFromBacklogAsync`, `EditFromBacklogAsync`) |
| Textos (chaves `Backlogs_*`) | `NXProject.Community/Strings/Strings.pt-BR.xaml` e `Strings.en-US.xaml` |

## Regras que não podem ser quebradas

- **A hierarquia é a do servidor** (`System.Parent` / sub-issue), nunca uma lista fixa de níveis. O
  Work Item Project é tipo customizado; o **Grupo de EPIC** é um EPIC com `EPIC_TYPE = EPIC_GROUP`
  (`NxLevelMap.IsEpicGroup`) e aparece como "Grupo de EPIC" na coluna Tipo.
- **Nível pulado aparece como está**: Task direto na Feature ou no EPIC é erro comum de cadastro;
  a tela mostra no lugar real, sem ocultar nem inventar o nível que falta (decisão do usuário).
- **Raiz inexistente não derruba a tela**: no DevOps, um id excluído ou sem permissão no lote dá 404
  para o lote inteiro (e a hierarquia dele pode dar 500). Por isso as raízes são validadas antes
  (`ReadableIdsAsync`) e os lotes vão com `errorPolicy=omit`. Só dá erro se nenhuma raiz existir.
- **Escopo: só os projetos que o NX conhece** (cronograma aberto + Portfólio daquele destino) —
  nunca o servidor inteiro. Sem raiz, avisa e não consulta.
- **Campos pelo catálogo** (`NxDevOpsFieldCatalog`): as horas da Story saem do campo resolvido
  ("Esforço Estimado"/HH Atual); na Task, Original Estimate / Completed Work de fábrica, como no
  card do TaskBoard. Nada de nome de campo solto.
- **Coluna sem dado some pelo DADO**, não pelo nome do destino (o GitHub não tem data de ativação).
- **Um destino = uma fachada**: a tela não tem `if` por servidor; o que varia vem de
  `INxBoardSource` e de `NxBackendCapabilities` (`EditItem`, `OpenInBrowser`, `RequiresOpenSchedule`).
- **Editar usa o MESMO editor do card** (`EditDescriptionAsync` do TaskBoard): a mudança fica
  pendente no board e é gravada pelo "Atualizar" de sempre. Não criar um segundo caminho de
  gravação a partir da lista — ele brigaria com as pendências do board pelo mesmo item.
- **Selecionar no TaskBoard**: Task vai pelo caminho do Postite (`FocusTaskAsync`: traz a sprint,
  afrouxa filtros com confirmação, pisca o card). Story/Feature/EPIC não são card: usam a busca do
  board com `#id` no escopo do nível (Story = 2, níveis = 3); o "Restaurar filtros" desfaz. Fora das
  sprints carregadas, só avisa — não mexe em filtro.
- **Mover entra na fila do TaskBoard**, nunca grava direto: Task em `_taskParentPending`, Story em
  `_featurePending`, Feature em `_featureEpicPending` (juntas em `BacklogMoves()`). Task vai em
  Story, Story em Feature, Feature em EPIC — `NxBacklogTree.CanMoveTo`, que usa `NxLevelMap`
  (Grupo de EPIC só recebe EPIC). EPIC e Project não se movem. Não há trava por estado.
- **Gravar tem um caminho só** (`SavePendingAsync`), para o botão Atualizar e para o "gravar" ao
  fechar. O fechar já chamou o caminho do DevOps com o board em outro destino.
- **Id do board ≠ id da lista no Projeto Local**: fila e marcação usam `BacklogItem.BoardId`.
- Trocar o destino do TaskBoard fecha a lista: ids de um servidor não podem cair na fila do outro.
- A busca do board aceita `#id` com menos de 3 caracteres (id é exato; no GitHub os números são
  curtos). O mínimo de 3 continua para texto.

## Comportamento da tela

- Abre **recolhida** (só as raízes). A busca (título, tag, responsável; `#123`/`123` = id) abre o
  caminho até cada achado, marca em amarelo e rola até o primeiro; achar um nível alto **não** abre
  tudo abaixo dele.
- "Ocultar encerrados" (padrão ligado): Closed/Done/Resolved/Removed somem, mas o **pai encerrado
  de item aberto continua** (é o caminho). Filtro por responsável.
- Botão direito na linha (sem precisar selecionar antes): ✎ Editar, 🎯 Selecionar no TaskBoard,
  ↗ navegador, 📅 cronograma — só o que vale para aquele item. Duplo clique: Task seleciona no
  board; nos demais abre/fecha.
- **Marcar e mover** (botão direito): ✂ marca um ou vários (selo roxo); no destino, 📥 "Mover para
  cá"; ↩ "Desfazer mover" no item movido ou no destino. O item já aparece no lugar novo, com selo
  laranja, até o Atualizar do TaskBoard; depois de gravar, a lista relê do servidor. A árvore é
  sempre a do servidor mais os moves pendentes (`NxBacklogTree.ApplyMoves`).
- Ícones **desenhados em vetor** no formato do DevOps (coroa, troféu, livro, prancheta, inseto,
  gema), cor do tipo vinda do destino; sem ela, a cor de fábrica do DevOps. Cor do estado = a do 🎨
  do TaskBoard (`StateBrush` passado pelo board).

## Janela e memória

- **Sem Owner** de propósito: janela com dono fica sempre na frente dele, e o board não subia ao
  selecionar. Fecha junto com o board (`Closed` ligado à mão). Uma por board: o botão traz a
  aberta de volta; de outro destino, troca.
- **Memória por destino enquanto o board vive** (`NxBacklogViewState`, por IDs): o que estava
  aberto, busca, filtros e linha selecionada. A lista é relida do servidor ao reabrir; item
  excluído não é achado e o pai volta recolhido. Fechar o board descarta.

## Desempenho (medido)

- Botão direito: o 1º menu levava ~640 ms para **desenhar** (montar 0 ms, abrir ~30 ms) e os
  seguintes ~14 ms — custo do WPF no primeiro template de ContextMenu/MenuItem e glifos de emoji.
  `WarmUpContextMenu` mede um menu igual fora da tela com o app ocioso, depois da carga.
- O menu abre à mão no `MouseRightButtonUp` da linha. Montar no `ContextMenuOpening` e atribuir
  ali falhava: o WPF decide abrir antes de ver a atribuição.
- Medir com `NXPROJECT_LOADPERF=1` (grava em `%LOCALAPPDATA%\NXProject.Community\load-perf.txt`);
  uma variável por rodada, sem empilhar palpite.

## Testes (NXTestUnit)

- `BackLogs: arvore segue o pai do servidor (Project > Grupo de EPIC > EPIC > Feature > Story > Task)`
- `BackLogs: busca acha por titulo/ID e abre o caminho ate o item, sem abrir o resto`
- `BackLogs: Task ligada direto na Feature ou no EPIC aparece onde esta no servidor`
- `BackLogs: mover - Task vai em Story, Story em Feature, Feature em EPIC; desfazer volta`
- `BackLogs: mover no Projeto Local troca o pai e acerta o nivel dos filhos`
- `BackLogs: raiz inexistente no DevOps nao derruba os outros projetos`
- `BackLogs: ocultar encerrados mantem o pai encerrado de item aberto`
- `BackLogs: reabrir volta o que estava aberto; item excluido no servidor deixa o pai recolhido`
- `BackLogs: toda chave de texto usada existe em pt-BR e en-US` (inclui o `TfsSprintWindow.xaml.cs`)

Sonda contra o servidor real: `NXTestUnit backlog [id]` mostra as raízes pedidas, a resposta de cada
uma e a contagem pai > filho; o `id` opcional faz o papel da raiz do cronograma aberto.

## Construir e testar

`./build-community.ps1` compila Release e roda a suíte; `./run-community.ps1` só executa. Depois
de alterar, pare no build e deixe o usuário testar; release (`release-community-new-version.ps1`)
só quando pedido. Arquivo novo precisa de `git add` explícito (o release só commita rastreados).

## Fora da 1ª versão

- Arrastar para reordenar (StackRank no DevOps / ordem no GitProject) e criar filho pelo `+`.
- Fixar Postite a partir da linha.
- Destacar (piscar) Feature/EPIC no board — hoje eles filtram pela busca; só a Story pisca.
