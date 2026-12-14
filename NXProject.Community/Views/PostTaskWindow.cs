// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NXProject.Community.Services;
using NXProject.Services;

namespace NXProject.Views
{
    /// <summary>
    /// Postite (Post-Task em inglês): um card do TaskBoard fixado na área de trabalho.
        /// "Post-it" é marca registrada da 3M — não usar o nome em tela nem em texto do produto.
    ///
    /// Janela SEM dono de propósito: com Owner, ela seria minimizada e escondida junto com a
    /// tela que a abriu — e a graça da nota é ficar à vista enquanto se trabalha em outra coisa.
    /// Só leitura: o que muda o item continua sendo o TaskBoard (ver <see cref="PostTaskContent"/>).
    /// </summary>
    internal sealed class PostTaskWindow : Window
    {
        /// <summary>Cores do Postite: corpo e faixa do topo (um tom mais forte, para pegar e arrastar).</summary>
        internal static readonly IReadOnlyList<(string Name, Color Body, Color Header)> Palette = new[]
        {
            ("Yellow", Color.FromRgb(0xFF, 0xF7, 0xB1), Color.FromRgb(0xF5, 0xE5, 0x7A)),
            ("Green",  Color.FromRgb(0xDC, 0xF5, 0xCF), Color.FromRgb(0xB5, 0xE3, 0xA1)),
            ("Pink",   Color.FromRgb(0xFF, 0xDD, 0xEB), Color.FromRgb(0xF5, 0xB6, 0xCF)),
            ("Blue",   Color.FromRgb(0xDB, 0xEC, 0xFF), Color.FromRgb(0xAF, 0xD0, 0xF5)),
            ("Purple", Color.FromRgb(0xEB, 0xE1, 0xFF), Color.FromRgb(0xCF, 0xBC, 0xF5)),
            ("Orange", Color.FromRgb(0xFF, 0xE4, 0xC4), Color.FromRgb(0xF5, 0xC2, 0x8A)),
            ("Gray",   Color.FromRgb(0xF0, 0xF0, 0xF0), Color.FromRgb(0xD4, 0xD4, 0xD4)),
        };

        public PostTask Note { get; }

        // Mãozinha na faixa: sem ela não dava para saber por onde pegar a nota.
        private readonly Border _header = new() { Padding = new Thickness(4, 5, 2, 5), Cursor = Cursors.Hand };
        private readonly StackPanel _body = new() { Margin = new Thickness(10, 6, 10, 4) };
        private readonly TextBlock _footer = new()
        {
            FontSize = 10, Foreground = Brushes.DimGray, Margin = new Thickness(10, 0, 18, 4),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        private readonly Button _pinButton;
        private readonly Button _refreshButton;
        private readonly Button _openButton;
        private readonly Button _boardButton;
        private readonly Button _editButton;

        // Arrastar e redimensionar disparam dezenas de eventos: grava uma vez, quando parar.
        private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

        public PostTaskWindow(PostTask note)
        {
            Note = note;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Topmost = note.Topmost;
            MinWidth = 190; MinHeight = 110;
            Width = Math.Max(MinWidth, note.Width);
            Height = Math.Max(MinHeight, note.Height);
            BorderThickness = new Thickness(1);
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xB8, 0xB0, 0x80));
            UseLayoutRounding = true;

            var caps = NxBackendCapabilities.For(note.Kind);
            _refreshButton = HeaderButton("↻", AppStrings.Get("PostTask_RefreshTip"));
            _pinButton = HeaderButton("📌", "");
            var colorButton = HeaderButton("🎨", AppStrings.Get("PostTask_ColorTip"));
            _boardButton = HeaderButton("🎯", AppStrings.Get("PostTask_OpenBoardTip"));
            _editButton = HeaderButton("✎", AppStrings.Get("PostTask_EditTip"));
            _openButton = HeaderButton("↗", AppStrings.Get("PostTask_OpenTip"));
            var closeButton = HeaderButton("✕", AppStrings.Get("PostTask_UnpinTip"));

            // Projeto Local: o board sai do cronograma aberto, e a nota não tem cronograma. Ela é
            // atualizada pelo próprio TaskBoard quando ele carrega o projeto.
            if (caps.RequiresOpenSchedule)
            {
                _refreshButton.IsEnabled = false;
                _refreshButton.ToolTip = AppStrings.Get("PostTask_LocalRefreshTip");
                _openButton.Visibility = Visibility.Collapsed;
                // Editar exige gravar no cronograma, que a nota não tem aberto.
                _editButton.IsEnabled = false;
                _editButton.ToolTip = AppStrings.Get("PostTask_LocalRefreshTip");
            }

