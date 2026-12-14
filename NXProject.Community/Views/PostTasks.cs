// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using NXProject.Community.Services;
using NXProject.Services;

namespace NXProject.Views
{
    /// <summary>
    /// Dono das notas fixadas na área de trabalho: um lugar só para fixar, restaurar, atualizar e
    /// fechar. As telas pedem aqui; nenhuma abre <see cref="PostTaskWindow"/> por conta própria —
    /// senão o mesmo card viraria duas notas e a lista gravada deixaria de bater com a tela.
    /// </summary>
    internal static class PostTasks
    {
        private static List<PostTask>? _notes;
        private static readonly Dictionary<string, PostTaskWindow> _open = new();
        private static bool _restored;
        private static bool _shuttingDown;
        // Bandeja pedida na hora ("Minimizar para a bandeja agora"), independente da opção permanente.
        private static bool _forcedTray;
        private static PostTaskStore.Settings? _settings;
        private static NxTrayIcon? _tray;
        // Janelas do NXProject escondidas na bandeja (para voltarem as mesmas, na mesma ordem).
        private static List<Window> _hiddenApp = new();

        private static List<PostTask> Notes => _notes ??= PostTaskStore.Load();
        private static PostTaskStore.Settings Settings => _settings ??= PostTaskStore.LoadSettings();

        /// <summary>
        /// Um Postite foi fixado ou retirado (por qualquer caminho: card, nota, menu). O 📌 do
        /// card do TaskBoard ouve para mostrar se está pressionado.
        /// </summary>
        public static event Action? Changed;

        /// <summary>Quantos Postites estão fixados agora.</summary>
        public static int Count => _open.Count;

        /// <summary>Postites ocultos (continuam fixados; só saem da tela).</summary>
        public static bool Hidden => Settings.Hidden;

        /// <summary>
        /// "NXProject na bandeja": com Postite fixado, minimizar o NXProject tira as janelas da
        /// barra de tarefas e deixa só o ícone perto do relógio. Fechar continua fechando — a
        /// bandeja é para o NXProject não ocupar a barra enquanto se trabalha olhando os Postites.
        /// </summary>
        public static bool TrayMode
        {
            get => Settings.TrayMode;
            set { Settings.TrayMode = value; SaveSettings(); UpdateTray(); }
        }

        /// <summary>Reabre as notas da sessão anterior. Uma vez por processo (o app pode ter várias janelas principais).</summary>
        public static void RestoreOnce()
        {
            // Segunda cópia aberta de propósito: os Postites são da principal. Restaurar aqui
            // poria cada nota duas vezes na tela, e as duas cópias gravariam o mesmo arquivo.
            if (NxSingleInstance.IsSecondary) return;
            if (_restored) return;
            _restored = true;
            foreach (var n in Notes.ToList())
                try { Show(n); } catch { /* um Postite ruim não impede os outros nem a abertura do app */ }
            UpdateTray();
        }

        public static bool IsPinned(NxBackendKind kind, int id) =>
            _open.ContainsKey(PostTaskStore.KeyOf(kind.ToString(), id));

