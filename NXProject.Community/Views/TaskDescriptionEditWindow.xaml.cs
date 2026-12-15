// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using NXProject.Models;
using NXProject.Services;

namespace NXProject.Views
{
    public partial class TaskDescriptionEditWindow : Window
    {
        private readonly ProjectTask _task;

        /// <summary>Id do DevOps mostrado no cabeçalho; 0 = atividade ainda sem id.</summary>
        private int _copyId;

        /// <summary>
        /// Copia só o número, que é a forma que o DevOps e o git esperam. A área de transferência
        /// pode estar presa por outro programa, e falhar em copiar não pode fechar a edição.
        /// </summary>
        private void OnCopyIdClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_copyId <= 0) return;
            e.Handled = true;
            try
            {
                Clipboard.SetText(_copyId.ToString());
                IdText.Text = AppStrings.Get("Desc_IdCopied", _copyId.ToString());
            }
            catch { /* sem area de transferencia: o id continua visivel para copiar a mao */ }
        }
        private bool _webViewReady;
        private bool _pendingPreview;
        private string _html = string.Empty;
        private bool _editingInWebView;

        // Responsável (opcional): quando 'people' é fornecido, exibe o editor de responsável.
        // Após ShowDialog()==true, OwnerChanged indica se mudou e SelectedOwner traz o novo valor.
        public bool OwnerEnabled { get; }
        public string? SelectedOwner { get; private set; }
        public bool OwnerChanged { get; private set; }
        private readonly string _initialOwner;

        // Edição do nome (título): habilitada quando enableNameEdit=true.
        public bool NameEnabled { get; }
        public string? EditedName { get; private set; }
        public bool NameChanged { get; private set; }
        private readonly string _initialName;

        // Bloqueio (tag) — habilitado via enableBlocked.
        public bool BlockedEnabled { get; }
        public bool Blocked { get; private set; }
        public bool BlockedChanged { get; private set; }
        private readonly bool _initialBlocked;

        // Nao planejada (tag NP, so Task) — habilitado via enableUnplanned.
        public bool UnplannedEnabled { get; }
        public bool Unplanned { get; private set; }
        public bool UnplannedChanged { get; private set; }
        private readonly bool _initialUnplanned;

        // Data de Início (Story): habilitada quando enableStartDate=true.
        public bool StartDateEnabled { get; }
        public DateTime? SelectedStartDate { get; private set; }
        public bool StartDateChanged { get; private set; }
        // Data alvo (Task): campo Data_Fim do DevOps.
        public bool FinishDateEnabled { get; private set; }
        public DateTime? SelectedFinishDate { get; private set; }
        public bool FinishDateChanged { get; private set; }
        private DateTime? _initialFinishDate;
        private DateTime? _initialStartDate;

        // Troca de Feature (Story New): habilitada quando 'features' é fornecido.
        public bool FeatureEnabled { get; }
        public int SelectedFeatureId { get; private set; }
        public bool FeatureChanged { get; private set; }
        private int _initialFeatureId;

        // Edição do Estado (Story): habilitada quando 'states' é fornecido.
        public bool StateEnabled { get; }
        public string? SelectedState { get; private set; }
        public bool StateWasChanged { get; private set; }
        private readonly string _initialState = "";

        // Edição da Sprint (iteração): habilitada quando 'sprints' é fornecido.
        public bool SprintEnabled { get; }

        /// <summary>
        /// Mostra o aviso de sprint acima da descricao. Usado quando a Story esta numa sprint
        /// diferente da Task: o Mapa de Alocacao so fecha as horas da sprint se a Story terminar
        /// nela, entao o certo e encerrar a Story aqui e abrir outra na sprint seguinte.
        /// </summary>
        public void ShowSprintAdvice(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            SprintAdviceText.Text = text;
            SprintAdvicePanel.Visibility = Visibility.Visible;
        }
        public string? SelectedIteration { get; private set; }
        public bool IterationChanged { get; private set; }
        private readonly string _initialIteration = "";

        // Critérios de Aceitação (Microsoft.VSTS.Common.AcceptanceCriteria) — campo da Story
        // no DevOps. Editado como texto simples; só é gravado quando o usuário altera.
        public bool AcceptanceEnabled { get; }
        public string AcceptanceHtml { get; private set; } = "";
        public bool AcceptanceChanged { get; private set; }
        private readonly string _initialAcceptanceText = "";

        // Edição de HH: estimado sempre; realizado só quando o estado é Closed.
        public bool HoursEnabled { get; }
        public double? EstimatedHours { get; private set; }
        public double? CompletedHours { get; private set; }
        public bool HoursChanged { get; private set; }
        private readonly double? _initialEstimate;
        private readonly double? _initialCompleted;
        private bool _doneVisible;
        /// <summary>HH Realizado que a tela sugeriu ao encerrar; vazio = nada sugerido.</summary>
        private string _doneSuggested = "";

        /// <summary>
        /// Encerrar exige HH Realizado. Vazio, sugere o Estimado aqui mesmo, à vista para corrigir:
        /// pelo BackLogs o card não está na tela, e a sugestão do arrasto passaria despercebida.
        /// </summary>
        private void SuggestDoneHours()
        {
            var encerra = StateCombo.SelectedItem is string s && TfsSprintWindow.IsClosedState(s);
            if (encerra && DoneHoursBox.Text.Trim() is "" or "0")
                DoneHoursBox.Text = _doneSuggested = EstHoursBox.Text.Trim();
            else if (!encerra && _doneSuggested.Length > 0)
            {
                // Desistiu de encerrar: desfaz só o que a tela colocou.
                if (DoneHoursBox.Text.Trim() == _doneSuggested)
                    DoneHoursBox.Text = _initialCompleted?.ToString("0.##") ?? "";
                _doneSuggested = "";
            }
        }
        private readonly Action? _onTramite;

        /// <summary>
        /// De onde o "Buscar" lê: o destino do projeto. Lia sempre do DevOps — num projeto do
        /// GitProject, trazia a descrição do work item de mesmo número e a gravava na issue.
        /// Nulo = sem servidor para buscar.
        /// </summary>
        private readonly INxBoardSource? _source;
        private readonly string _objectKind;

        private void OnTramiteClick(object sender, RoutedEventArgs e) => _onTramite?.Invoke();

        public TaskDescriptionEditWindow(ProjectTask task,
            System.Collections.Generic.IReadOnlyList<string>? people = null, string? currentOwner = null,
            bool enableNameEdit = false, string? objectKind = null,
            bool enableHours = false, double? estimate = null, double? completed = null, string? state = null,
            System.Collections.Generic.IReadOnlyList<(string Name, string Path)>? sprints = null, string? currentIteration = null,
            bool enableBlocked = false, bool currentBlocked = false,
            System.Collections.Generic.IReadOnlyList<string>? states = null, string? currentState = null,
            System.Collections.Generic.IReadOnlyList<(string Title, int Id)>? features = null, int currentFeatureId = 0,
            bool enableStartDate = false, DateTime? currentStartDate = null,
            string? epicTitle = null, string? projectTitle = null,
            bool enableAcceptance = false, string? acceptanceHtml = null,
            bool enableUnplanned = false, bool currentUnplanned = false, string? unplannedTag = null,
            string? datesInfo = null, Action? onTramite = null,
            bool enableFinishDate = false, DateTime? currentFinishDate = null,
            string? parentInfo = null,
            System.Collections.Generic.IReadOnlyList<(int Id, string Text)>? parentLinks = null, Action<int>? onOpenWorkItem = null,
            System.Collections.Generic.IReadOnlyList<TfsAttachmentService.TfsAttachmentInfo>? attachments = null,
            Action<TfsAttachmentService.TfsAttachmentInfo>? onOpenAttachment = null,
            Func<TfsAttachmentService.TfsAttachmentInfo, System.Threading.Tasks.Task<bool>>? onRemoveAttachment = null,
            INxBoardSource? source = null)
        {
            InitializeComponent();
            _task = task;
            _source = source;
            _objectKind = objectKind ?? "Story";
            // Título da janela conforme o objeto (Story/Task) quando informado; senão o padrão.
            Title = objectKind switch
            {
                "Story"   => AppStrings.Get("Desc_EditStory"),
                "Task"    => AppStrings.Get("Desc_EditTask"),
                "Feature" => AppStrings.Get("Desc_EditFeature"),
                "Epic"    => AppStrings.Get("Desc_EditEpic"),
                _ => AppStrings.Get("Desc_Title")
            };
            // O cabecalho repete o TIPO junto do nome: a mesma janela edita Story, Task,
            // Feature e EPIC, e so o nome nao deixa claro o que esta aberto.
            var kindLabel = objectKind switch
            {
                "Story"   => AppStrings.Get("Desc_KindStory"),
                "Task"    => AppStrings.Get("Desc_KindTask"),
                "Feature" => AppStrings.Get("Desc_KindFeature"),
                "Epic"    => AppStrings.Get("Desc_KindEpic"),
                _ => ""
            };
            TitleText.Text = string.IsNullOrEmpty(kindLabel)
                ? AppStrings.Get("Desc_TitleFormat", task.Name)
                : AppStrings.Get("Desc_TitleKindFormat", kindLabel, task.Name);
            // Id do DevOps. Atividade ainda sem id (criada aqui, nao gravada) nao tem o que copiar.
            _copyId = task.TfsId ?? 0;
            if (_copyId > 0)
            {
                IdText.Text = $"#{_copyId}";
                IdText.Visibility = Visibility.Visible;
            }
            _html = task.Description ?? string.Empty;

            // Ancestralidade (Feature): EPIC pai e Work Item "Project", só leitura.
            var hasEpic = !string.IsNullOrWhiteSpace(epicTitle);
            var hasProj = !string.IsNullOrWhiteSpace(projectTitle);
            if (hasEpic || hasProj)
            {
                AncestryPanel.Visibility = Visibility.Visible;
                ProjectText.Text = hasProj ? "🗂 " + projectTitle : string.Empty;
                ProjectText.Visibility = hasProj ? Visibility.Visible : Visibility.Collapsed;
                EpicText.Text = hasEpic ? "🏔 " + epicTitle : string.Empty;
                EpicText.Visibility = hasEpic ? Visibility.Visible : Visibility.Collapsed;
            }

            AcceptanceHtml = acceptanceHtml ?? string.Empty;
            if (enableAcceptance)
            {
                AcceptanceEnabled = true;
                AcceptancePanel.Visibility = Visibility.Visible;
                _initialAcceptanceText = TfsImportService.ToPlainTextPublic(AcceptanceHtml);
                AcceptanceBox.Text = _initialAcceptanceText;
            }

            _initialName = task.Name ?? string.Empty;
            EditedName = _initialName;
            if (enableNameEdit)
            {
                NameEnabled = true;
                NamePanel.Visibility = Visibility.Visible;
                NameBox.Text = _initialName;
            }

            // Cadeia de pais no DevOps (so consulta): a Task pode estar ligada a Story, Feature...
            if (parentLinks is { Count: > 0 } && onOpenWorkItem != null)
            {
                // Cada nivel e um link: clicar abre aquele work item no Azure DevOps.
                ParentText.Inlines.Clear();
                for (var i = 0; i < parentLinks.Count; i++)
                {
                    if (i > 0) ParentText.Inlines.Add(new System.Windows.Documents.LineBreak());
                    var (wid, text) = parentLinks[i];
                    var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text))
                    {
                        ToolTip = $"Abrir #{wid} no Azure DevOps"
                    };
                    link.Click += (_, _) => onOpenWorkItem(wid);
                    ParentText.Inlines.Add(link);
                }
                ParentPanel.Visibility = Visibility.Visible;
            }
            else if (!string.IsNullOrWhiteSpace(parentInfo))
            {
                ParentText.Text = parentInfo;
                ParentPanel.Visibility = Visibility.Visible;
            }

            // Anexos (lista completa; o card so mostra ate 2).
            if (attachments is { Count: > 0 } && onOpenAttachment != null)
            {
                var current = attachments.ToList();
                void RenderAttachmentLinks()
                {
                    AttachmentsHeader.Text = "\U0001F4CE Anexos (" + current.Count + "):";
                    AttachmentsText.Inlines.Clear();
                    for (var i = 0; i < current.Count; i++)
                    {
                        if (i > 0) AttachmentsText.Inlines.Add(new System.Windows.Documents.LineBreak());
                        var att = current[i];
                        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(att.Name))
                        {
                            ToolTip = onRemoveAttachment != null
                                ? "Clique para baixar do Azure DevOps \u00B7 bot\u00E3o direito para excluir"
                                : "Clique para baixar do Azure DevOps"
                        };
                        link.Click += (_, _) => onOpenAttachment(att);
                        if (onRemoveAttachment != null)
                        {
                            var menu = new ContextMenu();
                            var del = new MenuItem { Header = "Excluir anexo do TFS" };
                            del.Click += async (_, _) =>
                            {
                                if (!await onRemoveAttachment(att)) return;
                                current.Remove(att);
                                if (current.Count == 0) AttachmentsPanel.Visibility = Visibility.Collapsed;
                                else RenderAttachmentLinks();
                            };
                            menu.Items.Add(del);
                            link.ContextMenu = menu;
                        }
                        AttachmentsText.Inlines.Add(link);
                    }
                }
                RenderAttachmentLinks();
                AttachmentsPanel.Visibility = Visibility.Visible;
            }

            // Tramite (comentario do DevOps): o botao do card foi movido para ca.
            _onTramite = onTramite;
            if (onTramite != null) TramiteBtn.Visibility = Visibility.Visible;

            // Datas so para consulta: quem edita quer saber ha quanto tempo o item esta parado
            // no estado atual sem precisar voltar ao board (o card mostra isso no hint).
            if (!string.IsNullOrWhiteSpace(datesInfo))
            {
                DatesText.Text = datesInfo;
                DatesText.Visibility = Visibility.Visible;
            }

            _initialEstimate = estimate;
            _initialCompleted = completed;
            EstimatedHours = estimate;
            CompletedHours = completed;
            if (enableHours)
            {
                HoursEnabled = true;
                HoursPanel.Visibility = Visibility.Visible;
                EstHoursBox.Text = estimate.HasValue ? estimate.Value.ToString("0.##") : string.Empty;
                // HH Realizado fica SEMPRE editavel junto com o Estimado. Antes so aparecia com
                // o item Closed, e quem estava corrigindo um encerramento (voltar para Active,
                // ajustar as horas e fechar de novo) ficava sem como mexer no Realizado.
                _doneVisible = true;
                DoneHoursLabel.Visibility = Visibility.Visible;
                DoneHoursBox.Visibility = Visibility.Visible;
                DoneHoursBox.Text = completed.HasValue ? completed.Value.ToString("0.##") : string.Empty;
            }

            _initialIteration = currentIteration ?? string.Empty;
            SelectedIteration = _initialIteration;
            if (sprints != null && sprints.Count > 0)
            {
                SprintEnabled = true;
                SprintPanel.Visibility = Visibility.Visible;
                foreach (var s in sprints) SprintCombo.Items.Add(new ComboBoxItem { Content = s.Name, Tag = s.Path });
                var sel = SprintCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _initialIteration);
                if (sel != null) SprintCombo.SelectedItem = sel;
            }

            _initialFinishDate = currentFinishDate;
            SelectedFinishDate = currentFinishDate;
            if (enableFinishDate)
            {
                FinishDateEnabled = true;
                FinishDatePanel.Visibility = Visibility.Visible;
                FinishDatePicker.SelectedDate = currentFinishDate;
            }

            _initialStartDate = currentStartDate;
            SelectedStartDate = currentStartDate;
            if (enableStartDate)
            {
                StartDateEnabled = true;
                StartDatePanel.Visibility = Visibility.Visible;
                StartDatePicker.SelectedDate = currentStartDate;
                // Na Task e a "Data Inicio Prevista" (mesmo Data_Inicio do cronograma); o arrasto
                // para Active so a preenche quando esta vazia. Na Story continua "Data de Inicio".
                if (objectKind == "Task")
                    StartDateLabel.SetResourceReference(TextBlock.TextProperty, "Desc_StartDateActive");
            }

            _initialFeatureId = currentFeatureId;
            SelectedFeatureId = currentFeatureId;
            if (features != null && features.Count > 0)
            {
                FeatureEnabled = true;
                FeaturePanel.Visibility = Visibility.Visible;
                foreach (var f in features) FeatureCombo.Items.Add(new ComboBoxItem { Content = f.Title, Tag = f.Id });
                var sel = FeatureCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == currentFeatureId);
                if (sel != null) FeatureCombo.SelectedItem = sel;
            }

            _initialState = currentState ?? string.Empty;
            SelectedState = _initialState;
            if (states != null && states.Count > 0)
            {
                StateEnabled = true;
                StatePanel.Visibility = Visibility.Visible;
                foreach (var s in states) StateCombo.Items.Add(s);
                StateCombo.SelectedItem = states.FirstOrDefault(s => string.Equals(s, _initialState, StringComparison.OrdinalIgnoreCase));
                if (objectKind == "Task" && HoursEnabled)
                    StateCombo.SelectionChanged += (_, _) => SuggestDoneHours();
            }

            _initialBlocked = currentBlocked;
            Blocked = currentBlocked;
            if (enableBlocked)
            {
                BlockedEnabled = true;
                BlockedCheck.Visibility = Visibility.Visible;
                BlockedCheck.IsChecked = currentBlocked;
            }

            // NP e uma tag da Task no DevOps (nome configuravel): o rotulo mostra o nome real.
            _initialUnplanned = currentUnplanned;
            Unplanned = currentUnplanned;
            if (enableUnplanned)
            {
                UnplannedEnabled = true;
                UnplannedCheck.Content = AppStrings.Get("Desc_Unplanned",
                    string.IsNullOrWhiteSpace(unplannedTag) ? "NP" : unplannedTag);
                UnplannedCheck.Visibility = Visibility.Visible;
                UnplannedCheck.IsChecked = currentUnplanned;
            }
            TagsPanel.Visibility = enableBlocked || enableUnplanned ? Visibility.Visible : Visibility.Collapsed;

            _initialOwner = currentOwner ?? string.Empty;
            SelectedOwner = _initialOwner;
            if (people != null)
            {
                OwnerEnabled = true;
                OwnerPanel.Visibility = Visibility.Visible;
                foreach (var p in people) OwnerCombo.Items.Add(p);
                OwnerCombo.Text = _initialOwner;
            }

            if (task.TfsId is not > 0 || _source == null)
                FetchBtn.IsEnabled = false;

            if (!string.IsNullOrWhiteSpace(_html))
                _pendingPreview = true;

            InitWebViewAsync();
        }

        private async void InitWebViewAsync()
        {
            try
            {
                await WebView.EnsureCoreWebView2Async();
                _webViewReady = true;
                SetupWebViewAuth();

                if (_pendingPreview)
                    ShowPreview();
                else
                    ShowEditWysiwyg();
            }
            catch
            {
                PreviewModeBtn.IsEnabled = false;
                EditModeBtn.IsEnabled = false;
            }
        }

        private void SetupWebViewAuth()
        {
            if (!_webViewReady) return;

            try
            {
                var options = TfsConnectionStore.Load("NXProject.Community");
                if (string.IsNullOrWhiteSpace(options.PersonalAccessToken)) return;

                var authValue = Convert.ToBase64String(
                    Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken));

                WebView.CoreWebView2.AddWebResourceRequestedFilter(
                    "https://*.visualstudio.com/*", CoreWebView2WebResourceContext.All);
                WebView.CoreWebView2.AddWebResourceRequestedFilter(
                    "https://dev.azure.com/*", CoreWebView2WebResourceContext.All);

                WebView.CoreWebView2.WebResourceRequested += (_, e) =>
                {
                    e.Request.Headers.SetHeader("Authorization", "Basic " + authValue);
                };
            }
            catch { }
        }

        private async void ShowPreview()
        {
            if (_editingInWebView && _webViewReady)
            {
                var result = await WebView.ExecuteScriptAsync("document.body.innerHTML");
                _html = System.Text.Json.JsonSerializer.Deserialize<string>(result) ?? _html;
            }

            _editingInWebView = false;
            PreviewModeBtn.FontWeight = FontWeights.Bold;
            EditModeBtn.FontWeight = FontWeights.Normal;

            if (_webViewReady)
                LoadHtmlInWebView(_html);
        }

        private void ShowEditWysiwyg()
        {
            _editingInWebView = true;
            EditModeBtn.FontWeight = FontWeights.Bold;
            PreviewModeBtn.FontWeight = FontWeights.Normal;

            if (_webViewReady)
                LoadHtmlInWebViewEditable(_html);
        }

        private static string BuildCss(bool editable = false) =>
            $"body{{font-family:Segoe UI,sans-serif;font-size:13px;color:#1f1f1f;background:#ffffff;padding:16px;margin:0;line-height:1.5{(editable ? ";outline:none" : "")}}}" +
            "img{max-width:100%;height:auto}" +
            "table{border-collapse:collapse}" +
            "td,th{border:1px solid #ccc;padding:4px 8px}" +
            "th{background:#f0f0f0}" +
            "code{background:#f4f4f4;padding:1px 4px;border-radius:3px}" +
            "p{margin:0 0 8px 0}";

        private void LoadHtmlInWebView(string html)
        {
            var page = string.IsNullOrWhiteSpace(html)
                ? "<html><body style='font-family:Segoe UI,sans-serif;color:#666;background:#ffffff;padding:16px'><i>" + AppStrings.Get("Desc_NoDescription") + "</i></body></html>"
                : $"<html><head><meta charset='utf-8'/><style>{BuildCss()}</style></head><body>{html}</body></html>";

            WebView.CoreWebView2.NavigateToString(page);
        }

        private void LoadHtmlInWebViewEditable(string html)
        {
            var body = string.IsNullOrWhiteSpace(html) ? "" : html;
            var page = $"<html><head><meta charset='utf-8'/><style>{BuildCss(editable: true)}</style></head>" +
                       $"<body contenteditable='true'>{body}</body></html>";

            WebView.CoreWebView2.NavigateToString(page);
        }

        private void OnPreviewMode(object sender, RoutedEventArgs e) => ShowPreview();
        private void OnEditMode(object sender, RoutedEventArgs e) => ShowEditWysiwyg();

        private async void OnFetchFromDevOpsClick(object sender, RoutedEventArgs e)
        {
            FetchBtn.IsEnabled = false;
            FetchStatus.Text = AppStrings.Get("Desc_Fetching");
            try
            {
                if (_source == null) return;
                var html = (await _source.LoadItemDetailsAsync(_task.TfsId!.Value, _objectKind)).DescriptionHtml;
                _html = html ?? string.Empty;
                FetchStatus.Text = string.IsNullOrWhiteSpace(_html)
                    ? AppStrings.Get("Desc_Empty")
                    : AppStrings.Get("Desc_Loaded");

                if (_webViewReady)
                {
                    if (_editingInWebView)
                        LoadHtmlInWebViewEditable(_html);
                    else
                        LoadHtmlInWebView(_html);
                }
            }
            catch (Exception ex)
            {
                FetchStatus.Text = AppStrings.Get("Desc_FetchError", ex.Message);
            }
            finally
            {
                FetchBtn.IsEnabled = _task.TfsId is > 0 && _source != null;
            }
        }

        // Texto simples -> HTML (o campo do DevOps é HTML). Cada linha vira um <div>.
        private static string PlainTextToHtml(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder();
            foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            {
                var safe = System.Net.WebUtility.HtmlEncode(line);
                sb.Append("<div>").Append(string.IsNullOrEmpty(safe) ? "<br>" : safe).Append("</div>");
            }
            return sb.ToString();
        }

        private async void OnSaveClick(object sender, RoutedEventArgs e)
        {
            if (_editingInWebView && _webViewReady)
            {
                var result = await WebView.ExecuteScriptAsync("document.body.innerHTML");
                _html = System.Text.Json.JsonSerializer.Deserialize<string>(result) ?? _html;
            }

            _task.Description = _html.Trim();
            if (AcceptanceEnabled)
            {
                // Só marca alteração se o texto mudou — assim um HTML rico já existente
                // no DevOps não é sobrescrito quando o usuário nem tocou no campo.
                var acText = (AcceptanceBox.Text ?? string.Empty).TrimEnd();
                AcceptanceChanged = !string.Equals(acText, _initialAcceptanceText.TrimEnd(), StringComparison.Ordinal);
                if (AcceptanceChanged) AcceptanceHtml = PlainTextToHtml(acText);
            }
            if (NameEnabled)
            {
                var name = (NameBox.Text ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    MessageBox.Show(this, AppStrings.Get("Desc_NameRequired"), "NXProject",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                EditedName = name;
                NameChanged = !string.Equals(name, _initialName.Trim(), StringComparison.Ordinal);
            }
            if (OwnerEnabled)
            {
                SelectedOwner = (OwnerCombo.Text ?? string.Empty).Trim();
                OwnerChanged = !string.Equals(SelectedOwner, _initialOwner.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            if (SprintEnabled && SprintCombo.SelectedItem is ComboBoxItem si)
            {
                SelectedIteration = (string)si.Tag;
                IterationChanged = !string.Equals(SelectedIteration, _initialIteration, StringComparison.OrdinalIgnoreCase);
            }
            if (BlockedEnabled)
            {
                Blocked = BlockedCheck.IsChecked == true;
                BlockedChanged = Blocked != _initialBlocked;
            }
            if (UnplannedEnabled)
            {
                Unplanned = UnplannedCheck.IsChecked == true;
                UnplannedChanged = Unplanned != _initialUnplanned;
            }
            if (StateEnabled && StateCombo.SelectedItem is string ss)
            {
                SelectedState = ss;
                StateWasChanged = !string.Equals(SelectedState, _initialState, StringComparison.OrdinalIgnoreCase);
            }
            if (FeatureEnabled && FeatureCombo.SelectedItem is ComboBoxItem fi)
            {
                SelectedFeatureId = (int)fi.Tag;
                FeatureChanged = SelectedFeatureId != _initialFeatureId;
            }
            if (StartDateEnabled)
            {
                SelectedStartDate = StartDatePicker.SelectedDate?.Date;
                StartDateChanged = SelectedStartDate != _initialStartDate?.Date;
            }
            if (FinishDateEnabled)
            {
                SelectedFinishDate = FinishDatePicker.SelectedDate?.Date;
                FinishDateChanged = SelectedFinishDate != _initialFinishDate?.Date;
            }
            if (HoursEnabled)
            {
                double? ParseHours(string? txt, out bool bad)
                {
                    bad = false;
                    var t = (txt ?? string.Empty).Trim().Replace(',', '.');
                    if (t.Length == 0) return null;
                    if (double.TryParse(t, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0)
                        return v;
                    bad = true; return null;
                }
                var est = ParseHours(EstHoursBox.Text, out var badEst);
                bool badDone = false;
                double? done = _doneVisible ? ParseHours(DoneHoursBox.Text, out badDone) : null;
                if (badEst || badDone)
                {
                    MessageBox.Show(this, AppStrings.Get("Desc_HoursInvalid"), "NXProject",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                EstimatedHours = est;
                CompletedHours = done;
                bool Diff(double? a, double? b) => (a ?? -1) != (b ?? -1);
                HoursChanged = Diff(est, _initialEstimate) || (_doneVisible && Diff(done, _initialCompleted));
            }
            DialogResult = true;
            Close();
        }
    }
}