            _refreshButton.Click += async (_, _) => await PostTasks.RefreshAsync(this);
            _pinButton.Click += (_, _) => { Note.Topmost = !Note.Topmost; Topmost = Note.Topmost; PaintPin(); PostTasks.Persist(); };
            colorButton.Click += (_, _) => ShowColorMenu(colorButton);
            _openButton.Click += async (_, _) => await PostTasks.OpenInBrowserAsync(this);
            _boardButton.Click += async (_, _) => await PostTasks.OpenInTaskBoardAsync(this);
            _editButton.Click += async (_, _) => await PostTasks.EditDescriptionAsync(this);
            closeButton.Click += (_, _) => Close();

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var b in new[] { _refreshButton, _pinButton, colorButton, _editButton, _boardButton, _openButton, closeButton })
                buttons.Children.Add(b);
            var headerDock = new DockPanel { LastChildFill = false };
            DockPanel.SetDock(buttons, Dock.Right);
            headerDock.Children.Add(buttons);
            _header.Child = headerDock;
            _header.MouseLeftButtonDown += StartDrag;
            _header.ToolTip = AppStrings.Get("PostTask_DragTip");

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
            // O corpo também arrasta: a faixa de cima é estreita e quase toda ocupada por botões.
            scroll.PreviewMouseLeftButtonDown += StartDrag;
            scroll.Cursor = Cursors.Hand;
            Grid.SetRow(_header, 0); Grid.SetRow(scroll, 1); Grid.SetRow(_footer, 2);
            grid.Children.Add(_header); grid.Children.Add(scroll); grid.Children.Add(_footer);
            Content = grid;

            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer.Stop();
                if (WindowState != WindowState.Normal) return;
                Note.Left = Left; Note.Top = Top; Note.Width = ActualWidth; Note.Height = ActualHeight;
                PostTasks.Persist();
            };
            LocationChanged += (_, _) => RestartSave();
            SizeChanged += (_, _) => RestartSave();
            // Fechar pelo ✕ (ou Alt+F4) é desafixar; fechar porque o NXProject está saindo, não.
            Closed += (_, _) => { _saveTimer.Stop(); PostTasks.OnClosed(this); };

            ApplyColor();
            PaintPin();
            Render();
        }

        private void RestartSave() { _saveTimer.Stop(); _saveTimer.Start(); }

        /// <summary>
        /// Arrasta a nota, menos quando o clique é num botão, no #id (copia) ou na barra de
        /// rolagem — esses continuam fazendo o que fazem.
        /// </summary>
        private const string CopyIdName = "CopyId";

        private void StartDrag(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            for (var d = e.OriginalSource as DependencyObject; d != null && !ReferenceEquals(d, sender);
                 d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            {
                if (d is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.ScrollBar) return;
                if (d is FrameworkElement { Name: CopyIdName }) return;
            }
            try { DragMove(); e.Handled = true; }
            catch (InvalidOperationException) { /* botão já solto: não há o que arrastar */ }
        }

        private static Button HeaderButton(string glyph, string tip) => new()
        {
            Content = glyph, ToolTip = string.IsNullOrEmpty(tip) ? null : tip,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 0, 5, 0), FontSize = 12, Focusable = false,
            Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center
        };

        private void PaintPin()
        {
            _pinButton.Opacity = Note.Topmost ? 1.0 : 0.4;
            _pinButton.ToolTip = AppStrings.Get(Note.Topmost ? "PostTask_TopmostOnTip" : "PostTask_TopmostOffTip");
        }

        /// <summary>
        /// Escolha da cor por menu, com a amostra de cada uma. Antes o 🎨 trocava em ciclo, e para
        /// chegar numa cor era preciso passar por todas as outras.
        /// </summary>
        private void ShowColorMenu(Button anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var byState = StatePalette(Note.Content.State);
            var auto = new MenuItem
            {
                Header = AppStrings.Get("PostTask_Color_Auto"), ToolTip = AppStrings.Get("PostTask_Color_AutoTip"),
                IsCheckable = true, IsChecked = !Note.ColorChosen,
                Icon = new Border
                {
                    Width = 16, Height = 16, CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(byState.Body),
                    BorderBrush = new SolidColorBrush(byState.Header), BorderThickness = new Thickness(2)
                }
            };
            auto.Click += (_, _) => { Note.ColorChosen = false; ApplyColor(); PostTasks.Persist(); };
            menu.Items.Add(auto);
            menu.Items.Add(new Separator());
            foreach (var p in Palette)
            {
                var swatch = new Border
                {
                    Width = 16, Height = 16, CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(p.Body),
                    BorderBrush = new SolidColorBrush(p.Header), BorderThickness = new Thickness(2)
                };
                var item = new MenuItem
                {
                    Header = AppStrings.Get("PostTask_Color_" + p.Name), Icon = swatch,
                    IsCheckable = true, IsChecked = Note.ColorChosen && p.Name == Note.Color
                };
                var name = p.Name;
                item.Click += (_, _) => { Note.Color = name; Note.ColorChosen = true; ApplyColor(); PostTasks.Persist(); };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        /// <summary>
        /// Cor automática pelo estado: dá para ler o andamento de longe, com vários Postites na
        /// tela. Novo/Ativo/Fechado no mesmo critério do TaskBoard (<see cref="TfsImportService.NormalizeTaskState"/>).
        /// </summary>
        internal static (string Name, Color Body, Color Header) StatePalette(string? state) =>
            Palette.First(p => p.Name == TfsImportService.NormalizeTaskState(state) switch
            {
                "New" => "Blue",
                "Active" => "Yellow",
                "Closed" => "Green",
                _ => "Gray"
            });

        /// <summary>Cor forte do selo de estado (texto branco legível).</summary>
        private static Color StateBadgeColor(string? state) => TfsImportService.NormalizeTaskState(state) switch
        {
            "New" => Color.FromRgb(0x2F, 0x6F, 0xC0),
            "Active" => Color.FromRgb(0xB8, 0x80, 0x00),
            "Closed" => Color.FromRgb(0x2E, 0x8B, 0x3A),
            _ => Color.FromRgb(0x70, 0x70, 0x70)
        };

        private void ApplyColor()
        {
            var p = Note.ColorChosen ? Palette.FirstOrDefault(x => x.Name == Note.Color) : StatePalette(Note.Content.State);
            if (p.Name == null) p = Palette[0];
            Background = new SolidColorBrush(p.Body);
            _header.Background = new SolidColorBrush(p.Header);
        }

        /// <summary>Mensagem passageira no rodapé (erro de atualização, item fora da sprint...).</summary>
        public void SetStatus(string text, bool error = false)
        {
            _footer.Text = text;
            _footer.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xC0, 0x30, 0x30)) : Brushes.DimGray;
            _footer.ToolTip = text;
        }

        public void SetBusy(bool busy) => _refreshButton.IsEnabled = !busy && !NxBackendCapabilities.For(Note.Kind).RequiresOpenSchedule;

        /// <summary>Redesenha o conteúdo a partir do retrato atual da nota.</summary>
        public void Render()
        {
            var c = Note.Content;
            Title = $"#{c.Id} {c.Title}";
            // A Task pode ter mudado de estado (↻ ou TaskBoard): a cor automática acompanha.
            ApplyColor();

            // Prioridade e id na faixa de cima: é o que se procura de longe.
            if (_header.Child is DockPanel dock)
            {
                foreach (var old in dock.Children.OfType<FrameworkElement>().Where(x => x.Tag as string == "id").ToList())
                    dock.Children.Remove(old);
                var left = new StackPanel { Orientation = Orientation.Horizontal, Tag = "id", VerticalAlignment = VerticalAlignment.Center };
                // Pega visível: os botões também mostram a mãozinha, então a faixa precisa de um sinal próprio.
                left.Children.Add(new TextBlock
                {
                    Text = "⋮⋮", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Brushes.DimGray,
                    Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = AppStrings.Get("PostTask_DragTip")
                });
                if (c.Priority > 0)
                    left.Children.Add(new Border
                    {
                        Background = TfsSprintWindow.PriorityBrush(c.Priority), CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(0, 0, 6, 0),
                        ToolTip = AppStrings.Get("PostTask_PriorityTip"),
                        Child = new TextBlock { Text = "P" + c.Priority, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White }
                    });
                if (!string.IsNullOrWhiteSpace(c.State))
                    left.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(StateBadgeColor(c.State)), CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(0, 0, 6, 0),
                        ToolTip = AppStrings.Get("PostTask_StateTip"),
                        Child = new TextBlock { Text = c.State, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White }
                    });
                var id = new TextBlock
                {
                    Name = CopyIdName, Text = $"#{c.Id}", FontSize = 11, Foreground = Brushes.DimGray,
                    Cursor = Cursors.Hand, ToolTip = AppStrings.Get("Sprint_CopyIdTip"), VerticalAlignment = VerticalAlignment.Center
                };
                // Mesmo gesto do card: o id é o que se leva para fora (conversa, commit, query).
                id.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    try { Clipboard.SetText(c.Id.ToString()); SetStatus(AppStrings.Get("Sprint_IdCopied", c.Id.ToString())); }
                    catch (Exception ex) { SetStatus(ex.Message, error: true); }
                };
                id.MouseLeftButtonDown += (_, e) => e.Handled = true; // não vira arrasto da nota
                left.Children.Add(id);
                DockPanel.SetDock(left, Dock.Left);
                dock.Children.Insert(0, left);
            }

            _body.Children.Clear();
            // "Feature → Story" em cima da Task: com vários Postites abertos, só o nome da Task
            // não diz de onde ela é — e Story de mesmo nome em Features diferentes é comum.
            // O EPIC muda pouco e fica no hint, com os nomes inteiros.
            var crumbs = new[] { c.FeatureTitle, c.StoryTitle }
                .Select(x => PostTaskStore.ShortTitle(x)).Where(x => x.Length > 0).ToList();
            if (crumbs.Count > 0)
            {
                var path = new List<string>();
                if (!string.IsNullOrWhiteSpace(c.EpicTitle)) path.Add(AppStrings.Get("PostTask_PathEpic", c.EpicTitle));
                if (!string.IsNullOrWhiteSpace(c.FeatureTitle)) path.Add(AppStrings.Get("PostTask_PathFeature", c.FeatureTitle));
                if (!string.IsNullOrWhiteSpace(c.StoryTitle)) path.Add(AppStrings.Get("PostTask_PathStory", c.StoryTitle));
                _body.Children.Add(new TextBlock
                {
                    Text = string.Join("  →  ", crumbs), FontSize = 11, FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x4A, 0x10)),
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 3),
                    ToolTip = string.Join(Environment.NewLine, path)
                });
            }
            _body.Children.Add(new TextBlock
            {
                Text = c.Title, TextWrapping = TextWrapping.Wrap, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.Black
            });

            var who = string.IsNullOrWhiteSpace(c.AssignedTo) ? AppStrings.Get("PostTask_Unassigned") : ShortName(c.AssignedTo);
            // O estado está no selo da faixa de cima; aqui fica só quem faz.
            _body.Children.Add(Line(who, Brushes.Black, top: 4));

            var closed = TfsImportService.NormalizeTaskState(c.State) == "Closed";
            if (c.EstimateHours is double est)
                _body.Children.Add(Line(closed && c.CompletedHours is double done
                    ? AppStrings.Get("PostTask_HoursDone", est.ToString("0.#"), done.ToString("0.#"))
                    : AppStrings.Get("PostTask_Hours", est.ToString("0.#")), Brushes.Black));
            if (c.FinishDate is DateTime fin)
            {
                var overdue = !closed && fin.Date < DateTime.Today;
                var tb = Line(AppStrings.Get("PostTask_Target", fin.ToString("dd/MM/yyyy")),
                    overdue ? new SolidColorBrush(Color.FromRgb(0xC0, 0x30, 0x30)) : Brushes.Black);
                if (overdue) { tb.FontWeight = FontWeights.SemiBold; tb.ToolTip = AppStrings.Get("Sprint_TargetOverdue"); }
                _body.Children.Add(tb);
            }

            SetStatus(AppStrings.Get("PostTask_UpdatedAt", Note.SnapshotAt.ToString("dd/MM HH:mm")));
        }

        private static TextBlock Line(string text, Brush fg, double top = 2) => new()
        {
            Text = text, FontSize = 11, Foreground = fg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0)
        };

        // "Nome Sobrenome <email>" do DevOps: na nota cabe só o nome.
        private static string ShortName(string who)
        {
            var i = who.IndexOf('<');
            return (i > 0 ? who[..i] : who).Trim();
        }
    }
}
