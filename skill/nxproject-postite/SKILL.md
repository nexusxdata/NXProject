---
name: nxproject-postite
description: Use ao mexer no Postite (Post-Task em inglês) do NXProject — o card de Task do TaskBoard fixado na área de trabalho do Windows — ou no 📌 do TaskBoard, no modo bandeja, na cor/selo por estado nos estados (colunas) do TaskBoard ou no aviso de NXProject já aberto (instância única). Diz o que existe, onde está e as regras que não podem ser quebradas.
---

# Postite / Post-Task

Card de Task do TaskBoard que vira uma nota na área de trabalho do Windows, fora do NXProject,
como um bilhete adesivo. Criado em dez/2026 (v1.2.0.30 em diante).

## Nome — regra fixa

- Português: **Postite**. Inglês: **Post-Task**. No código: prefixo `PostTask*`.
- **Nunca "Post-it"** (marca registrada da 3M): nem em tela, nem em texto, nem em comentário
  (o repositório é público).

## Onde está

| Peça | Arquivo |
|---|---|
| Dono das notas (fixar, retirar, restaurar, bandeja, ↻ ✎ 🎯 ↗) | `NXProject.Community/Views/PostTasks.cs` |
| A janela da nota (faixa, selo, cor, arrastar) | `NXProject.Community/Views/PostTaskWindow.cs` |
| Modelo e gravação (`PostTask`, `PostTaskContent`, `PostTaskStore`) | `NXProject.Shared/Services/PostTaskStore.cs` |
| Ícone perto do relógio (API do Windows, sem WinForms) | `NXProject.Community/Services/NxTrayIcon.cs` |
| 📌 do card e 📌 da barra do TaskBoard | `NXProject.Community/Views/TfsSprintWindow.xaml(.cs)` |
| Textos (chaves `PostTask_*`) | `NXProject.Community/Strings/Strings.pt-BR.xaml` e `Strings.en-US.xaml` |

Toda tela pede a nota a `PostTasks`; **nenhuma abre `PostTaskWindow` por conta própria** — senão o
mesmo card vira duas notas e a lista gravada deixa de bater com a tela.

## O que a nota faz

- Faixa de cima: pega `⋮⋮`, prioridade `P1..P9`, **selo do estado**, `#id` (clique copia) e os
  botões ↻ 📌 🎨 ✎ 🎯 ↗ ✕.
- Corpo: *Feature → Story* abreviados (EPIC e nomes inteiros na dica), título da Task,
  responsável, horas e data alvo (vermelha se atrasada).
- **Cor**: automática pelo estado (azul New, amarelo Active, verde Closed, cinza outros), que
  acompanha a Task; o 🎨 escolhe uma cor fixa (`PostTask.ColorChosen = true`) ou volta ao
  automático.
- ↻ relê do servidor pela fachada do destino; ✎ edita e grava a descrição **sem abrir o
  NXProject** (`INxBoardWriter.SaveDescriptionAsync`); 🎯 traz o NXProject e destaca o card no
  TaskBoard; ↗ abre no navegador; ✕ retira.
- Arrastar: pela faixa ou pelo corpo (mãozinha); botões, `#id` e barra de rolagem não arrastam.
- Projeto Local: a nota só se atualiza com o TaskBoard do cronograma aberto (↻ e ✎ desligados).

## TaskBoard

- 📌 do **card**: dois estados — solto fixa, pressionado (amarelo) retira. Acompanha por
  `PostTasks.Changed` quando a nota é retirada por outro caminho.
- 📌 da **barra** (antes do ⚙): ocultar/mostrar todos, desafixar todos, **Minimizar para a
  bandeja agora** e a opção permanente "NXProject na bandeja enquanto houver Postite". O mesmo
  menu aparece no botão direito do ícone da bandeja. Fica na barra por decisão do usuário (é
  novidade); 🎨 Cores e "Só a última sprint de cada pessoa" foram para dentro do ⚙ (v1.2.0.40).
- O 🎯 da nota (`FocusTaskAsync`) é o mesmo caminho do **Selecionar no TaskBoard** da tela
  BackLogs — ver a skill `nxproject-backlogs`. Mudar um muda o outro.
