// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NXProject.Community.Services;
using NXProject.Services;

namespace NXProject.Views
{
    /// <summary>
    /// BackLogs: a hierarquia inteira (Project → Epic → Feature → Story → Task) em lista com
    /// colunas, aberta pelo botão do TaskBoard, no destino que o TaskBoard está usando.
    ///
    /// Existe porque o board por estado fica difícil de ler com muita Task aberta: aqui o item é
    /// achado pelo lugar onde mora. É uma tela SEPARADA de propósito — o Backlog antigo da tela
    /// principal e as telas do cronograma seguem como estão; o que puder ser comum se decide depois.
    ///
    /// Não grava nada por conta própria: editar e mover entram na fila do TaskBoard, e o "Salvar"
    /// daqui aciona a gravação DELE (a fila é uma só).
    /// A leitura vem da fachada (<see cref="INxBoardSource.BuildBacklogAsync"/>) e a
    /// regra da árvore de <see cref="NxBacklogTree"/>; esta classe só desenha.
    /// </summary>
    public partial class BacklogsWindow : Window
    {
        private readonly INxBoardSource _source;
        private readonly TfsConnectionOptions _options;
        private readonly NXProject.Models.Project? _openProject;
        private readonly int _openRootId;
        private readonly IReadOnlySet<int> _scheduleIds;
        private readonly bool _scheduleIsThisBackend;
        private readonly Action<int>? _openInSchedule;
        private readonly Func<TfsImportService.BacklogItem, string, Task>? _showOnBoard;
        private readonly Func<string, Brush> _stateBrush;
        private readonly Func<TfsImportService.BacklogItem, string, Task>? _edit;

        private readonly Func<IReadOnlyDictionary<int, int>>? _pendingMoves;
        private readonly Func<IReadOnlyList<NxBacklogMove>, bool>? _move;
        private readonly Func<IReadOnlyCollection<int>, bool>? _undoMove;
        private readonly Func<int>? _pendingCount;
        private readonly Func<Task<bool>>? _save;
        private readonly Func<int, string?>? _pendingState;
        private bool _saving;

        /// <summary>A lista como veio do destino; a árvore é ela mais os moves pendentes.</summary>
        private List<TfsImportService.BacklogItem> _items = new();
        /// <summary>Pai GRAVADO de cada item (ids do board), antes dos moves pendentes.</summary>
        private Dictionary<int, int> _savedParents = new();
        private Dictionary<int, int> _moves = new();
        /// <summary>Itens marcados para mover (ids do board), na ordem em que foram marcados.</summary>
        private readonly List<int> _marked = new();
        private string _countText = "";

        private List<NxBacklogNode> _roots = new();
        private Dictionary<int, NxBacklogNode> _byId = new();
        private Dictionary<string, (string Color, string Icon)> _typeColors = new();
        private readonly ObservableCollection<Row> _rows = new();
        private readonly DispatcherTimer _searchDelay;
        private bool _loading;
        /// <summary>Pediram para reler do servidor durante uma leitura: ela já pode estar velha.</summary>
        private bool _rereadPending;
        /// <summary>A leitura em curso é só a conferência da lista guardada, que já está na tela.</summary>
        private bool _checkingInBackground;
        private bool _closed;
        /// <summary>Aviso ao lado da contagem: conferindo com o servidor, ou lista desatualizada.</summary>
        private string _loadNote = "";
        /// <summary>Memória do TaskBoard: o que estava aberto da última vez (vive enquanto ele vive).</summary>
        private readonly NxBacklogViewState _view;
        /// <summary>Primeira carga desta janela: é nela que a seleção guardada é devolvida.</summary>
        private bool _restoreSelection;

        public BacklogsWindow(INxBoardSource source, TfsConnectionOptions options,
            NXProject.Models.Project? openProject, int openRootId,
            IReadOnlySet<int>? scheduleIds, Action<int>? openInSchedule,
            Func<TfsImportService.BacklogItem, string, Task>? showOnBoard, Func<string, Brush> stateBrush, string targetName,
            Func<TfsImportService.BacklogItem, string, Task>? edit = null,
            NxBacklogViewState? viewState = null,
            Func<IReadOnlyDictionary<int, int>>? pendingMoves = null,
            Func<IReadOnlyList<NxBacklogMove>, bool>? move = null,
            Func<IReadOnlyCollection<int>, bool>? undoMove = null,
            Func<int>? pendingCount = null,
            Func<Task<bool>>? save = null,
            Func<int, string?>? pendingState = null)
        {
            InitializeComponent();
            _source = source;
            _options = options;
            _openProject = openProject;
            _openRootId = openRootId;
            _scheduleIds = scheduleIds ?? new HashSet<int>();
            // Os ids do cronograma só batem com os do destino do próprio cronograma: o 45 do
            // GitHub não é o 45 do DevOps.
            _scheduleIsThisBackend = openProject != null
                && NxProjectBackend.Of(openProject, options) == NxProjectBackend.Normalize(source.Kind);
            _openInSchedule = openInSchedule;
            _showOnBoard = showOnBoard;
            _stateBrush = stateBrush;
            _edit = edit;
            _pendingMoves = pendingMoves;
            _move = move;
            _undoMove = undoMove;
            _pendingCount = pendingCount;
            _save = save;
            _pendingState = pendingState;
            if (_save == null) SaveBtn.Visibility = Visibility.Collapsed;
            PendingCountChanged();
            _view = viewState ?? new NxBacklogViewState();
            Title = AppStrings.Get("Backlogs_Title") + " — " + targetName;
            Rows.ItemsSource = _rows;

            // A busca espera a digitação parar: refiltrar milhares de linhas a cada tecla trava.
            _searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); ApplyFilter(); };

