// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Linq;

namespace NXProject.Services
{
    /// <summary>Um item do backlog na árvore da tela BackLogs.</summary>
    public sealed class NxBacklogNode
    {
        public TfsImportService.BacklogItem Item { get; init; } = null!;
        public NxBacklogNode? Parent { get; internal set; }
        public List<NxBacklogNode> Children { get; } = new();
        public bool Expanded { get; set; }
        /// <summary>Passou no filtro, por si ou porque um descendente passou (vira contexto).</summary>
        public bool Visible { get; internal set; } = true;
        /// <summary>O próprio item casou com a busca — a tela destaca só esses.</summary>
        public bool Match { get; internal set; }
        public bool HasVisibleChildren => Children.Any(c => c.Visible);
    }

    /// <summary>Recorte da tela: busca, ocultar encerrados e responsável.</summary>
    public sealed record NxBacklogFilter(string Text = "", bool HideClosed = false, string Person = "")
    {
        public bool IsEmpty => string.IsNullOrWhiteSpace(Text) && !HideClosed && string.IsNullOrWhiteSpace(Person);
    }

    /// <summary>
    /// O que a tela BackLogs deixou aberto, para reabrir igual enquanto o TaskBoard estiver
    /// aberto. Guarda IDs, não nós: a lista é relida do servidor a cada abertura, e item que
    /// sumiu (excluído, movido para fora do projeto) simplesmente não é encontrado — o pai dele
    /// volta recolhido, sem erro.
    /// </summary>
    public sealed class NxBacklogViewState
    {
        public HashSet<int> ExpandedIds { get; } = new();
        public NxBacklogFilter Filter { get; set; } = new();
        public int SelectedId { get; set; }
        public bool HasData { get; private set; }

        /// <summary>
        /// A última lista lida, para reabrir na hora enquanto a tela confere com o servidor. Só em
        /// memória: do disco, mostraria o backlog de ontem como se fosse o de agora.
        /// </summary>
        public List<TfsImportService.BacklogItem>? Items { get; private set; }
        public Dictionary<string, (string Color, string Icon)> TypeColors { get; private set; } = new();

        public void Keep(List<TfsImportService.BacklogItem> items, Dictionary<string, (string Color, string Icon)> typeColors)
        {
            Items = items;
            TypeColors = typeColors;
        }

        /// <summary>Descarta a lista (não o que estava aberto): a próxima abertura lê do servidor.</summary>
        public void Forget() => Items = null;

        public void Capture(IEnumerable<NxBacklogNode> roots, NxBacklogFilter filter, int selectedId)
        {
            ExpandedIds.Clear();
            foreach (var n in NxBacklogTree.All(roots))
                if (n.Expanded && n.Children.Count > 0) ExpandedIds.Add(n.Item.Id);
            Filter = filter;
            SelectedId = selectedId;
            HasData = true;
        }

        /// <summary>Reabre o que estava aberto; o resto fica recolhido.</summary>
        public void Restore(IEnumerable<NxBacklogNode> roots)
        {
            foreach (var n in NxBacklogTree.All(roots))
                n.Expanded = ExpandedIds.Contains(n.Item.Id) && n.Children.Count > 0;
        }
    }

    /// <summary>
    /// Pedido de mover um item para outro pai. Vai para a fila do TaskBoard, que é quem grava.
    /// <paramref name="BaseParentId"/> é o pai GRAVADO: voltar para ele cancela a pendência.
    /// Ids do board (<see cref="TfsImportService.BacklogItem.BoardId"/>).
    /// </summary>
    public sealed record NxBacklogMove(int Id, string Kind, int BaseParentId, int NewParentId);