- **Estados (colunas) vêm do servidor, por destino e por tipo — nunca de lista fixa:**
  - DevOps: `workitemtypes/Task/states` para a Task e `workitemtypes/<tipo da Story>/states`
    para a Story, a cada carga, sem os da categoria Removed (`SprintBoard.States` /
    `SprintBoard.StoryStates`).
  - GitProject: opções do campo Status do projeto, que valem para Task e Story.
  - Quem oferece estado à Story usa `SprintBoard.StoryStateOptions()`.

## NXProject já aberto (v1.2.0.39)

- Abrir o NXProject com outro já rodando (por exemplo escondido na bandeja) pergunta
  **Mostrar o aberto** (padrão; fechar pelo X também) ou **Abrir outro NXProject**.
- `NXProject.Community/Services/NxSingleInstance.cs`: evento nomeado
  `Local\NXProject.Community.ShowApp.<usuário>`. O primeiro processo escuta e chama
  `PostTasks.RestoreFromTray()`; o segundo, se escolher mostrar, sinaliza
  (`AllowSetForegroundWindow`) e sai.
- A cópia aberta como "outro" fica `NxSingleInstance.IsSecondary`: **não restaura nem fixa
  Postites** (as notas pertencem ao primeiro processo, senão duplicam e a gravação se atropela).
- `RestoreFromTray()` é o único caminho de volta da bandeja (clique no ícone, menu, 🎯 e o sinal
  acima); janela maximizada volta maximizada (`SystemCommands.RestoreWindow`).

## Regras que já custaram defeito

- **Dado de pessoa fica local e cifrado**: notas em
  `%LOCALAPPDATA%\NXProject.Community\desk-notes.dat` (DPAPI); preferências (oculto, bandeja) em
  `posttask-settings.json`.
- Janela da nota **sem Owner** de propósito (com dono, ela some ao minimizar o NXProject). Por isso,
  ao fechar a última janela principal, `PostTasks.CloseAllForShutdown()` fecha as notas **sem
  desafixar** — senão o processo fica vivo só por causa delas.
- Fechar pelo ✕/📌 = desafixar (não volta na próxima abertura); fechar porque o app saiu = não.
- Bandeja: só esconder o app se o Windows **aceitou** o ícone (`NxTrayIcon.IsShown`); sem ícone
  não há caminho de volta. No Windows 11 o ícone novo costuma ir para a seta `^` do relógio.
- Um destino = uma fachada (`NxBoardSources`, `NxBoardWriters`, `NxBackendCapabilities`): nada de
  `if` por nome de servidor na nota.
- Toda chave `PostTask_*` usada precisa existir nos dois idiomas — o teste cobra.

## Testes (NXTestUnit)

- `Postite: grava cifrado ... um item = uma nota; preferencias sobrevivem`
- `Postite: posicao fora da tela volta para a area visivel`
- `Postite: Feature/Story abreviadas nos primeiros nomes; nota antiga sem Feature/EPIC abre`
- `Postite: toda chave de texto usada existe em pt-BR e en-US`
- `TaskBoard DevOps: estados da Task e da Story vem do processo, nao de lista fixa` (DevOps falso
  via `TfsImportService.UseHttpForTests`)
- `TaskBoard GitProject: estados da Task e da Story vem do Status do projeto`

Sonda contra o servidor real: `NXTestUnit board "<sprint>"` imprime as colunas da Task e da Story.

## Construir e testar

`./build-community.ps1` compila Release e roda a suíte; `./run-community.ps1` só executa. Depois
de alterar, pare no build e deixe o usuário testar; release (`release-community-new-version.ps1`)
só quando pedido.

## Pendências conhecidas

- "Verificar atualização" com Postite aberto: relato de que não atualiza; causa não confirmada
  (suspeita: caixa de diálogo aberta atrás da nota, que é sempre na frente).
- Estado novo criado no servidor aparece como coluna, mas o "significado" (em andamento/fechado),
  a ordem e a cor ainda saem de uma tabela de nomes comum aos destinos; o certo é cada fachada
  informar (DevOps tem a categoria do estado).