            // Reaberta com o TaskBoard ainda aberto: volta a busca e os filtros de antes. O
            // TextChanged da busca arma o timer — parado aqui, porque a carga já filtra.
            if (_view.HasData)
            {
                SearchBox.Text = _view.Filter.Text ?? "";
                _searchDelay.Stop();
                HideClosedCheck.IsChecked = _view.Filter.HideClosed;
                _restoreSelection = true;
            }
            Closing += (_, _) => _view.Capture(_roots, CurrentFilter(), (Rows.SelectedItem as Row)?.Node.Item.Id ?? 0);

            Closed += (_, _) => _closed = true;

            Loaded += async (_, _) =>
            {
                // Aberta antes neste TaskBoard: mostra já a lista guardada e confere por trás.
                if (_view.Items is { } guardados)
                {
                    var relogio = Stopwatch.StartNew();
                    Show(guardados, _view.TypeColors);
                    LogPerf("BackLogs.ListaGuardada", relogio, guardados.Count);
                }
                await LoadAsync();
            };
        }

        // ── Carga ────────────────────────────────────────────────────────────

        private async Task LoadAsync(bool reread = false)
        {
            if (_loading)
            {
                if (reread) { _rereadPending = true; _checkingInBackground = false; }
                return;
            }
            _loading = true;
            var relogio = Stopwatch.StartNew();
            TfsImportService.LoadTrace.Reset();
            RefreshBtn.IsEnabled = false;
            ShowBusy();
            var haLista = _items.Count > 0;
            _checkingInBackground = haLista && !reread;
            _loadNote = haLista ? AppStrings.Get("Backlogs_Updating") : "";
            if (haLista) UpdateStatus();
            else StatusText.Text = AppStrings.Get("Backlogs_Loading");
            try
            {
                List<TfsImportService.BacklogItem> items;
                Dictionary<string, (string Color, string Icon)> cores;
                do
                {
                    // GitProject guarda o projeto em memória: reler é buscar de novo.
                    if (reread || _rereadPending) (_source as GitProjectBoardSource)?.Invalidate();
                    _rereadPending = false;

                    var roots = await NxBacklogScope.ResolveRootsAsync(_options, _source, _openProject, _openRootId);
                    // Projeto Local não tem raiz de servidor: o backlog é o próprio cronograma.
                    if (roots.Count == 0 && !_source.Capabilities.RequiresOpenSchedule)
                    {
                        _view.Forget();
                        _loadNote = "";
                        if (_closed) return;
                        _items = new();
                        _roots = new();
                        _byId = new();
                        _rows.Clear();
                        StatusText.Text = "";
                        MessageBox.Show(this, AppStrings.Get("Backlogs_NoRoot"), "NXProject",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    var colorsTask = _source.TypeColorsAsync();
                    items = await _source.BuildBacklogAsync(roots);
                    try { cores = await colorsTask; } catch { cores = _typeColors; }
                } while (_rereadPending);

                _view.Keep(items, cores);
                var servidor = $"servidor {relogio.ElapsedMilliseconds} ms: {TfsImportService.LoadTrace.Dump()}";
                TfsImportService.LoadTrace.Reset();
                _loadNote = "";
                if (_closed) return;
                // Nada mudou no servidor: não redesenha, para não mexer na tela de quem já usa.
                var igual = haLista && items.SequenceEqual(_items)
                    && cores.Count == _typeColors.Count && !cores.Except(_typeColors).Any();
                var redesenha = !igual || !SameMoves();
                if (redesenha) Show(items, cores);
                else { UpdateStatus(); PendingStatesChanged(); }
                LogPerf("BackLogs.Load", relogio, items.Count, (redesenha ? "redesenhou | " : "nada mudou | ") + servidor);
            }
            catch (Exception ex)
            {
                if (_closed) return;
                // Com a lista na tela, a falha vira aviso: ela continua útil, mas pode estar velha.
                _loadNote = _items.Count > 0 ? AppStrings.Get("Backlogs_Stale") : "";
                if (_items.Count > 0) UpdateStatus(); else StatusText.Text = "";
                if (_checkingInBackground) StatusText.ToolTip = ex.Message;
                else MessageBox.Show(this, AppStrings.Get("Backlogs_Error", ex.Message), "NXProject",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _loading = false;
                _checkingInBackground = false;
                RefreshBtn.IsEnabled = true;
                ShowBusy();
            }
        }

        /// <summary>Barra de progresso: lendo ou gravando (as duas se sobrepõem no fim do Salvar).</summary>
        private void ShowBusy()
        {
            var ocupado = _loading || _saving;
            LoadBar.Visibility = ocupado ? Visibility.Visible : Visibility.Hidden;
            LoadBar.IsIndeterminate = ocupado; // escondida, a animação ligada ainda gastaria CPU
        }

        /// <summary>A fila do TaskBoard mudou de tamanho: o botão mostra o total DELA, como lá.</summary>
        public void PendingCountChanged()
        {
            var n = _pendingCount?.Invoke() ?? 0;
            SaveBtn.IsEnabled = n > 0 && !_saving;
            SaveBtn.Content = n > 0 ? AppStrings.Get("Sprint_UpdateTfsN", n.ToString()) : AppStrings.Get("Sprint_UpdateTfs");
        }

        private async void OnSaveClick(object sender, RoutedEventArgs e)
        {
            if (_save == null || _saving) return;
            _saving = true;
            PendingCountChanged();
            ShowBusy();
            try
            {
                var gravou = await _save();
                if (_closed) return;
                if (!gravou) BoardBusy();
                // O resultado é mostrado pelo TaskBoard, que vem para a frente com ele.
                else Activate();
            }
            catch (Exception ex)
            {
                if (!_closed) MessageBox.Show(this, ex.Message, "NXProject", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _saving = false;
                PendingCountChanged();
                ShowBusy();
            }
        }

        /// <summary>
        /// Tempo até a lista estar DESENHADA (Background roda depois do layout), no mesmo log do
        /// TaskBoard. Só grava com NXPROJECT_LOADPERF=1.
        /// </summary>
        private void LogPerf(string etapa, Stopwatch relogio, int itens, string detalhe = "")
            => Dispatcher.BeginInvoke(() => TfsSprintWindow.AppendLoadPerf(
                $"{DateTime.Now:HH:mm:ss} {etapa}: {relogio.ElapsedMilliseconds} ms ({itens} itens) {detalhe}"),
                DispatcherPriority.Background);

        /// <summary>Põe a lista na tela, mantendo aberto, selecionado e rolado o que já estava.</summary>
        private void Show(List<TfsImportService.BacklogItem> items, Dictionary<string, (string Color, string Icon)> cores)
        {
            var jaTinhaLista = _roots.Count > 0;
            var scroll = jaTinhaLista ? FindScroll(Rows) : null;
            var pos = scroll?.VerticalOffset ?? 0;
            if (jaTinhaLista)
                _view.Capture(_roots, CurrentFilter(), (Rows.SelectedItem as Row)?.Node.Item.Id ?? 0);

            StatusText.ToolTip = null;
            _typeColors = cores;
            _items = items;
            BuildTree();
            var existentes = items.Select(i => i.BoardId).ToHashSet();
            _marked.RemoveAll(id => !existentes.Contains(id));
            // Abre recolhido: só os projetos. Com muito item, a lista aberta vira a mesma
            // confusão do board que esta tela existe para evitar; a busca abre o caminho.
            // Já aberta antes (com este TaskBoard): reabre o que estava aberto — o que foi
            // excluído no servidor não é achado, e o pai dele volta recolhido.
            if (_view.HasData) _view.Restore(_roots);
            else NxBacklogTree.ExpandToLevel(_roots, 0);

            FillPeople(items);
            HideEmptyColumns(items);
            ApplyFilter(jumpToFirst: !jaTinhaLista);
            SelectRemembered();
            if (scroll != null)
                Dispatcher.BeginInvoke(() => scroll.ScrollToVerticalOffset(pos), DispatcherPriority.Loaded);
            WarmUpContextMenu();
        }

        /// <summary>Os moves desenhados na árvore ainda são os da fila do TaskBoard.</summary>
        private bool SameMoves()
        {
            var agora = _pendingMoves?.Invoke();
            return agora == null || agora.Count == _moves.Count
                && agora.All(kv => _moves.TryGetValue(kv.Key, out var v) && v == kv.Value);
        }

        /// <summary>Monta a árvore do servidor e põe por cima os moves que esperam o "Atualizar".</summary>
        private void BuildTree()
        {
            _roots = NxBacklogTree.Build(_items);
            _savedParents = new();
            foreach (var n in NxBacklogTree.All(_roots))
                _savedParents.TryAdd(n.Item.BoardId, n.Parent?.Item.BoardId ?? 0);
            _moves = _pendingMoves?.Invoke().ToDictionary(kv => kv.Key, kv => kv.Value) ?? new();
            NxBacklogTree.ApplyMoves(_roots, _moves);
            _byId = new Dictionary<int, NxBacklogNode>();
            foreach (var n in NxBacklogTree.All(_roots)) _byId.TryAdd(n.Item.Id, n);
        }

        /// <summary>
        /// A fila do TaskBoard mudou (aqui, no card ou no Reverter): redesenha a árvore com os
        /// moves atuais, sem ir ao servidor e sem tirar a pessoa do lugar onde ela está.
        /// </summary>
        public void PendingMovesChanged()
        {
            // Relendo depois de gravar, a árvore na tela é a de antes: espera a nova. Na conferência
            // de fundo, não — a pessoa já está usando a lista e o move dela tem de aparecer.
            if ((_loading && !_checkingInBackground) || _items.Count == 0 || _pendingMoves == null || SameMoves()) return;

            var antes = _moves;
            var scroll = FindScroll(Rows);
            var pos = scroll?.VerticalOffset ?? 0;
            var selecionado = (Rows.SelectedItem as Row)?.Node.Item.Id ?? 0;
            _view.Capture(_roots, CurrentFilter(), selecionado);
            BuildTree();
            _view.Restore(_roots);
            // Abre o destino: mover para um pai fechado pareceria que o item sumiu.
            foreach (var n in NxBacklogTree.All(_roots))
                if (n.Parent != null && _moves.TryGetValue(n.Item.BoardId, out var d)
                    && (!antes.TryGetValue(n.Item.BoardId, out var a) || a != d)) n.Parent.Expanded = true;
            ApplyFilter(jumpToFirst: false);
            Rows.SelectedItem = _rows.FirstOrDefault(r => r.Node.Item.Id == selecionado);
            Dispatcher.BeginInvoke(() => scroll?.ScrollToVerticalOffset(pos), DispatcherPriority.Loaded);
        }

        private static ScrollViewer? FindScroll(DependencyObject root)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                // O cabeçalho do GridView tem o ScrollViewer dele; o das linhas é o de fora.
                if (c is ScrollViewer s) return s;
                if (FindScroll(c) is { } achado) return achado;
            }
            return null;
        }

        /// <summary>Relê do destino, descartando o que ele guarda em memória.</summary>
        public Task ReloadFromServerAsync() => LoadAsync(reread: true);

        private void FillPeople(List<TfsImportService.BacklogItem> items)
        {
            var atual = PersonCombo.SelectedItem as string
                ?? (_view.HasData && !string.IsNullOrWhiteSpace(_view.Filter.Person) ? _view.Filter.Person : null);
            PersonCombo.SelectionChanged -= OnFilterChanged;
            PersonCombo.Items.Clear();
            PersonCombo.Items.Add(AppStrings.Get("Backlogs_PersonAll"));
            foreach (var p in items.Select(i => i.AssignedTo?.Trim() ?? "").Where(p => p.Length > 0)
                         .Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(p => p, StringComparer.CurrentCultureIgnoreCase))
                PersonCombo.Items.Add(p);
            PersonCombo.SelectedItem = atual != null && PersonCombo.Items.Contains(atual) ? atual : PersonCombo.Items[0];
            PersonCombo.SelectionChanged += OnFilterChanged;
        }

        /// <summary>
        /// Coluna sem nenhum valor some. É pelo DADO, não pelo nome do destino: o GitHub não tem
        /// data de ativação, e o Projeto Local não tem sprint quando o cronograma não usa.
        /// </summary>
        private void HideEmptyColumns(List<TfsImportService.BacklogItem> items)
        {
            void Show(GridViewColumn col, bool any)
            {
                var has = Grid.Columns.Contains(col);
                if (any && !has)
                {
                    // Volta na posição original (a ordem do XAML), não no fim.
                    var ordem = new[] { ColTitle, ColId, ColType, ColState, ColOwner, ColEffort, ColCurrent,
                                        ColSprint, ColTags, ColActivated, ColParent, ColActions };
                    var idx = ordem.TakeWhile(c => c != col).Count(c => Grid.Columns.Contains(c));
                    Grid.Columns.Insert(idx, col);
                }
                else if (!any && has) Grid.Columns.Remove(col);
            }
            Show(ColEffort, items.Any(i => !string.IsNullOrWhiteSpace(i.Effort)));
            Show(ColCurrent, items.Any(i => !string.IsNullOrWhiteSpace(i.CompletedHours)));
            Show(ColSprint, items.Any(i => !string.IsNullOrWhiteSpace(i.Iteration)));
            Show(ColTags, items.Any(i => !string.IsNullOrWhiteSpace(i.Tags)));
            Show(ColActivated, items.Any(i => i.ActivatedDate != null));
            Show(ColOwner, items.Any(i => !string.IsNullOrWhiteSpace(i.AssignedTo)));
        }

        // ── Filtro e linhas ──────────────────────────────────────────────────

        private NxBacklogFilter CurrentFilter() => new(
            SearchBox.Text ?? "",
            HideClosedCheck.IsChecked == true,
            PersonCombo.SelectedIndex > 0 ? PersonCombo.SelectedItem as string ?? "" : "");

        private void ApplyFilter(bool jumpToFirst = true)
        {
            var filtro = CurrentFilter();
            NxBacklogTree.Apply(_roots, filtro);
            RebuildRows();
            var total = _byId.Count;
            var achados = string.IsNullOrWhiteSpace(filtro.Text) ? -1
                : NxBacklogTree.All(_roots).Count(n => n.Match && n.Visible);
            _countText = achados >= 0
                ? AppStrings.Get("Backlogs_CountFound", total.ToString(), achados.ToString())
                : AppStrings.Get("Backlogs_Count", total.ToString(),
                    NxBacklogTree.All(_roots).Count(n => n.Visible).ToString());
            UpdateStatus();
            // Achou: leva até o primeiro, que é o que a pessoa procurava.
            if (jumpToFirst && achados > 0 && _rows.FirstOrDefault(r => r.Node.Match) is { } primeiro)
            {
                Rows.SelectedItem = primeiro;
                Rows.ScrollIntoView(primeiro);
            }
        }

        /// <summary>Com algo marcado, a barra diz o próximo passo; com move na fila, que falta gravar.</summary>
        private void UpdateStatus()
        {
            StatusText.Text = _marked.Count > 0
                ? AppStrings.Get("Backlogs_MoveMarkedCount", _marked.Count.ToString())
                : _moves.Count > 0
                    ? _countText + " · " + AppStrings.Get("Backlogs_MovePendingCount", _moves.Count.ToString())
                    : _countText;
            if (_loadNote.Length > 0) StatusText.Text += " · " + _loadNote;
        }

        /// <summary>Devolve a linha que estava selecionada (se o item ainda existe e está à vista).</summary>
        private void SelectRemembered()
        {
            var id = _view.SelectedId;
            if (id <= 0) return;
            if (!_restoreSelection && Rows.SelectedItem != null) return;
            _restoreSelection = false;
            if (_rows.FirstOrDefault(r => r.Node.Item.Id == id) is { } row)
            {
                Rows.SelectedItem = row;
                Rows.ScrollIntoView(row);
            }
        }

        private void RebuildRows()
        {
            _rows.Clear();
            foreach (var (node, level) in NxBacklogTree.Flatten(_roots))
                _rows.Add(NewRow(node, level));
        }

        /// <summary>
        /// Abre/fecha uma linha sem refazer a lista: refazer perde a posição da rolagem, e numa
        /// árvore grande a pessoa se perde justo onde estava procurando.
        /// </summary>
        private void Toggle(Row row)
        {
            var idx = _rows.IndexOf(row);
            if (idx < 0 || !row.Node.HasVisibleChildren) return;
            row.Node.Expanded = !row.Node.Expanded;
            row.Refresh();
            if (row.Node.Expanded)
            {
                var pos = idx + 1;
                foreach (var (node, level) in NxBacklogTree.Flatten(row.Node.Children.Where(c => c.Visible)))
                    _rows.Insert(pos++, NewRow(node, row.Level + 1 + level));
            }
            else
            {
                while (idx + 1 < _rows.Count && _rows[idx + 1].Level > row.Level)
                    _rows.RemoveAt(idx + 1);
            }
        }

        private Row NewRow(NxBacklogNode node, int level)
        {
            var it = node.Item;
            var pai = node.Parent?.Item ?? (it.ParentId is int pid && _byId.TryGetValue(pid, out var pn) ? pn.Item : null);
            var row = new Row(node, level)
            {
                Icon = TypeIcons.Geometry(it.Type, IconIdOf(it.Type)),
                IconBrush = TypeBrush(it.Type),
                ParentTitle = pai?.Title ?? "",
                ParentIcon = pai == null ? null : TypeIcons.Geometry(pai.Type, IconIdOf(pai.Type)),
                ParentIconBrush = pai == null ? Brushes.Transparent : TypeBrush(pai.Type),
                // ✎ onde o destino edita e o board sabe o que é o item (Project não é editado lá).
                EditVisibility = _edit != null && _source.Capabilities.EditItem && NxBacklogTree.BoardKindOf(it.Type) != null
                    ? Visibility.Visible : Visibility.Collapsed,
                BrowserVisibility = _source.Capabilities.OpenInBrowser ? Visibility.Visible : Visibility.Collapsed,
                // 🎯 em tudo o que o board conhece (Task, Story, Feature, EPIC); Project não.
                BoardVisibility = _showOnBoard != null && NxBacklogTree.BoardKindOf(it.Type) != null
                    ? Visibility.Visible : Visibility.Collapsed,
                ScheduleVisibility = _openInSchedule != null && _scheduleIsThisBackend && _scheduleIds.Contains(it.Id)
                    ? Visibility.Visible : Visibility.Collapsed
            };
            ShowMoveState(row);
            ShowState(row);
            return row;
        }

        /// <summary>Trocaram (ou reverteram) um estado na fila: acerta as linhas, sem refazer a lista.</summary>
        public void PendingStatesChanged()
        {
            foreach (var r in _rows) ShowState(r);
        }

        /// <summary>Estado da linha: o que está na fila, em laranja como no TaskBoard, ou o do servidor.</summary>
        private void ShowState(Row row)
        {
            var pendente = _pendingState?.Invoke(row.Node.Item.BoardId);
            var estado = pendente ?? row.Node.Item.State ?? "";
            row.SetState(estado, _stateBrush(estado), pendente != null ? MovedBrush : SystemColors.ControlTextBrush,
                pendente != null ? AppStrings.Get("Backlogs_StatePending", row.Node.Item.State ?? "") : null);
        }

        // ── Marcar e mover ───────────────────────────────────────────────────

        private static readonly Brush MarkedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7A, 0x3D, 0xB8)));
        private static readonly Brush MovedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC0, 0x6A, 0x00)));

        /// <summary>Selo da linha, nas cores do TaskBoard: roxo = marcado, laranja = movido e não gravado.</summary>
        private void ShowMoveState(Row row)
        {
            var id = row.Node.Item.BoardId;
            if (_marked.Contains(id)) row.SetMove(AppStrings.Get("Backlogs_MoveMarkedTag") + "  ", MarkedBrush);
            else if (_moves.ContainsKey(id)) row.SetMove(AppStrings.Get("Backlogs_MovedTag") + "  ", MovedBrush);
            else row.SetMove("", Brushes.Transparent);
        }

        private void MarksChanged()
        {
            foreach (var r in _rows) ShowMoveState(r);
            UpdateStatus();
        }

        /// <summary>Nome curto para o menu. "_" dobrado: sozinho, o WPF o toma por tecla de atalho.</summary>
        private static string MenuName(TfsImportService.BacklogItem it)
        {
            var t = it.Title ?? "";
            return ($"#{it.Id} " + (t.Length > 60 ? t[..60] + "…" : t)).Replace("_", "__");
        }

        /// <summary>
        /// Marcar, mover para cá e desfazer. Marca-se aqui e escolhe-se o destino no menu DELE: o
        /// destino costuma estar longe na lista, e arrastar não alcança.
        /// </summary>
        private void AddMoveItems(ContextMenu menu, Row row)
        {
            if (_move == null) return;
            void Item(string text, Action run)
            {
                var mi = new MenuItem { Header = text };
                mi.Click += (_, _) => run();
                menu.Items.Add(mi);
            }
            var alvo = row.Node;
            var id = alvo.Item.BoardId;

            // O "mover para cá" vai no topo: é a ação do momento.
            var marcados = NxBacklogTree.All(_roots).Where(n => _marked.Contains(n.Item.BoardId)).ToList();
            var cabem = marcados.Where(n => NxBacklogTree.CanMoveTo(n, alvo)).ToList();
            if (cabem.Count > 0)
                Item("📥  " + (cabem.Count == 1
                        ? AppStrings.Get("Backlogs_MoveHere", MenuName(cabem[0].Item))
                        : AppStrings.Get("Backlogs_MoveHereMany", cabem.Count.ToString())),
                    () => MoveTo(cabem, alvo));
            else if (marcados.Count > 0 && !marcados.Contains(alvo))
                menu.Items.Add(new MenuItem { Header = AppStrings.Get("Backlogs_MoveNotHere"), IsEnabled = false });

            if (NxBacklogTree.CanMove(alvo.Item) && id > 0)
            {
                if (_marked.Contains(id))
                    Item("✂  " + AppStrings.Get("Backlogs_MoveUnmark"), () => { _marked.Remove(id); MarksChanged(); });
                else
                    Item("✂  " + (_marked.Count == 0 ? AppStrings.Get("Backlogs_MoveMark")
                            : AppStrings.Get("Backlogs_MoveMarkMore", _marked.Count.ToString())),
                        () => { _marked.Add(id); MarksChanged(); });
            }
            if (_marked.Count > 0)
                Item(AppStrings.Get("Backlogs_MoveCancelAll", _marked.Count.ToString()),
                    () => { _marked.Clear(); MarksChanged(); });

            // Desfazer: no próprio item movido ou no lugar para onde ele foi.
            if (_moves.ContainsKey(id))
                Item("↩  " + AppStrings.Get("Backlogs_MoveUndo"), () => UndoMove(new[] { id }));
            var chegaram = alvo.Children.Select(c => c.Item.BoardId).Where(_moves.ContainsKey).ToList();
            if (chegaram.Count > 0)
                Item("↩  " + AppStrings.Get("Backlogs_MoveUndoHere", chegaram.Count.ToString()), () => UndoMove(chegaram));
        }

        private void MoveTo(List<NxBacklogNode> nodes, NxBacklogNode alvo)
        {
            var pedidos = nodes.Select(n => new NxBacklogMove(n.Item.BoardId, NxBacklogTree.BoardKindOf(n.Item.Type)!,
                _savedParents.TryGetValue(n.Item.BoardId, out var p) ? p : 0, alvo.Item.BoardId)).ToList();
            // Desmarca ANTES: o board avisa a mudança da fila na hora, e as linhas já nascem certas.
            var marcadosAntes = _marked.ToList();
            _marked.RemoveAll(id => pedidos.Any(p => p.Id == id));
            if (_move!(pedidos)) { MarksChanged(); return; }
            _marked.Clear();
            _marked.AddRange(marcadosAntes);
            BoardBusy();
        }

        private void UndoMove(IReadOnlyCollection<int> ids)
        {
            if (_undoMove != null && !_undoMove(ids)) BoardBusy();
        }

        private void BoardBusy() => MessageBox.Show(this, AppStrings.Get("Backlogs_MoveBusy"), "NXProject",
            MessageBoxButton.OK, MessageBoxImage.Information);

        private string IconIdOf(string type)
            => _typeColors.TryGetValue(type ?? "", out var c) ? c.Icon ?? "" : "";

        /// <summary>Cor do tipo vinda do destino (o DevOps define); sem ela, a cor de fábrica do DevOps.</summary>
        private Brush TypeBrush(string type)
        {
            if (_typeColors.TryGetValue(type ?? "", out var c) && !string.IsNullOrWhiteSpace(c.Color))
            {
                try
                {
                    var hex = c.Color.Trim();
                    if (!hex.StartsWith("#")) hex = "#" + hex;
                    var b = (Brush)new BrushConverter().ConvertFromString(hex)!;
                    b.Freeze();
                    return b;
                }
                catch { /* cor inválida: usa a de fábrica */ }
            }
            return TypeIcons.DefaultBrush(type);
        }

        // ── Eventos ──────────────────────────────────────────────────────────

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            await ReloadFromServerAsync();
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            _searchDelay.Stop();
            _searchDelay.Start();
        }

        private void OnFilterChanged(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) ApplyFilter();
        }

        private void OnExpandAllClick(object sender, RoutedEventArgs e)
        {
            NxBacklogTree.ExpandToLevel(_roots, int.MaxValue);
            RebuildRows();
        }

        private void OnCollapseAllClick(object sender, RoutedEventArgs e)
        {
            NxBacklogTree.ExpandToLevel(_roots, 0);
            RebuildRows();
        }

        private static Row? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as Row;

        private void OnToggleClick(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) Toggle(row);
            e.Handled = true;
        }

        /// <summary>Duplo clique: na Task leva ao card no board; nos demais, abre/fecha.</summary>
        private async void OnRowDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if ((sender as ListViewItem)?.DataContext is not Row row) return;
            e.Handled = true;
            // Só a Task vai direto: nos níveis acima o duplo clique é o abrir/fechar da árvore.
            if (TypeIcons.IsTask(row.Node.Item.Type) && row.BoardVisibility == Visibility.Visible) await ShowOnBoardAsync(row);
            else Toggle(row);
        }

        /// <summary>
        /// Botão direito na linha: Editar e Selecionar no TaskBoard (mais navegador/cronograma),
        /// no item clicado — não precisa selecionar antes com o esquerdo.
        ///
        /// Abre o menu à mão, no MouseRightButtonUp da linha. Antes o menu era montado no
        /// ContextMenuOpening da lista e atribuído lá dentro; o WPF decide abrir antes de olhar
        /// essa atribuição, e o clique direito direto num item às vezes não abria nada.
        /// </summary>
        private void OnRowRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not ListViewItem lvi || lvi.DataContext is not Row row) return;
            e.Handled = true;
            Rows.SelectedItem = row;
            lvi.Focus();

            var menu = new ContextMenu { PlacementTarget = lvi, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
            MenuItem Item(string text, Func<Task> run)
            {
                var mi = new MenuItem { Header = text };
                mi.Click += async (_, _) => await run();
                menu.Items.Add(mi);
                return mi;
            }
            AddMoveItems(menu, row);
            if (menu.Items.Count > 0 && (row.EditVisibility == Visibility.Visible || row.BoardVisibility == Visibility.Visible))
                menu.Items.Add(new Separator());
            if (row.EditVisibility == Visibility.Visible)
                Item("✎  " + AppStrings.Get("Backlogs_MenuEdit"), () => EditAsync(row)).FontWeight = FontWeights.SemiBold;
            if (row.BoardVisibility == Visibility.Visible)
                Item("🎯  " + AppStrings.Get("Backlogs_MenuSelectOnBoard"), () => ShowOnBoardAsync(row));
            var extras = row.BrowserVisibility == Visibility.Visible || row.ScheduleVisibility == Visibility.Visible;
            if (menu.Items.Count > 0 && extras) menu.Items.Add(new Separator());
            if (row.BrowserVisibility == Visibility.Visible)
                Item("↗  " + AppStrings.Get("Backlogs_OpenBrowser"), () => OpenBrowserAsync(row));
            if (row.ScheduleVisibility == Visibility.Visible)
                Item("📅  " + AppStrings.Get("Backlogs_OpenInSchedule"), () =>
                {
                    _openInSchedule?.Invoke(row.Node.Item.Id);
                    return Task.CompletedTask;
                });

            if (menu.Items.Count == 0) return;
            menu.IsOpen = true;
        }

        /// <summary>
        /// Paga, com o app ocioso, o primeiro desenho do menu do botão direito. Medido: o 1º
        /// menu levava ~640 ms para desenhar e os seguintes ~14 ms (montar 0 ms, abrir ~30 ms) —
        /// o custo é o WPF instanciar os templates de ContextMenu/MenuItem e preparar o texto
        /// (glifos de emoji incluídos) pela primeira vez. Medir um menu igual, fora da tela,
        /// deixa isso pronto antes do clique.
        /// </summary>
        private void WarmUpContextMenu()
        {
            if (_menuWarmed) return;
            _menuWarmed = true;
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    var m = new ContextMenu();
                    foreach (var h in new[]
                             {
                                 "✎  " + AppStrings.Get("Backlogs_MenuEdit"),
                                 "🎯  " + AppStrings.Get("Backlogs_MenuSelectOnBoard"),
                                 "↗  " + AppStrings.Get("Backlogs_OpenBrowser"),
                                 "📅  " + AppStrings.Get("Backlogs_OpenInSchedule")
                             })
                        m.Items.Add(new MenuItem { Header = h });
                    m.Items.Add(new Separator());
                    m.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    m.Arrange(new Rect(m.DesiredSize));
                }
                catch { /* aquecer é otimização: se falhar, o 1º menu só demora como antes */ }
            }, DispatcherPriority.ApplicationIdle);
        }

        private bool _menuWarmed;

        private async void OnEditClick(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) await EditAsync(row);
        }

        private async Task EditAsync(Row row)
        {
            if (_edit == null) return;
            var kind = NxBacklogTree.BoardKindOf(row.Node.Item.Type);
            if (kind == null) return;
            try { await _edit(row.Node.Item, kind); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "NXProject", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void OnOpenBrowserClick(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) await OpenBrowserAsync(row);
        }

        private async Task OpenBrowserAsync(Row row)
        {
            string? url = null;
            try { url = await _source.ItemUrlAsync(row.Node.Item.Id); } catch { }
            if (url == null) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* sem navegador padrão: nada a fazer além de não derrubar a tela */ }
        }

        private async void OnShowOnBoardClick(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) await ShowOnBoardAsync(row);
        }

        private async Task ShowOnBoardAsync(Row row)
        {
            var kind = NxBacklogTree.BoardKindOf(row.Node.Item.Type);
            if (_showOnBoard == null || kind == null) return;
            try { await _showOnBoard(row.Node.Item, kind); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "NXProject", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OnOpenInScheduleClick(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) _openInSchedule?.Invoke(row.Node.Item.Id);
        }

        // ── Linha ────────────────────────────────────────────────────────────

        /// <summary>Uma linha da lista. Só o ▸/▾ muda depois de criada.</summary>
        public sealed class Row : INotifyPropertyChanged
        {
            public Row(NxBacklogNode node, int level)
            {
                Node = node;
                Level = level;
                var it = node.Item;
                TagList = (it.Tags ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            public NxBacklogNode Node { get; }
            public int Level { get; }
            public Thickness Indent => new(Level * 18, 0, 0, 0);
            public string Glyph => Node.HasVisibleChildren ? (Node.Expanded ? "▾" : "▸") : "";
            public Visibility ToggleVisibility => Visibility.Visible; // reserva o espaço mesmo sem filhos
            public string Title => Node.Item.Title ?? "";
            public FontWeight TitleWeight => Node.HasVisibleChildren ? FontWeights.SemiBold : FontWeights.Normal;
            public Brush MatchBrush => Node.Match ? MatchHighlight : Brushes.Transparent;
            public string IdText => Node.Item.Id > 0 ? Node.Item.Id.ToString(CultureInfo.InvariantCulture) : "";
            // O Grupo de EPIC é um EPIC no servidor; quem o distingue é o EPIC_TYPE.
            public string Type => NxLevelMap.IsEpicGroup(Node.Item.EpicType)
                ? AppStrings.Get("Backlogs_EpicGroup") : Node.Item.Type ?? "";
            public string State { get; private set; } = "";
            public Brush StateBrush { get; private set; } = Brushes.Gray;
            public Brush StateTextBrush { get; private set; } = Brushes.Black;
            public string? StateTip { get; private set; }
            public void SetState(string state, Brush brush, Brush textBrush, string? tip)
            {
                if (state == State && tip == StateTip) return;
                (State, StateBrush, StateTextBrush, StateTip) = (state, brush, textBrush, tip);
                foreach (var p in new[] { nameof(State), nameof(StateBrush), nameof(StateTextBrush), nameof(StateTip) })
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
            }
            public string AssignedTo => Node.Item.AssignedTo ?? "";
            public string Effort => Node.Item.Effort ?? "";
            public string Completed => Node.Item.CompletedHours ?? "";
            public string Sprint => ShortSprint(Node.Item.Iteration);
            public string[] TagList { get; }
            public string Activated => Node.Item.ActivatedDate?.ToString("dd/MM/yyyy HH:mm", CultureInfo.CurrentCulture) ?? "";

            public Geometry? Icon { get; init; }
            public Brush IconBrush { get; init; } = Brushes.Gray;
            public string ParentTitle { get; init; } = "";
            public Geometry? ParentIcon { get; init; }
            public Brush ParentIconBrush { get; init; } = Brushes.Transparent;
            public Visibility EditVisibility { get; init; }
            public Visibility BrowserVisibility { get; init; }
            public Visibility BoardVisibility { get; init; }
            public Visibility ScheduleVisibility { get; init; }

            public string MoveNote { get; private set; } = "";
            public Brush MoveBrush { get; private set; } = Brushes.Transparent;
            public void SetMove(string note, Brush brush)
            {
                if (note == MoveNote) return;
                MoveNote = note;
                MoveBrush = brush;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MoveNote)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MoveBrush)));
            }

            public event PropertyChangedEventHandler? PropertyChanged;
            public void Refresh()
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Glyph)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleWeight)));
            }

            private static readonly Brush MatchHighlight = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xF1, 0x9C)));

            private static string ShortSprint(string? iteration)
            {
                if (string.IsNullOrWhiteSpace(iteration)) return "";
                var idx = iteration.LastIndexOf('\\');
                return idx >= 0 && idx < iteration.Length - 1 ? iteration[(idx + 1)..] : iteration;
            }
        }

        private static Brush Freeze(Brush b) { b.Freeze(); return b; }

        // ── Ícones por tipo ──────────────────────────────────────────────────

        /// <summary>
        /// Ícones no desenho do Azure DevOps (coroa, troféu, livro, prancheta, inseto, gema),
        /// em VETOR: emoji não aceita a cor do tipo e muda de forma conforme a fonte da máquina.
        /// O DevOps diz qual ícone cada tipo usa (icon.id); sem isso, vale o tipo pelo nome.
        /// </summary>
        internal static class TypeIcons
        {
            private static readonly Geometry Crown = G(
                "M1,12 L2,4 L5.5,7.5 L8,2 L10.5,7.5 L14,4 L15,12 Z M1,13 L15,13 L15,15 L1,15 Z");
            private static readonly Geometry Trophy = G(
                "M4,1 L12,1 L12,6 C12,8.6 10.2,10 8,10 C5.8,10 4,8.6 4,6 Z " +
                "M1,2 L3.4,2 L3.4,5.2 C1.9,5 1,3.9 1,2 Z M15,2 L12.6,2 L12.6,5.2 C14.1,5 15,3.9 15,2 Z " +
                "M7,10 L9,10 L9,12.4 L7,12.4 Z M4.5,12.6 L11.5,12.6 L11.5,15 L4.5,15 Z");
            private static readonly Geometry Book = G(
                "M1,2 L6.4,2 C7.2,2 7.7,2.5 7.7,3.3 L7.7,14.6 C7.4,14 6.9,13.6 6.2,13.6 L1,13.6 Z " +
                "M15,2 L9.6,2 C8.8,2 8.3,2.5 8.3,3.3 L8.3,14.6 C8.6,14 9.1,13.6 9.8,13.6 L15,13.6 Z");
            private static readonly Geometry Clipboard = G(
                "M2.5,2.5 L5.2,2.5 L5.2,4 L10.8,4 L10.8,2.5 L13.5,2.5 L13.5,15.5 L2.5,15.5 Z " +
                "M5.8,0.6 L10.2,0.6 L10.2,3.4 L5.8,3.4 Z");
            private static readonly Geometry Insect = G(
                "M8,4.5 C11,4.5 12.2,7.3 12.2,10.2 C12.2,13.2 10.3,15.4 8,15.4 C5.7,15.4 3.8,13.2 3.8,10.2 " +
                "C3.8,7.3 5,4.5 8,4.5 Z M5.6,1 L6.6,1 L8,3.6 L9.4,1 L10.4,1 L8.6,4.2 L7.4,4.2 Z " +
                "M0.6,8 L3.6,8.6 L3.6,9.6 L0.6,9.2 Z M15.4,8 L12.4,8.6 L12.4,9.6 L15.4,9.2 Z");
            private static readonly Geometry Gem = G("M4,2 L12,2 L15.5,6 L8,15 L0.5,6 Z");

            private static Geometry G(string data)
            {
                var g = System.Windows.Media.Geometry.Parse(data);
                g.Freeze();
                return g;
            }

            public static bool IsTask(string? type) =>
                string.Equals(type?.Trim(), "Task", StringComparison.OrdinalIgnoreCase);

            private static bool IsStory(string t) =>
                t.Contains("story") || t.Contains("backlog item") || t.Contains("requirement");

            public static Geometry Geometry(string? type, string? iconId)
            {
                switch ((iconId ?? "").Trim().ToLowerInvariant())
                {
                    case "icon_crown": return Crown;
                    case "icon_trophy": return Trophy;
                    case "icon_book": return Book;
                    case "icon_clipboard": case "icon_clipboard_issue": case "icon_check_box": return Clipboard;
                    case "icon_insect": return Insect;
                    case "icon_diamond": case "icon_gem": return Gem;
                }
                var t = (type ?? "").Trim().ToLowerInvariant();
                if (t.Contains("epic")) return Crown;
                if (t.Contains("feature")) return Trophy;
                if (IsStory(t)) return Book;
                if (t == "task") return Clipboard;
                if (t.Contains("bug")) return Insect;
                return Gem; // Project e os tipos próprios da organização
            }

            /// <summary>Cores de fábrica do DevOps (processo Agile), para destino que não tem cor por tipo.</summary>
            public static Brush DefaultBrush(string? type)
            {
                var t = (type ?? "").Trim().ToLowerInvariant();
                var c = t.Contains("epic") ? Color.FromRgb(0xFF, 0x7B, 0x00)
                      : t.Contains("feature") ? Color.FromRgb(0x77, 0x3B, 0x93)
                      : IsStory(t) ? Color.FromRgb(0x00, 0x9C, 0xCC)
                      : t == "task" ? Color.FromRgb(0xF2, 0xCB, 0x1D)
                      : t.Contains("bug") ? Color.FromRgb(0xCC, 0x29, 0x3D)
                      : Color.FromRgb(0xE0, 0x46, 0x5A);
                return Freeze(new SolidColorBrush(c));
            }
        }
    }
}