    /// <summary>
    /// A árvore da tela BackLogs sem WPF: montar, filtrar e achatar nas linhas visíveis.
    ///
    /// Fica fora da tela porque a regra que importa ("achar um item sem perder onde ele mora")
    /// é toda daqui: o pai de um item encontrado continua aparecendo, mesmo encerrado ou de
    /// outra pessoa — sem ele, a linha achada não diz de que Story/Feature ela é.
    /// </summary>
    public static class NxBacklogTree
    {
        /// <summary>Monta a floresta a partir da lista achatada por profundidade (ordem do destino).</summary>
        public static List<NxBacklogNode> Build(IEnumerable<TfsImportService.BacklogItem> flat)
        {
            var roots = new List<NxBacklogNode>();
            var stack = new List<NxBacklogNode>();
            foreach (var it in flat ?? Array.Empty<TfsImportService.BacklogItem>())
            {
                var node = new NxBacklogNode { Item = it };
                var depth = Math.Min(Math.Max(0, it.Depth), stack.Count);
                if (depth == 0) roots.Add(node);
                else { node.Parent = stack[depth - 1]; node.Parent.Children.Add(node); }
                if (depth < stack.Count) stack.RemoveRange(depth, stack.Count - depth);
                stack.Add(node);
            }
            return roots;
        }