        /// <summary>Fixa o card. Já fixado: atualiza o retrato e traz a nota para a frente.</summary>
        public static void Pin(NxBackendKind kind, PostTaskContent content)
        {
            if (NxSingleInstance.IsSecondary)
            {
                MessageBox.Show(AppStrings.Get("PostTask_SecondaryInstance"), "NXProject",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _shuttingDown = false;
            var key = PostTaskStore.KeyOf(kind.ToString(), content.Id);
            if (_open.TryGetValue(key, out var w))
            {
                w.Note.Content = content;
                w.Note.SnapshotAt = DateTime.Now;
                w.Render();
                if (Hidden) SetHidden(false);
                if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                w.Activate();
                Persist();
                return;
            }
            // Fixar com os Postites ocultos: quem fixa quer ver a nota — volta a mostrar todos.
            if (Hidden) SetHidden(false);
            var note = new PostTask { Backend = kind.ToString(), Content = content, SnapshotAt = DateTime.Now };
            Notes.Add(note);
            Show(note);
            Persist();
            UpdateTray();
            Changed?.Invoke();
        }

        /// <summary>Retira o Postite do card (o mesmo que o ✕ da nota).</summary>
        public static void Unpin(NxBackendKind kind, int id)
        {
            if (_open.TryGetValue(PostTaskStore.KeyOf(kind.ToString(), id), out var w)) w.Close();
        }

        /// <summary>Oculta ou mostra todos os Postites, sem desafixar.</summary>
        public static void SetHidden(bool hidden)
        {
            Settings.Hidden = hidden;
            SaveSettings();
            foreach (var w in _open.Values)
                if (hidden) w.Hide(); else { w.Show(); if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal; }
        }

        /// <summary>Desafixa todos, com confirmação: some com a arrumação de posições e cores.</summary>
        public static void UnpinAll(Window? owner)
        {
            if (_open.Count == 0) return;
            var text = AppStrings.Get("PostTask_UnpinAllConfirm", _open.Count.ToString());
            var ok = owner != null && owner.IsVisible
                ? MessageBox.Show(owner, text, "NXProject", MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(text, "NXProject", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ok != MessageBoxResult.Yes) return;
            foreach (var w in _open.Values.ToList()) w.Close();
        }

        /// <summary>
        /// O menu dos Postites — o mesmo no botão 📌 do TaskBoard e no ícone da bandeja, para o
        /// gesto ser um só onde quer que se esteja.
        /// </summary>
        public static System.Windows.Controls.ContextMenu BuildMenu(Window? owner, bool fromTray)
        {
            var menu = new System.Windows.Controls.ContextMenu();
            System.Windows.Controls.MenuItem Item(string key, Action click, bool enabled = true, params object[] args)
            {
                var mi = new System.Windows.Controls.MenuItem { Header = AppStrings.Get(key, args), IsEnabled = enabled };
                mi.Click += (_, _) => click();
                menu.Items.Add(mi);
                return mi;
            }
            if (fromTray) { Item("PostTask_TrayShowApp", RestoreFromTray); menu.Items.Add(new System.Windows.Controls.Separator()); }
            var any = _open.Count > 0;
            if (Hidden) Item("PostTask_ShowAll", () => SetHidden(false), any, _open.Count.ToString());
            else Item("PostTask_HideAll", () => SetHidden(true), any, _open.Count.ToString());
            Item("PostTask_UnpinAll", () => UnpinAll(owner), any);
            menu.Items.Add(new System.Windows.Controls.Separator());
            if (!fromTray)
                Item("PostTask_MinimizeToTray", MinimizeToTrayNow).ToolTip = AppStrings.Get("PostTask_MinimizeToTrayTip");
            var tray = Item("PostTask_TrayMode", () => TrayMode = !TrayMode);
            tray.IsCheckable = true; tray.IsChecked = TrayMode; tray.StaysOpenOnClick = false;
            tray.ToolTip = AppStrings.Get("PostTask_TrayModeTip");
            if (fromTray) { menu.Items.Add(new System.Windows.Controls.Separator()); Item("PostTask_TrayExit", ExitApp); }
            return menu;
        }

        /// <summary>
        /// Liga a janela à bandeja: minimizada com a bandeja ativa, o NXProject sai da barra de
        /// tarefas. Chamado pela janela principal e pelo TaskBoard.
        /// </summary>
        public static void HookWindow(Window w)
        {
            w.StateChanged += (_, _) =>
            {
                if (w.WindowState != WindowState.Minimized || _tray == null) return;
                // Depois do minimizar terminar: esconder no meio da animação deixa a janela presa.
                w.Dispatcher.BeginInvoke(new Action(HideApp), System.Windows.Threading.DispatcherPriority.Background);
            };
        }

        /// <summary>
        /// "Minimizar para a bandeja agora", do 📌 do TaskBoard: vale mesmo com a opção de bandeja
        /// desligada e sem Postite fixado. O ícone dura até o NXProject voltar por ele.
        /// </summary>
        public static void MinimizeToTrayNow()
        {
            _forcedTray = true;
            UpdateTray();
            if (_tray is not { IsShown: true })
            {
                _forcedTray = false;
                UpdateTray();
                MessageBox.Show(AppStrings.Get("PostTask_TrayUnavailable"), "NXProject",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            HideApp();
        }

        /// <summary>
        /// Volta pelo ícone (ou porque o NXProject foi aberto de novo e a pessoa pediu para mostrar
        /// o que já estava aberto): o ícone forçado sai junto (o da opção permanente fica).
        /// </summary>
        internal static void RestoreFromTray()
        {
            ShowApp();
            if (!_forcedTray) return;
            _forcedTray = false;
            UpdateTray();
        }

        private static void HideApp()
        {
            // Ícone recusado pelo Windows: esconder deixaria o NXProject sem caminho de volta.
            if (_tray is not { IsShown: true }) return;
            var app = Application.Current.Windows.OfType<Window>()
                .Where(x => x is not PostTaskWindow && x.IsVisible).ToList();
            foreach (var x in app) { x.Hide(); if (!_hiddenApp.Contains(x)) _hiddenApp.Add(x); }
        }

        /// <summary>Traz o NXProject de volta da bandeja (ou para a frente, se já estava à vista).</summary>
        public static void ShowApp()
        {
            var back = _hiddenApp.Where(x => x.IsLoaded).ToList();
            _hiddenApp = new List<Window>();
            foreach (var x in back) x.Show();
            var all = Application.Current.Windows.OfType<Window>().Where(x => x is not PostTaskWindow && x.IsVisible).ToList();
            // RestoreWindow volta ao estado de antes de minimizar: quem estava maximizado volta maximizado.
            foreach (var x in all) if (x.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(x);
            (all.FirstOrDefault(x => x is CommunityMainWindow) ?? all.FirstOrDefault())?.Activate();
        }

        /// <summary>"Fechar NXProject" da bandeja: mostra antes, para a pergunta de salvar aparecer.</summary>
        private static void ExitApp()
        {
            ShowApp();
            foreach (var main in Application.Current.Windows.OfType<CommunityMainWindow>().ToList())
            {
                main.Close();
                // Ainda com janela de verdade = a pessoa cancelou no "salvar antes de fechar?".
                if (PresentationSource.FromVisual(main) != null) return;
            }
        }

        /// <summary>O ícone existe só com a bandeja ligada E algum Postite fixado.</summary>
        private static void UpdateTray()
        {
            var need = ((TrayMode && _open.Count > 0) || _forcedTray) && !_shuttingDown;
            if (need && _tray == null)
            {
                try
                {
                    _tray = new NxTrayIcon("NXProject");
                    _tray.Click += RestoreFromTray;
                    _tray.RightClick += ShowTrayMenu;
                }
                catch { _tray = null; /* sem bandeja, o NXProject segue na barra como sempre */ }
            }
            else if (!need && _tray != null)
            {
                // Sem ícone, nada pode ficar escondido: não haveria como trazer de volta.
                if (_hiddenApp.Count > 0) ShowApp();
                _tray.Dispose();
                _tray = null;
            }
            _tray?.SetTip(AppStrings.Get("PostTask_TrayTip", _open.Count.ToString()));
        }

        private static void ShowTrayMenu()
        {
            var menu = BuildMenu(null, fromTray: true);
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            // Sem trazer o menu para o primeiro plano, clicar fora não o fecha (regra do Windows
            // para menus de ícone da bandeja).
            menu.Opened += (_, _) =>
            {
                if (PresentationSource.FromVisual(menu) is System.Windows.Interop.HwndSource src)
                    NxTrayIcon.SetForegroundWindow(src.Handle);
            };
            menu.IsOpen = true;
        }

        private static void SaveSettings()
        {
            try { PostTaskStore.SaveSettings(Settings); } catch { }
        }

        /// <summary>
        /// Chamado a cada desenho do TaskBoard: as notas dos cards que ele tem carregados recebem o
        /// retrato novo de graça, sem consulta extra ao servidor. É também o único jeito de
        /// atualizar nota de Projeto Local, cujo board só existe com o cronograma aberto.
        /// </summary>
        public static void UpdateFromBoard(NxBackendKind kind, Func<int, PostTaskContent?> snapshot)
        {
            var changed = false;
            foreach (var w in _open.Values.Where(x => x.Note.Kind == kind).ToList())
            {
                if (snapshot(w.Note.Content.Id) is not { } fresh) continue;
                w.Note.SnapshotAt = DateTime.Now;
                if (fresh != w.Note.Content) { w.Note.Content = fresh; changed = true; }
                w.Render();
            }
            if (changed) Persist();
        }

        /// <summary>
        /// ↻ da nota: lê o item no servidor pela fachada do destino. Primeiro o board da sprint do
        /// card (traz título, responsável e prioridade); se o card saiu dessa sprint, os detalhes
        /// do item (estado, horas e data) — melhor meio retrato que nenhum.
        /// </summary>
        public static async Task RefreshAsync(PostTaskWindow w)
        {
            var (src, why) = SourceFor(w.Note);
            if (src == null) { w.SetStatus(why, error: true); return; }
            var c = w.Note.Content;
            w.SetBusy(true);
            w.SetStatus(AppStrings.Get("PostTask_Refreshing"));
            try
            {
                PostTaskContent? fresh = null;
                if (!string.IsNullOrWhiteSpace(c.IterationPath))
                {
                    var board = await src.BuildBoardAsync(new[] { c.IterationPath });
                    foreach (var s in board.Stories)
                        if (s.Tasks.FirstOrDefault(t => t.Id == c.Id) is { } t)
                        {
                            fresh = new PostTaskContent(t.Id, t.IterationPath, t.Title, t.State, t.AssignedTo ?? "",
                                t.Priority, t.EstimateHours, t.CompletedHours, t.FinishDate,
                                s.Id > 0 ? s.Title : c.StoryTitle,
                                string.IsNullOrWhiteSpace(s.FeatureTitle) ? c.FeatureTitle : s.FeatureTitle,
                                string.IsNullOrWhiteSpace(s.FeatureEpicTitle) ? c.EpicTitle : s.FeatureEpicTitle);
                            break;
                        }
                }
                var outOfSprint = false;
                if (fresh == null)
                {
                    var d = await src.LoadItemDetailsAsync(c.Id, "Task");
                    if (string.IsNullOrWhiteSpace(d.State))
                    {
                        w.SetStatus(AppStrings.Get("PostTask_NotFound"), error: true);
                        return;
                    }
                    fresh = c with
                    {
                        State = d.State, EstimateHours = d.EstimateHours ?? c.EstimateHours,
                        CompletedHours = d.CompletedHours ?? c.CompletedHours, FinishDate = d.FinishDate ?? c.FinishDate
                    };
                    outOfSprint = true;
                }
                w.Note.Content = fresh;
                w.Note.SnapshotAt = DateTime.Now;
                w.Render();
                if (outOfSprint) w.SetStatus(AppStrings.Get("PostTask_OutOfSprint", w.Note.SnapshotAt.ToString("dd/MM HH:mm")));
                Persist();
            }
            catch (Exception ex)
            {
                w.SetStatus(AppStrings.Get("PostTask_RefreshFailed", ex.Message), error: true);
            }
            finally { w.SetBusy(false); }
        }

        /// <summary>
        /// 🎯 do Postite: o NXProject volta (inclusive da bandeja), no TaskBoard do destino do
        /// card, com o card à vista e destacado. Board do mesmo destino já aberto é reaproveitado —
        /// abrir outro duplicaria filtros, pendências e a carga do servidor.
        /// </summary>
        public static async Task OpenInTaskBoardAsync(PostTaskWindow w)
        {
            RestoreFromTray();
            var kind = w.Note.Kind;
            var c = w.Note.Content;
            var board = Application.Current.Windows.OfType<TfsSprintWindow>().FirstOrDefault(b => b.Backend == kind);
            if (board == null)
            {
                var main = Application.Current.Windows.OfType<CommunityMainWindow>().FirstOrDefault(m => m.IsVisible);
                board = main?.OpenTaskBoardFor(kind);
                if (board == null) { w.SetStatus(AppStrings.Get("PostTask_BoardNotOpened"), error: true); return; }
            }
            try { await board.FocusTaskAsync(c.Id, c.IterationPath); }
            catch (Exception ex) { w.SetStatus(ex.Message, error: true); }
        }

        /// <summary>
        /// ✎ do Postite: edita e grava a descrição da Task SEM abrir o NXProject nem o board. O
        /// editor é o mesmo do ✎ do card; a gravação vai pela fachada do destino
        /// (<see cref="INxBoardWriter.SaveDescriptionAsync"/>) — o mesmo roteiro do Salvar do board.
        /// </summary>
        public static async Task EditDescriptionAsync(PostTaskWindow w)
        {
            var (src, why) = SourceFor(w.Note);
            if (src == null) { w.SetStatus(why, error: true); return; }
            var kind = w.Note.Kind;
            var c = w.Note.Content;

            // Descrição já alterada no TaskBoard e não salva: gravar esta agora e depois o board
            // gravar a dele perderia uma das duas. Quem decide é a pessoa, lá no board.
            if (Application.Current.Windows.OfType<TfsSprintWindow>()
                    .Any(b => b.Backend == kind && b.HasPendingDescription(c.Id)))
            {
                w.SetStatus(AppStrings.Get("PostTask_EditPendingOnBoard", c.Id.ToString()), error: true);
                return;
            }

            w.SetBusy(true);
            w.SetStatus(AppStrings.Get("PostTask_Loading"));
            try
            {
                var details = await src.LoadItemDetailsAsync(c.Id, "Task");
                var original = details.DescriptionHtml ?? "";
                var pt = new NXProject.Models.ProjectTask { TfsId = c.Id, Name = c.Title, Description = original };
                var dlg = new TaskDescriptionEditWindow(pt, objectKind: "Task", source: src) { Owner = w };
                w.SetStatus(AppStrings.Get("PostTask_UpdatedAt", w.Note.SnapshotAt.ToString("dd/MM HH:mm")));
                if (dlg.ShowDialog() != true) return;
                var html = pt.Description ?? "";
                if (string.Equals(html, original, StringComparison.Ordinal)) return;

                w.SetStatus(AppStrings.Get("PostTask_Saving"));
                var opts = TfsConnectionStore.Load("NXProject.Community");
                var (ok, message) = await NxBoardWriters.For(kind, opts, null, opts.GitProject)
                    .SaveDescriptionAsync(c.Id, html);
                if (!ok)
                    w.SetStatus(AppStrings.Get("PostTask_SaveFailed", message), error: true);
                else if (!string.IsNullOrWhiteSpace(message))
                    w.SetStatus(AppStrings.Get("PostTask_SavedWithWarning", message), error: true);
                else
                    w.SetStatus(AppStrings.Get("PostTask_Saved", DateTime.Now.ToString("HH:mm")));
            }
            catch (Exception ex)
            {
                w.SetStatus(AppStrings.Get("PostTask_SaveFailed", ex.Message), error: true);
            }
            finally { w.SetBusy(false); }
        }

        public static async Task OpenInBrowserAsync(PostTaskWindow w)
        {
            var (src, why) = SourceFor(w.Note);
            if (src == null) { w.SetStatus(why, error: true); return; }
            try
            {
                var url = await src.ItemUrlAsync(w.Note.Content.Id);
                if (string.IsNullOrWhiteSpace(url)) { w.SetStatus(AppStrings.Get("PostTask_NoUrl"), error: true); return; }
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) { w.SetStatus(ex.Message, error: true); }
        }

        /// <summary>
        /// A fonte do destino da nota, pela fachada — a nota não sabe de DevOps nem de GitHub.
        /// Lê a conexão na hora: a nota pode ter sido restaurada antes de qualquer TaskBoard abrir.
        /// </summary>
        private static (INxBoardSource? Source, string Why) SourceFor(PostTask note)
        {
            if (NxBackendCapabilities.For(note.Kind).RequiresOpenSchedule)
                return (null, AppStrings.Get("PostTask_LocalRefreshTip"));
            try
            {
                var opts = TfsConnectionStore.Load("NXProject.Community");
                var src = NxBoardSources.For(note.Kind, opts, null, opts.GitProject);
                return src.IsConfigured ? (src, "") : (null, AppStrings.Get("PostTask_NotConfigured"));
            }
            catch (Exception ex) { return (null, ex.Message); }
        }

        public static void Persist()
        {
            if (_notes == null) return;
            try { PostTaskStore.Save(_notes); }
            catch { /* disco cheio/bloqueado: a nota continua na tela, só não sobrevive ao próximo início */ }
        }

        /// <summary>
        /// O NXProject está saindo: fecha as notas SEM desafixar. Sem isto, as notas (janelas sem
        /// dono) manteriam o processo vivo depois de fechar a janela principal.
        /// </summary>
        public static void CloseAllForShutdown()
        {
            _shuttingDown = true;
            _tray?.Dispose();
            _tray = null;
            _hiddenApp.Clear();
            if (_open.Count == 0) return;
            foreach (var w in _open.Values.ToList())
            {
                // Oculto (ou nunca mostrado) não tem tamanho medido: fica o que já estava gravado.
                if (w.IsVisible && w.WindowState == WindowState.Normal)
                { w.Note.Left = w.Left; w.Note.Top = w.Top; w.Note.Width = w.ActualWidth; w.Note.Height = w.ActualHeight; }
                w.Close();
            }
            _open.Clear();
            Persist();
        }

        internal static void OnClosed(PostTaskWindow w)
        {
            if (_shuttingDown) return;
            _open.Remove(w.Note.Key);
            Notes.Remove(w.Note);
            Persist();
            UpdateTray();
            Changed?.Invoke();
        }

        private static void Show(PostTask note)
        {
            var w = new PostTaskWindow(note);
            var work = SystemParameters.WorkArea;
            var areas = new List<(double, double, double, double)>
            {
                (work.Left, work.Top, work.Width, work.Height),
                (SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                 SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight)
            };
            // Nota nova (sem posição) não cai em cima da anterior: desce um degrau por nota aberta.
            var (left, top) = PostTaskStore.FitInto(note.Left, note.Top, w.Width, w.Height, areas);
            if (note.Left == null || note.Top == null) top += 28 * _open.Count;
            w.Left = left; w.Top = top;
            note.Left = left; note.Top = top;
            _open[note.Key] = w;
            if (!Hidden) w.Show();
        }
    }
}