        /// <summary>
        /// Encerrado para o filtro. Removed entra junto: no backlog ele é ruído, nunca trabalho.
        /// </summary>
        public static bool IsClosed(string? state) =>
            TfsImportService.IsClosedStateName(state)
            || string.Equals(state?.Trim(), "Removed", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Aplica o recorte. Com busca ou responsável, abre o caminho até cada item que casou
        /// (é para isso que a tela existe); sem eles, a expansão é a que o usuário deixou.
        /// </summary>
        public static void Apply(IEnumerable<NxBacklogNode> roots, NxBacklogFilter filter)
        {
            var text = (filter.Text ?? "").Trim();
            var person = (filter.Person ?? "").Trim();
            foreach (var r in roots) Visit(r, ancestorMatched: false);

            bool Visit(NxBacklogNode n, bool ancestorMatched)
            {
                var it = n.Item;
                n.Match = text.Length > 0 && Matches(it, text);
                var byPerson = person.Length > 0
                    && string.Equals(it.AssignedTo?.Trim(), person, StringComparison.CurrentCultureIgnoreCase);
                var own = !(filter.HideClosed && IsClosed(it.State))
                          && (person.Length == 0 || byPerson)
                          && (text.Length == 0 || n.Match || ancestorMatched);

                var anyChild = false;
                foreach (var c in n.Children)
                    anyChild |= Visit(c, ancestorMatched || n.Match);

                n.Visible = own || anyChild;
                // Abre o pai de quem casou de verdade (busca ou pessoa). Filho visível só por
                // herdar a busca do pai NÃO abre ninguém: senão achar uma Feature abriria tudo.
                if ((text.Length > 0 || person.Length > 0) && n.Children.Any(c => c.Visible && Reveals(c)))
                    n.Expanded = true;
                return n.Visible;

                bool Reveals(NxBacklogNode c) =>
                    c.Match || (person.Length > 0 && text.Length == 0
                        && string.Equals(c.Item.AssignedTo?.Trim(), person, StringComparison.CurrentCultureIgnoreCase))
                    || c.Expanded;
            }
        }

        /// <summary>
        /// O "tipo do board" do item — Task, Story, Feature ou Epic —, que é o que o editor do
        /// TaskBoard entende. Null para o que o board não edita (Project e tipos próprios).
        /// Os nomes variam por processo (User Story, Product Backlog Item, Requirement): quem
        /// resolve são as mesmas regras do board.
        /// </summary>
        public static string? BoardKindOf(string? type)
        {
            if (string.Equals(type?.Trim(), "Task", StringComparison.OrdinalIgnoreCase)) return "Task";
            if (TfsImportService.IsStoryTypePublic(type)) return "Story";
            if (TfsImportService.IsBoardFeatureType(type)) return "Feature";
            if (TfsImportService.IsBoardEpicType(type)) return "Epic";
            return null;
        }

        /// <summary>O item pode ser marcado para mover? Só Feature, Story e Task.</summary>
        public static bool CanMove(TfsImportService.BacklogItem it)
            => BoardKindOf(it.Type) is "Task" or "Story" or "Feature";

        /// <summary>
        /// Dá para mover <paramref name="node"/> para baixo de <paramref name="target"/>? Task vai
        /// para Story, Story para Feature e Feature para EPIC, pela regra única da hierarquia
        /// (<see cref="NxLevelMap"/>) — que já sabe que o Grupo de EPIC só recebe EPIC. O pai atual
        /// não é destino. A Task responde aqui mesmo: o nível Task pode estar desligado no
        /// cronograma e a Task continua existindo no servidor, sob a Story.
        /// </summary>
        public static bool CanMoveTo(NxBacklogNode node, NxBacklogNode target)
        {
            if (node == target || node.Parent == target || !CanMove(node.Item)) return false;
            var kind = BoardKindOf(node.Item.Type)!;
            var alvo = BoardKindOf(target.Item.Type);
            if (kind == "Task") return alvo == "Story";
            return alvo != null && NxLevelMap.Current.ParentChildOk(
                Nome(target.Item.Type, alvo), Nome(node.Item.Type, kind), target.Item.EpicType, node.Item.EpicType);

            static string Nome(string? tipo, string kindDoBoard)
                => NxLevelMap.Current.LevelOf(tipo) != null ? tipo! : kindDoBoard;
        }

        /// <summary>
        /// Mostra os moves pendentes: cada item sai do pai gravado e aparece no fim do destino, com
        /// tudo o que tem abaixo. Destino fora da lista deixa o item onde está, para não sumir.
        /// </summary>
        public static void ApplyMoves(List<NxBacklogNode> roots, IReadOnlyDictionary<int, int> moves)
        {
            if (moves.Count == 0) return;
            var porId = new Dictionary<int, NxBacklogNode>();
            foreach (var n in All(roots).ToList()) porId.TryAdd(n.Item.BoardId, n);
            foreach (var (id, destino) in moves)
            {
                if (!porId.TryGetValue(id, out var node) || !porId.TryGetValue(destino, out var alvo)) continue;
                var ciclo = false;
                for (var p = alvo; p != null; p = p.Parent) ciclo |= p == node;
                if (ciclo || node.Parent == alvo) continue;
                if (node.Parent != null) node.Parent.Children.Remove(node); else roots.Remove(node);
                node.Parent = alvo;
                alvo.Children.Add(node);
            }
        }

        /// <summary>Busca: "#123" ou "123" acha pelo id; texto acha em título, tags e responsável.</summary>
        public static bool Matches(TfsImportService.BacklogItem it, string text)
        {
            var t = text.Trim();
            if (t.Length == 0) return false;
            var semCerquilha = t.TrimStart('#');
            if (int.TryParse(semCerquilha, out var id) && id == it.Id) return true;
            if (t.StartsWith("#")) return false; // "#123" é id, não texto
            return (it.Title ?? "").Contains(t, StringComparison.CurrentCultureIgnoreCase)
                || (it.Tags ?? "").Contains(t, StringComparison.CurrentCultureIgnoreCase)
                || (it.AssignedTo ?? "").Contains(t, StringComparison.CurrentCultureIgnoreCase);
        }

        /// <summary>As linhas que a tela mostra: visíveis, e só dentro de pai aberto.</summary>
        public static List<(NxBacklogNode Node, int Level)> Flatten(IEnumerable<NxBacklogNode> roots)
        {
            var rows = new List<(NxBacklogNode, int)>();
            void Walk(NxBacklogNode n, int level)
            {
                if (!n.Visible) return;
                rows.Add((n, level));
                if (n.Expanded)
                    foreach (var c in n.Children) Walk(c, level + 1);
            }
            foreach (var r in roots) Walk(r, 0);
            return rows;
        }

        /// <summary>Abre até o nível pedido (0 = só as raízes) e fecha o resto.</summary>
        public static void ExpandToLevel(IEnumerable<NxBacklogNode> roots, int level)
        {
            void Walk(NxBacklogNode n, int l)
            {
                n.Expanded = l < level;
                foreach (var c in n.Children) Walk(c, l + 1);
            }
            foreach (var r in roots) Walk(r, 0);
        }

        /// <summary>Todos os nós, em profundidade (para listas como a de responsáveis).</summary>
        public static IEnumerable<NxBacklogNode> All(IEnumerable<NxBacklogNode> roots)
        {
            foreach (var r in roots)
            {
                yield return r;
                foreach (var d in All(r.Children)) yield return d;
            }
        }
    }
}
