// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NXProject.Models;

namespace NXProject.Services
{
    /// <summary>
    /// Importa um projeto do Azure DevOps / TFS via API REST (PAT) montando a
    /// hierarquia Project -> Epic -> Feature -> Story. Tarefas (Task) sao ignoradas.
    ///
    /// Cada Story recebe o esforco (campo "HH Estimado") convertido de horas para
    /// dias uteis. Se a Story tem data de inicio ("Data_Inicio"), a barra comeca
    /// nela e conta os dias uteis a partir dai; se tem data de fim ("Data_Fim"),
    /// ela e usada diretamente. Sem data de inicio, as Stories sao encadeadas em
    /// sequencia a partir da data do projeto.
    /// </summary>
    public static class TfsImportService
    {
        private const string ApiVersion = "api-version=6.0";
        private static readonly HttpClient DefaultHttp = new();
        private static HttpClient Http = DefaultHttp;

        /// <summary>
        /// Só para teste: troca o HTTP por um servidor falso, para provar o que a carga PEDE ao
        /// DevOps (ex.: os estados vêm do processo, não de uma lista fixa). Dispose restaura.
        /// </summary>
        internal static IDisposable UseHttpForTests(HttpMessageHandler handler)
        {
            Http = new HttpClient(handler);
            return new RestoreHttp();
        }

        private sealed class RestoreHttp : IDisposable
        {
            public void Dispose() => Http = DefaultHttp;
        }

        public sealed record OnlineChildTaskInfo(
            int Id,
            string Name,
            string Type,
            string State,
            string Tags,
            string Description,
            string LastHistory)
        {
            public string IdText => $"#{Id}";
            /// <summary>Responsavel (System.AssignedTo, nome de exibicao).</summary>
            public string AssignedTo { get; init; } = "";
            /// <summary>HH Estimado (Microsoft.VSTS.Scheduling.OriginalEstimate).</summary>
            public double? EstimateHours { get; init; }
            /// <summary>HH Realizado (Microsoft.VSTS.Scheduling.CompletedWork).</summary>
            public double? CompletedHours { get; init; }
            /// <summary>Data de inicio (campo configurado, padrao Data_Inicio).</summary>
            public DateTime? StartDate { get; init; }
            /// <summary>Data alvo (campo configurado, padrao Data_Fim).</summary>
            public DateTime? FinishDate { get; init; }
            /// <summary>Caminho da iteracao (sprint) no DevOps.</summary>
            public string IterationPath { get; init; } = "";
            /// <summary>Desde quando o item esta no estado atual (Microsoft.VSTS.Common.StateChangeDate).
            /// E um instante de verdade (nao um campo so-data), entao vai para o fuso local.</summary>
            public DateTime? StateChangeDate { get; init; }
            /// <summary>Nome da sprint: ultimo trecho do IterationPath (o caminho inteiro nao cabe na grade).</summary>
            public string SprintName => string.IsNullOrWhiteSpace(IterationPath)
                ? "" : IterationPath.Split('\\').Last();
        }

        /// <summary>
        /// Pessoa do servidor. <paramref name="Login"/> só existe no GitHub, e é ele que o sync
        /// usa para achar a conta (nome de exibição pode faltar ou repetir).
        /// </summary>
        public sealed record DevOpsUserInfo(string Name, string Email, string Login = "");

        public sealed record DevOpsTeamInfo(string Id, string Name);

        private sealed record TfsAuthContext(
            string OrgBase,
            string TeamProject,
            AuthenticationHeaderValue Authorization);

        private static TfsAuthContext CreateTfsAuthContext(
            TfsConnectionOptions options,
            string purpose,
            bool requireTeamProject = true)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            var orgBase = options.OrganizationUrl?.Trim().TrimEnd('/') ?? string.Empty;
            var project = options.TeamProject?.Trim() ?? string.Empty;
            var pat = options.PersonalAccessToken?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(orgBase) ||
                (requireTeamProject && string.IsNullOrWhiteSpace(project)) ||
                string.IsNullOrWhiteSpace(pat))
            {
                throw new InvalidOperationException(
                    requireTeamProject
                        ? $"Conexão DevOps incompleta para {purpose}: informe URL, Team Project e PAT."
                        : $"Conexão DevOps incompleta para {purpose}: informe URL e PAT.");
            }

            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat)));
            return new TfsAuthContext(orgBase, project, auth);
        }

        // ── Query (Shared Queries do Azure DevOps) ───────────────────────────
        // Roda as queries salvas no proprio DevOps (a WIQL executa no servidor, entao
        // qualquer filtro/campo custom funciona) e exibe o resultado com COLUNAS DINAMICAS:
        // as colunas vem da definicao da query e os itens sao lidos com $expand=all, de modo
        // que campos que o NX nem modela aparecem como texto, sem precisar de mapeamento.
        private const string QueryApiVersion = "api-version=7.0";

        public sealed record DevOpsQueryNode(
            string Id, string Name, string Path, bool IsFolder, string? QueryType,
            string? Author,
            System.Collections.Generic.List<DevOpsQueryNode> Children);

        public sealed record DevOpsQueryColumn(string ReferenceName, string Name);

        public sealed record DevOpsQueryRunResult(
            string QueryType,
            System.Collections.Generic.List<DevOpsQueryColumn> Columns,
            System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, string>> Rows,
            System.Collections.Generic.List<int> Ids);

        /// <summary>Lista a árvore de queries salvas (My Queries + Shared Queries) do projeto.</summary>
        public static async Task<System.Collections.Generic.List<DevOpsQueryNode>> ListQueriesAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "listar queries salvas");
            var url = $"{ctx.OrgBase}/{Uri.EscapeDataString(ctx.TeamProject)}/_apis/wit/queries?$depth=2&$expand=all&{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var list = new System.Collections.Generic.List<DevOpsQueryNode>();
            if (doc.RootElement.TryGetProperty("value", out var vals))
                foreach (var el in vals.EnumerateArray())
                    list.Add(ParseQueryNode(el));
            return list;
        }

        private static DevOpsQueryNode ParseQueryNode(JsonElement el)
        {
            var id = el.TryGetProperty("id", out var ip) ? ip.GetString() ?? "" : "";
            var name = el.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
            var path = el.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
            var isFolder = el.TryGetProperty("isFolder", out var fp) && fp.ValueKind == JsonValueKind.True;
            string? qType = el.TryGetProperty("queryType", out var qp) ? qp.GetString() : null;
            // Autor: preferir quem criou; se o DevOps não trouxe (comum), usar o último que modificou.
            string? author = ReadIdentityDisplay(el, "createdBy") ?? ReadIdentityDisplay(el, "lastModifiedBy");
            var children = new System.Collections.Generic.List<DevOpsQueryNode>();
            if (el.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                foreach (var c in ch.EnumerateArray())
                    children.Add(ParseQueryNode(c));
            return new DevOpsQueryNode(id, name, path, isFolder, qType, author, children);
        }

        private static string? ReadIdentityDisplay(JsonElement el, string prop)
        {
            if (el.TryGetProperty(prop, out var idn) && idn.ValueKind == JsonValueKind.Object
                && idn.TryGetProperty("displayName", out var dn))
            {
                var s = dn.GetString();
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
            return null;
        }

        /// <summary>
        /// Todos os campos da organização, como colunas possíveis para a query — é o que alimenta
        /// o "Column options" do editor. Vem do mesmo endpoint que o detector de campos usa.
        /// </summary>
        public static async Task<System.Collections.Generic.List<DevOpsQueryColumn>>
            ListOrganizationFieldsAsync(TfsConnectionOptions options, CancellationToken ct = default)
        {
            var list = new System.Collections.Generic.List<DevOpsQueryColumn>();
            var ctx = CreateTfsAuthContext(options, "listar campos", requireTeamProject: false);
            var url = $"{ctx.OrgBase}/_apis/wit/fields?{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("value", out var vals)) return list;
            foreach (var f in vals.EnumerateArray())
            {
                var rn = f.TryGetProperty("referenceName", out var r) ? r.GetString() ?? "" : "";
                var nm = f.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!string.IsNullOrEmpty(rn)) list.Add(new DevOpsQueryColumn(rn, nm));
            }
            return list.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>Texto WIQL de uma query salva, do jeito que o DevOps guarda.</summary>
        public sealed record DevOpsQueryWiql(string Name, string Wiql, string QueryType, bool IsFolder);

        /// <summary>
        /// Lê a definição de uma query salva para edição: nome, tipo e o WIQL. É o mesmo endpoint
        /// que a execução já usa ($expand=all), então não custa chamada nova no servidor.
        /// </summary>
        public static async Task<DevOpsQueryWiql> LoadQueryWiqlAsync(
            TfsConnectionOptions options, string queryId, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "ler query");
            var proj = Uri.EscapeDataString(ctx.TeamProject);
            var url = $"{ctx.OrgBase}/{proj}/_apis/wit/queries/{queryId}?$expand=all&{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";
            var folder = r.TryGetProperty("isFolder", out var f) && f.ValueKind == JsonValueKind.True;
            return new DevOpsQueryWiql(S("name"), S("wiql"), S("queryType"), folder);
        }

        /// <summary>
        /// Executa um WIQL avulso (o texto que a pessoa editou), sem gravar nada no DevOps —
        /// é a prévia do "Executar" do editor. As colunas vêm do SELECT que o próprio servidor
        /// devolve; o resto do caminho é o mesmo da query salva.
        /// </summary>
        public static async Task<DevOpsQueryRunResult> RunWiqlTextAsync(
            TfsConnectionOptions options, string wiql,
            System.Collections.Generic.IReadOnlyList<DevOpsQueryColumn>? chosenColumns = null,
            CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "executar WIQL");
            var proj = Uri.EscapeDataString(ctx.TeamProject);
            var columns = new System.Collections.Generic.List<DevOpsQueryColumn>();
            var ids = new System.Collections.Generic.List<int>();

            var body = JsonSerializer.Serialize(new { query = wiql });
            using (var req = new HttpRequestMessage(HttpMethod.Post,
                       $"{ctx.OrgBase}/{proj}/_apis/wit/wiql?{QueryApiVersion}")
                   { Content = new StringContent(body, Encoding.UTF8, "application/json") })
            {
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    // O DevOps diz exatamente o que está errado no WIQL (campo inexistente,
                    // sintaxe, operador inválido): essa mensagem vale mais que um HTTP 400.
                    string msg;
                    try
                    {
                        using var err = JsonDocument.Parse(text);
                        msg = err.RootElement.TryGetProperty("message", out var m)
                            ? m.GetString() ?? text : text;
                    }
                    catch { msg = text; }
                    throw new InvalidOperationException(msg);
                }
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("columns", out var cols) && cols.ValueKind == JsonValueKind.Array)
                    foreach (var c in cols.EnumerateArray())
                        columns.Add(new DevOpsQueryColumn(
                            c.TryGetProperty("referenceName", out var rn) ? rn.GetString() ?? "" : "",
                            c.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : ""));
                // Flat traz workItems; arvore/one-hop traz workItemRelations (achatamos no alvo).
                if (root.TryGetProperty("workItems", out var wis) && wis.ValueKind == JsonValueKind.Array)
                    foreach (var w in wis.EnumerateArray())
                        if (w.TryGetProperty("id", out var idp)) ids.Add(idp.GetInt32());
                else if (root.TryGetProperty("workItemRelations", out var rels) && rels.ValueKind == JsonValueKind.Array)
                    foreach (var rel in rels.EnumerateArray())
                        if (rel.TryGetProperty("target", out var tgt) && tgt.TryGetProperty("id", out var tid))
                            ids.Add(tid.GetInt32());
            }
            // Colunas escolhidas na tela vencem as do SELECT: e o "Column options" do DevOps,
            // so que sem precisar reescrever o WIQL para ver outro campo.
            var shownColumns = chosenColumns is { Count: > 0 }
                ? chosenColumns.ToList()
                : (columns.Count > 0 ? columns : new System.Collections.Generic.List<DevOpsQueryColumn>
                    { new("System.Id", "ID") });
            var uniqueIds = ids.Distinct().ToList();
            var rows = await LoadQueryRowsAsync(ctx, shownColumns, uniqueIds, ct);
            return new DevOpsQueryRunResult("flat", shownColumns, rows, uniqueIds);
        }

        /// <summary>
        /// Grava o WIQL editado na query salva do DevOps. Afeta TODO MUNDO que usa a query
        /// compartilhada — por isso a tela confirma antes, e só chega aqui com confirmação.
        /// </summary>
        public static async Task<(bool Ok, string Message)> SaveQueryWiqlAsync(
            TfsConnectionOptions options, string queryId, string wiql,
            System.Collections.Generic.IReadOnlyList<DevOpsQueryColumn>? columns = null,
            CancellationToken ct = default)
        {
            try
            {
                var ctx = CreateTfsAuthContext(options, "gravar query");
                var proj = Uri.EscapeDataString(ctx.TeamProject);
                var url = $"{ctx.OrgBase}/{proj}/_apis/wit/queries/{queryId}?{QueryApiVersion}";
                // Colunas entram no mesmo PATCH quando a tela mandou: no DevOps elas fazem
                // parte da definicao da query, nao da execucao.
                var body = columns is { Count: > 0 }
                    ? JsonSerializer.Serialize(new
                      {
                          wiql,
                          columns = columns.Select(c => new { referenceName = c.ReferenceName }).ToArray()
                      })
                    : JsonSerializer.Serialize(new { wiql });
                using var req = new HttpRequestMessage(HttpMethod.Patch, url)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode) return (true, "");
                try
                {
                    using var err = JsonDocument.Parse(text);
                    return (false, err.RootElement.TryGetProperty("message", out var m)
                        ? m.GetString() ?? text : text);
                }
                catch { return (false, $"HTTP {(int)resp.StatusCode}: {text}"); }
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Executa uma query salva (por id) e devolve colunas + linhas (flat).
        /// Para query de árvore/one-hop, achata pelos itens-alvo.</summary>
        public static async Task<DevOpsQueryRunResult> RunSavedQueryAsync(
            TfsConnectionOptions options, string queryId, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "executar query");
            var proj = Uri.EscapeDataString(ctx.TeamProject);

            // 1) Definição: colunas exibidas + tipo da query.
            var columns = new System.Collections.Generic.List<DevOpsQueryColumn>();
            var queryType = "flat";
            var defUrl = $"{ctx.OrgBase}/{proj}/_apis/wit/queries/{queryId}?$expand=all&{QueryApiVersion}";
            using (var req = new HttpRequestMessage(HttpMethod.Get, defUrl))
            {
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("queryType", out var qt))
                    queryType = qt.GetString() ?? "flat";
                if (doc.RootElement.TryGetProperty("columns", out var cols) && cols.ValueKind == JsonValueKind.Array)
                    foreach (var c in cols.EnumerateArray())
                        columns.Add(new DevOpsQueryColumn(
                            c.TryGetProperty("referenceName", out var rn) ? rn.GetString() ?? "" : "",
                            c.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : ""));
            }
            if (columns.Count == 0)
                columns.Add(new DevOpsQueryColumn("System.Id", "ID"));

            // 2) Executa a query (por id) → lista de ids.
            var ids = new System.Collections.Generic.List<int>();
            var runUrl = $"{ctx.OrgBase}/{proj}/_apis/wit/wiql/{queryId}?{QueryApiVersion}";
            using (var req = new HttpRequestMessage(HttpMethod.Get, runUrl))
            {
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("workItems", out var wi) && wi.ValueKind == JsonValueKind.Array)
                {
                    foreach (var w in wi.EnumerateArray())
                        if (w.TryGetProperty("id", out var idp)) ids.Add(idp.GetInt32());
                }
                else if (doc.RootElement.TryGetProperty("workItemRelations", out var rels) && rels.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in rels.EnumerateArray())
                        if (r.TryGetProperty("target", out var tg) && tg.ValueKind == JsonValueKind.Object
                            && tg.TryGetProperty("id", out var tid))
                        {
                            var v = tid.GetInt32();
                            if (!ids.Contains(v)) ids.Add(v);
                        }
                }
            }

            // 3) Lê os campos e monta as linhas (mesmo caminho do WIQL avulso do editor).
            var rowsOnly = await LoadQueryRowsAsync(ctx, columns, ids, ct);
            return new DevOpsQueryRunResult(queryType, columns, rowsOnly, ids);
        }

        /// <summary>
        /// Lê os campos das colunas pedidas para a lista de ids (em lotes de 200, com
        /// $expand=all) e devolve uma linha por id, na ordem recebida. Serve tanto à query salva
        /// quanto ao WIQL editado na tela — o que muda entre os dois é só como os ids chegaram.
        /// </summary>
        private static async Task<System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, string>>>
            LoadQueryRowsAsync(TfsAuthContext ctx,
                System.Collections.Generic.IReadOnlyList<DevOpsQueryColumn> columns,
                System.Collections.Generic.List<int> ids, CancellationToken ct)
        {
            var byId = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.Dictionary<string, string>>();
            for (int i = 0; i < ids.Count; i += 200)
            {
                var chunk = ids.GetRange(i, Math.Min(200, ids.Count - i));
                var body = $"{{\"ids\":[{string.Join(",", chunk)}],\"$expand\":\"all\"}}";
                var batchUrl = $"{ctx.OrgBase}/_apis/wit/workitemsbatch?{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Post, batchUrl)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("value", out var vals)) continue;
                foreach (var item in vals.EnumerateArray())
                {
                    if (!item.TryGetProperty("id", out var idp)) continue;
                    var wid = idp.GetInt32();
                    if (!item.TryGetProperty("fields", out var f)) continue;
                    var dict = new System.Collections.Generic.Dictionary<string, string>();
                    foreach (var col in columns)
                        dict[col.ReferenceName] = FormatQueryFieldValue(f, col.ReferenceName, wid);
                    byId[wid] = dict;
                }
            }

            var rows = new System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, string>>();
            foreach (var id in ids)
                if (byId.TryGetValue(id, out var d)) rows.Add(d);
            return rows;
        }

        // Formata o valor de um campo do work item para exibir na grade (texto genérico):
        // identidade → displayName; data → dd/MM/yyyy HH:mm local; número/bool → texto; resto → string.
        private static string FormatQueryFieldValue(JsonElement fields, string refName, int workItemId)
        {
            if (string.Equals(refName, "System.Id", StringComparison.OrdinalIgnoreCase))
                return workItemId.ToString(CultureInfo.InvariantCulture);
            if (!fields.TryGetProperty(refName, out var v)) return "";
            switch (v.ValueKind)
            {
                case JsonValueKind.Object:
                    if (v.TryGetProperty("displayName", out var dn)) return dn.GetString() ?? "";
                    if (v.TryGetProperty("name", out var nm)) return nm.GetString() ?? "";
                    return "";
                case JsonValueKind.Number:
                    return v.TryGetDouble(out var d) ? d.ToString("0.##", CultureInfo.CurrentCulture) : v.GetRawText();
                case JsonValueKind.True: return "Sim";
                case JsonValueKind.False: return "Não";
                case JsonValueKind.String:
                    var s = v.GetString() ?? "";
                    if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
                        && s.IndexOf('T') > 0)
                        return dt.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.CurrentCulture);
                    return s;
                default: return "";
            }
        }

        // ── Backlog (visão hierárquica ordenada pela prioridade do DevOps) ───
        public sealed record BacklogItem(
            int Id, string Title, string Type, string State, string AssignedTo,
            string Effort, string Iteration, int Depth)
        {
            // Colunas da tela BackLogs. Opcionais (init) para o Backlog antigo seguir montando o
            // registro como sempre; destino que não tem o dado deixa vazio e a coluna some.
            public string Tags { get; init; } = "";
            public DateTime? ActivatedDate { get; init; }
            public int? ParentId { get; init; }
            /// <summary>HH Atual (realizado), no mesmo texto formatado do <see cref="Effort"/>.</summary>
            public string CompletedHours { get; init; } = "";
            /// <summary>EPIC_TYPE do EPIC (DELIVERY, BACKLOG, EPIC_GROUP); vazio nos demais.</summary>
            public string EpicType { get; init; } = "";
            /// <summary>
            /// Id com que o TaskBoard conhece e grava o item. É o próprio <see cref="Id"/>, menos no
            /// Projeto Local: lá a lista mostra o id do servidor e o board grava pelo id interno.
            /// </summary>
            public int BoardId { get => _boardId != 0 ? _boardId : Id; init => _boardId = value; }
            private readonly int _boardId;
        }

        /// <summary>Cor (hex "#RRGGBB") e ícone configurados no DevOps por tipo de work item —
        /// para pintar o ícone do backlog igual ao portal. Chave = nome do tipo.</summary>
        public static async Task<System.Collections.Generic.Dictionary<string, (string Color, string Icon)>>
            ListWorkItemTypeColorsAsync(TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "cores dos tipos");
            var map = new System.Collections.Generic.Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            var url = $"{ctx.OrgBase}/{Uri.EscapeDataString(ctx.TeamProject)}/_apis/wit/workitemtypes?{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return map;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("value", out var vals))
                foreach (var t in vals.EnumerateArray())
                {
                    var name = t.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(name)) continue;
                    var color = t.TryGetProperty("color", out var cp) ? cp.GetString() ?? "" : "";
                    var icon = t.TryGetProperty("icon", out var ip) && ip.ValueKind == JsonValueKind.Object
                        && ip.TryGetProperty("id", out var iid) ? iid.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(color) && !color.StartsWith("#")) color = "#" + color;
                    map[name] = (color, icon);
                }
            return map;
        }

        /// <summary>
        /// Estados oferecidos na edição de um item: os do destino mais o atual, que pode não estar
        /// entre eles (estado retirado do processo). Sem ele a tela abriria com o campo em branco.
        /// </summary>
        public static System.Collections.Generic.List<string> StateOptionsWith(
            System.Collections.Generic.IEnumerable<string> states, string? current)
        {
            var list = states.ToList();
            if (!string.IsNullOrWhiteSpace(current) && !list.Contains(current, StringComparer.OrdinalIgnoreCase))
                list.Insert(0, current);
            return list;
        }

        /// <summary>
        /// Estados que o processo do projeto dá a um tipo (Task no Agile: New/Active/Closed; no
        /// Scrum: To Do/In Progress/Done; a Story tem os dela), sem os da categoria Removed — o
        /// board não mostra removidos. Lido a cada carga: estado criado no DevOps aparece sozinho.
        /// Falha de rede ou permissão devolve vazio: o board segue com os estados vistos nos cards.
        /// </summary>
        private static async Task<System.Collections.Generic.List<string>> LoadTypeStatesAsync(
            string orgBase, string escapedProject, System.Net.Http.Headers.AuthenticationHeaderValue? auth,
            string type, CancellationToken ct)
        {
            var list = new System.Collections.Generic.List<string>();
            try
            {
                var url = $"{orgBase}/{escapedProject}/_apis/wit/workitemtypes/{Uri.EscapeDataString(type)}/states?{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = auth;
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    BoardLog.Write($"    estados de {type}: HTTP {(int)resp.StatusCode} — so os vistos nos cards.");
                    return list;
                }
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("value", out var vals) && vals.ValueKind == JsonValueKind.Array)
                    foreach (var s in vals.EnumerateArray())
                    {
                        var name = s.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                        var cat = s.TryGetProperty("category", out var cp) ? cp.GetString() ?? "" : "";
                        if (name.Length > 0 && !string.Equals(cat, "Removed", StringComparison.OrdinalIgnoreCase))
                            list.Add(name);
                    }
                BoardLog.Write($"    estados de {type} no processo: " + string.Join(", ", list));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BoardLog.Write($"    estados de {type}: falhou (" + ex.Message + ") — so os vistos nos cards.");
            }
            return list;
        }

        /// <summary>Resolve os ids raiz dos projetos do portfólio do NX a partir dos títulos
        /// cadastrados (PortfolioProjectConfigs.ProjectName). Só os que existem no DevOps entram.</summary>
        public static async Task<System.Collections.Generic.List<int>> ResolvePortfolioRootIdsAsync(
            TfsConnectionOptions options, System.Collections.Generic.IEnumerable<string> projectNames,
            CancellationToken ct = default)
        {
            var names = projectNames?.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList()
                        ?? new System.Collections.Generic.List<string>();
            var ids = new System.Collections.Generic.List<int>();
            if (names.Count == 0) return ids;
            var ctx = CreateTfsAuthContext(options, "resolver portfólio");
            var proj = Uri.EscapeDataString(ctx.TeamProject);
            var inList = string.Join(",", names.Select(n => "'" + n.Replace("'", "''") + "'"));
            var query = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '"
                        + ctx.TeamProject.Replace("'", "''") + "' AND [System.Title] IN (" + inList + ")";
            var body = JsonSerializer.Serialize(new { query });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{ctx.OrgBase}/{proj}/_apis/wit/wiql?{QueryApiVersion}")
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.Authorization = ctx.Authorization;
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return ids;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("workItems", out var wis) && wis.ValueKind == JsonValueKind.Array)
                foreach (var w in wis.EnumerateArray())
                    if (w.TryGetProperty("id", out var idp)) ids.Add(idp.GetInt32());
            return ids;
        }

        /// <summary>Monta o backlog (raiz → Epic → Feature → Story → Task) ordenado pela prioridade
        /// do DevOps. Escopa numa única raiz (cronograma aberto). Só leitura.</summary>
        public static Task<System.Collections.Generic.List<BacklogItem>> BuildBacklogAsync(
            TfsConnectionOptions options, int rootId, CancellationToken ct = default)
            => BuildBacklogAsync(options, new[] { rootId }, ct);

        /// <summary>Dos ids pedidos, os que existem e o PAT pode ler, na mesma ordem.</summary>
        private static async Task<System.Collections.Generic.List<int>> ReadableIdsAsync(
            TfsAuthContext ctx, System.Collections.Generic.List<int> ids, CancellationToken ct)
        {
            var achados = new System.Collections.Generic.HashSet<int>();
            for (int i = 0; i < ids.Count; i += 200)
            {
                var body = JsonSerializer.Serialize(new
                {
                    ids = ids.GetRange(i, Math.Min(200, ids.Count - i)),
                    fields = new[] { "System.Id" },
                    errorPolicy = "omit"
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{ctx.OrgBase}/_apis/wit/workitemsbatch?{QueryApiVersion}")
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                await TfsAttachmentService.EnsureSuccessAsync(resp, "ler o backlog no DevOps", ct);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("value", out var vals))
                    foreach (var it in vals.EnumerateArray())
                        if (it.ValueKind == JsonValueKind.Object && it.TryGetProperty("id", out var idp))
                            achados.Add(idp.GetInt32());
            }
            return ids.Where(achados.Contains).ToList();
        }

        /// <summary>
        /// Campos que a tela BackLogs lê, só os que EXISTEM na organização: citar um inexistente
        /// faz o DevOps recusar o lote inteiro. Nulo = não deu para saber; quem chama pede todos.
        /// </summary>
        private static string[]? BacklogFieldRefs(
            string orgBase, TfsConnectionOptions options, string? effortRef, string? currentRef)
        {
            System.Collections.Generic.List<string> existentes;
            lock (FieldTypeCache)
            {
                if (!FieldTypeCache.TryGetValue(orgBase, out var tipos)) return null;
                existentes = tipos.Keys.ToList();
            }
            var doSistema = new[] { "System.Title", "System.WorkItemType", "System.State", "System.AssignedTo",
                "System.IterationPath", "System.Tags", "System.Parent" };
            // Servidor antigo sem System.Parent na lista: sem o pai não há árvore.
            if (doSistema.Any(c => !existentes.Contains(c, StringComparer.OrdinalIgnoreCase))) return null;

            var epicType = string.IsNullOrWhiteSpace(options.EpicTypeFieldName) ? "EPIC_TYPE" : options.EpicTypeFieldName.Trim();
            var querer = new System.Collections.Generic.HashSet<string>(doSistema, StringComparer.OrdinalIgnoreCase)
            {
                "Microsoft.VSTS.Common.StackRank", "Microsoft.VSTS.Common.BacklogPriority",
                "Microsoft.VSTS.Common.ActivatedDate",
                "Microsoft.VSTS.Scheduling.OriginalEstimate", "Microsoft.VSTS.Scheduling.CompletedWork"
            };
            if (effortRef != null) querer.Add(effortRef);
            if (currentRef != null) querer.Add(currentRef);
            return existentes.Where(c => querer.Contains(c) || NomeDeCampoCasa(c, epicType)).ToArray();
        }

        /// <summary>Monta o backlog escopado nas raízes informadas (os projetos do portfólio NX).
        /// Sem raízes válidas, devolve vazio — NÃO varre o projeto inteiro do TFS.</summary>
        public static async Task<System.Collections.Generic.List<BacklogItem>> BuildBacklogAsync(
            TfsConnectionOptions options, System.Collections.Generic.IReadOnlyCollection<int> rootIds,
            CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "montar backlog");
            var proj = Uri.EscapeDataString(ctx.TeamProject);
            var wiqlUrl = $"{ctx.OrgBase}/{proj}/_apis/wit/wiql?{QueryApiVersion}";
            var validRoots = (rootIds ?? Array.Empty<int>()).Where(r => r > 0).Distinct().ToList();

            // A lista de campos (~1s na primeira vez do processo) parte junto com o resto.
            var fmapTask = LoadTrace.TimeAsync("campos", LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct));

            // Subárvore (WorkItemLinks recursivo) de uma raiz do portfólio NX.
            async Task<System.Collections.Generic.List<int>> FetchTreeIdsAsync(int root)
            {
                var achados = new System.Collections.Generic.List<int> { root };
                var query = "SELECT [System.Id] FROM WorkItemLinks WHERE ([Source].[System.Id] = "
                    + root + ") AND ([System.Links.LinkType] = 'System.LinkTypes.Hierarchy-Forward') MODE(Recursive)";
                using var req = new HttpRequestMessage(HttpMethod.Post, wiqlUrl)
                { Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json") };
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                await TfsAttachmentService.EnsureSuccessAsync(resp, "ler o backlog no DevOps", ct);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("workItemRelations", out var rels) && rels.ValueKind == JsonValueKind.Array)
                    foreach (var r in rels.EnumerateArray())
                    {
                        if (r.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.Object
                            && s.TryGetProperty("id", out var sid)) achados.Add(sid.GetInt32());
                        if (r.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.Object
                            && t.TryGetProperty("id", out var tid)) achados.Add(tid.GetInt32());
                    }
                return achados;
            }

            // 1) Ids de cada raiz, todas JUNTAS: em fila, 6 projetos custavam ~2,5s dos ~4s da tela.
            var linksWatch = System.Diagnostics.Stopwatch.StartNew();
            var arvores = validRoots.ToDictionary(r => r, FetchTreeIdsAsync);
            // A consulta de uma raiz inexistente falha e ninguém a aguarda: marca a falha como vista.
            foreach (var t in arvores.Values.Append<Task>(fmapTask))
                _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);

            //    Só entram as raízes que existem: perguntar a hierarquia de um id excluído ou sem
            //    permissão (o cronograma aberto pode guardar um) derrubava a tela inteira.
            if (validRoots.Count > 0)
            {
                var pedidas = validRoots;
                validRoots = await LoadTrace.TimeAsync("raizes", ReadableIdsAsync(ctx, pedidas, ct));
                if (validRoots.Count == 0)
                    throw new InvalidOperationException(NxText.T(
                        "nenhuma raiz foi encontrada no DevOps (excluída ou sem permissão): {0}",
                        "no root was found in DevOps (deleted or no permission): {0}",
                        string.Join(", ", pedidas.Select(r => "#" + r))));
            }
            var all = new System.Collections.Generic.HashSet<int>();
            foreach (var root in validRoots) all.UnionWith(await arvores[root]);
            LoadTrace.Mark("hierarquia(" + validRoots.Count + " raizes)", linksWatch.ElapsedMilliseconds);
            if (all.Count == 0)
                return new System.Collections.Generic.List<BacklogItem>();

            // 2) Campos + o pai (System.Parent) de cada item.
            //    As horas da Story/Feature saem do CATÁLOGO (o "Esforço Estimado" é campo próprio
            //    da organização); na Task, o Original Estimate / Completed Work de fábrica, como
            //    no card do TaskBoard. Sem a lista de campos, cai no nativo e a tela abre igual.
            string? effortRef = null, currentRef = null;
            string[]? campos = null;
            try
            {
                var fmap = await fmapTask;
                effortRef = ResolveField(fmap, options.EffortFieldName, HoursFieldNames);
                currentRef = ResolveField(fmap, options.CurrentHoursFieldName, CurrentHoursFieldNames);
                campos = BacklogFieldRefs(ctx.OrgBase, options, effortRef, currentRef);
            }
            catch { /* campos opcionais: sem eles a coluna de horas mostra o nativo */ }

            var info = new System.Collections.Generic.Dictionary<int, (BacklogItem Item, double Rank)>();
            var parent = new System.Collections.Generic.Dictionary<int, int>();
            var ids = all.ToList();
            var chunks = new System.Collections.Generic.List<System.Collections.Generic.List<int>>();
            for (int i = 0; i < ids.Count; i += 200)
                chunks.Add(ids.GetRange(i, Math.Min(200, ids.Count - i)));

            // Lotes em paralelo: o tempo é de rede, não de CPU (mesma medição do TaskBoard).
            async Task<string> FetchBatchAsync(System.Collections.Generic.List<int> chunk)
            {
                // errorPolicy=omit: sem ele, UM id excluído ou sem permissão (a raiz de um
                // cronograma antigo, por exemplo) faz o DevOps recusar o lote inteiro com 404.
                // Só os campos da tela: com $expand=all vinham descrição, histórico e anexos
                // (11 MB para ~1.500 itens) para jogar fora. Sem a lista de campos, pede tudo.
                var body = campos != null
                    ? JsonSerializer.Serialize(new { ids = chunk, fields = campos, errorPolicy = "omit" })
                    : $"{{\"ids\":[{string.Join(",", chunk)}],\"$expand\":\"all\",\"errorPolicy\":\"omit\"}}";
                var batchUrl = $"{ctx.OrgBase}/_apis/wit/workitemsbatch?{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Post, batchUrl)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                await TfsAttachmentService.EnsureSuccessAsync(resp, "ler o backlog no DevOps", ct);
                return await resp.Content.ReadAsStringAsync(ct);
            }

            var itensWatch = System.Diagnostics.Stopwatch.StartNew();
            var respostas = await Task.WhenAll(chunks.Select(FetchBatchAsync));
            LoadTrace.Mark($"itens({ids.Count} em {chunks.Count}, {respostas.Sum(r => (long)r.Length) / 1024} KB)", itensWatch.ElapsedMilliseconds);
            foreach (var payload in respostas)
            {
                using var doc = JsonDocument.Parse(payload);
                if (!doc.RootElement.TryGetProperty("value", out var vals)) continue;
                foreach (var it in vals.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue; // item omitido vem como null
                    if (!it.TryGetProperty("id", out var idp) || !it.TryGetProperty("fields", out var f)) continue;
                    string S(string rn) => f.TryGetProperty(rn, out var v)
                        ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? ""
                           : v.ValueKind == JsonValueKind.Object && v.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? ""
                           : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "")
                        : "";
                    double N(string? rn) => rn != null && f.TryGetProperty(rn, out var v) && v.ValueKind == JsonValueKind.Number
                        && v.TryGetDouble(out var d) ? d : double.NaN;
                    string H(double h) => double.IsNaN(h) ? "" : h.ToString("0.##", CultureInfo.CurrentCulture);
                    DateTime? D(string rn) => f.TryGetProperty(rn, out var v) && v.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
                        ? dt.ToLocalTime() : null;

                    var rank = N("Microsoft.VSTS.Common.StackRank");
                    if (double.IsNaN(rank)) rank = N("Microsoft.VSTS.Common.BacklogPriority");
                    if (double.IsNaN(rank)) rank = double.MaxValue;

                    var type = S("System.WorkItemType");
                    var isTask = string.Equals(type, "Task", StringComparison.OrdinalIgnoreCase);
                    var effN = isTask ? N("Microsoft.VSTS.Scheduling.OriginalEstimate") : N(effortRef);
                    if (double.IsNaN(effN)) effN = N("Microsoft.VSTS.Scheduling.OriginalEstimate");
                    var curN = isTask ? N("Microsoft.VSTS.Scheduling.CompletedWork") : N(currentRef);
                    if (double.IsNaN(curN)) curN = N("Microsoft.VSTS.Scheduling.CompletedWork");

                    var wid = idp.GetInt32();
                    int? pai = f.TryGetProperty("System.Parent", out var pp) && pp.ValueKind == JsonValueKind.Number
                        ? pp.GetInt32() : null;
                    if (pai is int pv) parent[wid] = pv;
                    // EPIC_TYPE pelo SUFIXO do nome (o DevOps devolve "Custom.EPIC_TYPE" e a
                    // configuração guarda "EPIC_TYPE") — mesma leitura do TaskBoard. É o que
                    // separa o Grupo de EPIC do EPIC na tela.
                    var epicType = "";
                    if (IsBoardEpicType(type))
                        foreach (var prop in f.EnumerateObject())
                            if (prop.Value.ValueKind == JsonValueKind.String
                                && NomeDeCampoCasa(prop.Name, string.IsNullOrWhiteSpace(options.EpicTypeFieldName)
                                    ? "EPIC_TYPE" : options.EpicTypeFieldName.Trim()))
                            { epicType = prop.Value.GetString() ?? ""; break; }

                    info[wid] = (new BacklogItem(wid, S("System.Title"), type, S("System.State"),
                        S("System.AssignedTo"), H(effN), S("System.IterationPath"), 0)
                    {
                        Tags = S("System.Tags"),
                        ActivatedDate = D("Microsoft.VSTS.Common.ActivatedDate"),
                        ParentId = pai,
                        CompletedHours = H(curN),
                        EpicType = epicType
                    }, rank);
                }
            }

            // 3) Árvore ordenada por rank. Raízes = itens sem pai dentro do conjunto (portfólio
            //    inteiro) ou a própria raiz escopada; são exibidas no nível 1.
            var children = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<int>>();
            foreach (var kv in parent)
            {
                if (!all.Contains(kv.Value)) continue; // pai fora do conjunto → o filho vira raiz
                if (!children.TryGetValue(kv.Value, out var l)) { l = new(); children[kv.Value] = l; }
                l.Add(kv.Key);
            }
            double RankOf(int id) => info.TryGetValue(id, out var f) ? f.Rank : double.MaxValue;
            var result = new System.Collections.Generic.List<BacklogItem>();
            void Emit(int id, int depth)
            {
                if (info.TryGetValue(id, out var f))
                    result.Add(f.Item with { Depth = depth });
                if (children.TryGetValue(id, out var kids))
                    foreach (var c in kids.OrderBy(RankOf).ThenBy(c => c))
                        Emit(c, depth + 1);
            }
            // Raízes no nível 1: itens do conjunto cujo pai não está no conjunto (portfólio) —
            // ou a própria raiz escopada. Ordenadas por prioridade.
            var roots = all
                .Where(id => info.ContainsKey(id) && !(parent.TryGetValue(id, out var p) && all.Contains(p)))
                .OrderBy(RankOf).ThenBy(id => id)
                .ToList();
            foreach (var r in roots)
                Emit(r, 0);
            return result;
        }

        // ── Sprint / Taskboard (visão da sprint com cards por estado) ────────
        public sealed record SprintInfo(string Name, string Path, DateTime? Start, DateTime? End);
        public sealed record SprintTaskCard(int Id, string Title, string State, string AssignedTo, string Effort, int? ParentId, string Tags, DateTime? ClosedDate, int Priority, double StackRank)
        {
            /// <summary>Iteração (sprint) da Task.</summary>
            public string IterationPath { get; init; } = "";
            /// <summary>HH Estimado (OriginalEstimate) — exibido no card.</summary>
            public double? EstimateHours { get; init; }
            /// <summary>HH Realizado (CompletedWork) — exibido no card quando encerrada.</summary>
            public double? CompletedHours { get; init; }
            /// <summary>Data de criação no DevOps (System.CreatedDate) — exibida no card.</summary>
            public DateTime? CreatedDate { get; init; }
            /// <summary>Desde quando a Task esta no estado atual
            /// (Microsoft.VSTS.Common.StateChangeDate) — exibida no card.</summary>
            public DateTime? StateChangeDate { get; init; }
            /// <summary>
            /// Horas TOTAIS de impedimento (campo opcional configurado, padrao
            /// "block_duration_hours"). Maior que zero = ja houve bloqueio, e o card mostra o
            /// atalho para a Auditoria de BLOCK. Null quando o recurso esta desligado.
            /// </summary>
            public double? BlockDurationHours { get; init; }
            /// <summary>Data alvo (campo configurado, padrao Data_Fim) — editavel no card Active.</summary>
            public DateTime? FinishDate { get; init; }
            /// <summary>
            /// Percentual de conclusao (0 a 100) informado na Task enquanto ela esta em
            /// andamento. Null = o campo nao existe no destino ou nunca foi preenchido; ai o
            /// andamento continua saindo do ESTADO, como sempre saiu.
            /// </summary>
            public double? PercentComplete { get; init; }
            /// <summary>Anexos da Task (relacoes "AttachedFile"), lidos na mesma carga do board.</summary>
            public System.Collections.Generic.IReadOnlyList<TfsAttachmentService.TfsAttachmentInfo> Attachments { get; init; }
                = System.Array.Empty<TfsAttachmentService.TfsAttachmentInfo>();
        }
        public sealed record SprintStoryRow(int Id, string Title, string State, string AssignedTo,
            System.Collections.Generic.List<SprintTaskCard> Tasks)
        {
            /// <summary>Linha sintética criada pelo board para um Feature/EPIC/Project da sprint
            /// sem Story sua visível: serve só para ocupar a coluna do nível, nunca vira card.</summary>
            public bool IsLevelPlaceholder { get; init; }
            /// <summary>Linha "(sem Story)": id do work item em que as Tasks estao penduradas
            /// direto (normalmente uma Feature). 0 quando o pai nem veio no board. Permite mostrar
            /// a Feature na coluna dela e oferecer a criacao da Story que falta.</summary>
            public int OrphanParentId { get; set; }
            /// <summary>Data de criação no DevOps (System.CreatedDate) — exibida no card.</summary>
            public DateTime? CreatedDate { get; init; }
            /// <summary>Desde quando a Story esta no estado atual
            /// (Microsoft.VSTS.Common.StateChangeDate) — exibida no card.</summary>
            public DateTime? StateChangeDate { get; init; }
            /// <summary>Data de encerramento (Microsoft.VSTS.Common.ClosedDate), quando houver.</summary>
            public DateTime? ClosedDate { get; init; }
            /// <summary>Título da Feature pai (entrega) — para agrupar as Stories na visão por Story.</summary>
            public string FeatureTitle { get; set; } = "";
            /// <summary>Id da Feature pai (para criar novas Stories sob ela).</summary>
            public int FeatureId { get; set; }
            /// <summary>Critérios de Aceitação (HTML) da Story — exibido como hint no card.</summary>
            public string AcceptanceCriteria { get; set; } = "";
            /// <summary>Responsável (demandante) da Feature pai — exibido no card da Feature.</summary>
            public string FeatureAssignedTo { get; set; } = "";
            /// <summary>
            /// Story/Feature que NAO esta na(s) sprint(s) carregada(s): veio junto so porque uma
            /// Task dela esta. O board mostra a sprint dela em vermelho, para o usuario ajustar.
            /// </summary>
            public bool OutOfSprint { get; set; }
            public bool FeatureOutOfSprint { get; set; }
            /// <summary>Iteracao da Feature pai (para avisar quando ela esta em outra sprint).</summary>
            public string FeatureIterationPath { get; set; } = "";

            /// <summary>Ordem do backlog (StackRank) da Feature/EPIC/Project acima da Story. NaN
            /// quando o DevOps nao devolveu o campo. Usado para ordenar a visao Pessoa &amp; Task
            /// pela hierarquia, e nao so pelo nome.</summary>
            public double FeatureRank { get; set; } = double.NaN;
            public double FeatureEpicRank { get; set; } = double.NaN;

            /// <summary>
            /// Rank do EPIC_GROUP no backlog. Existe pelo mesmo motivo dos outros: sem ele a
            /// arvore do filtro nao tinha como ordenar o grupo por ele mesmo e acabava usando o
            /// rank de algum EPIC de dentro — o grupo saia do lugar que ocupa no cronograma.
            /// </summary>
            public double FeatureEpicGroupRank { get; set; } = double.NaN;
            public double FeatureProjectRank { get; set; } = double.NaN;
            /// <summary>Título do EPIC pai da Feature — exibido no card da Feature.</summary>
            public string FeatureEpicTitle { get; set; } = "";
            /// <summary>Id do EPIC pai (para abrir no DevOps).</summary>
            public int FeatureEpicId { get; set; }
            /// <summary>
            /// EPIC_GROUP acima do EPIC — o agrupador de EPICs (as Melhorias por sprint, por
            /// exemplo). Vazio quando o EPIC está direto sob o Work Item Project.
            /// </summary>
            public string FeatureEpicGroupTitle { get; set; } = "";
            public int FeatureEpicGroupId { get; set; }
            /// <summary>Título do Work Item "Project" (portfólio) acima do EPIC — exibido no card da Feature.</summary>
            public string FeatureProjectTitle { get; set; } = "";
            /// <summary>Estado (System.State) dos ancestrais, para o board mostrar o status do
            /// DevOps na Feature, no EPIC e no Project.</summary>
            public string FeatureState { get; set; } = "";
            public string FeatureEpicState { get; set; } = "";
            public string FeatureProjectState { get; set; } = "";
            /// <summary>Id do Work Item "Project" (para abrir no DevOps).</summary>
            public int FeatureProjectId { get; set; }
            /// <summary>Ordem no backlog (StackRank/BacklogPriority) — para reordenar a Story.</summary>
            public double StackRank { get; set; }
            /// <summary>Iteração (sprint) atual da Story.</summary>
            public string IterationPath { get; set; } = "";
            /// <summary>Tags (ex.: "Blocked").</summary>
            public string Tags { get; set; } = "";
            /// <summary>HH Estimado (OriginalEstimate) da Story — exibido no card.</summary>
            public double? EstimateHours { get; set; }
            /// <summary>HH Realizado (CompletedWork) da Story — exibido no card quando encerrada.</summary>
            public double? CompletedHours { get; set; }
        }
        public sealed record SprintBoard(
            System.Collections.Generic.List<string> States,
            System.Collections.Generic.List<SprintStoryRow> Stories,
            System.Collections.Generic.List<string> People)
        {
            /// <summary>Work items de nível Feature/EPIC/Project que estão NA SPRINT (IterationPath).
            /// Não são cards de estado — no board ocupam a coluna do seu tipo. Ficam separados das
            /// Stories para não entrar em filtros, contagens e sincronização como se fossem Story.</summary>
            public System.Collections.Generic.List<SprintLevelItem> LevelItems { get; init; } = new();

            /// <summary>Estados da Story no destino (DevOps: os do processo, lidos a cada carga).
            /// Vazio = o destino não informa; quem usa cai nos estados do board.</summary>
            public System.Collections.Generic.List<string> StoryStates { get; init; } = new();

            /// <summary>
            /// Estados oferecidos à Story (colunas da visão Projeto &amp; Story e seletor do card):
            /// os da Story no destino; sem eles (GitProject, onde Story e Task dividem o Status do
            /// projeto), os do board. Nunca uma lista fixa do NXProject.
            /// </summary>
            public System.Collections.Generic.List<string> StoryStateOptions() =>
                StoryStates.Count > 0 ? StoryStates.ToList() : States.ToList();
        }

        /// <summary>Feature, EPIC ou Project atribuído à sprint. <c>Kind</c> é o nível já
        /// normalizado ("Feature", "Epic" ou "Project"); os ancestrais vêm classificados por tipo.</summary>
        public sealed record SprintLevelItem(int Id, string Title, string Kind, string State, string AssignedTo)
        {
            public string IterationPath { get; set; } = "";
            public string Tags { get; set; } = "";
            public int EpicId { get; set; }
            public string EpicTitle { get; set; } = "";
            public int ProjectId { get; set; }
            public string ProjectTitle { get; set; } = "";
            public string EpicState { get; set; } = "";
            public string ProjectState { get; set; } = "";
        }

        /// <summary>Lista as sprints (iterações com datas) do projeto.</summary>
        public static async Task<System.Collections.Generic.List<SprintInfo>> ListSprintsAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "listar sprints");
            var sprints = await LoadIterationsAsync(ctx.OrgBase, ctx.TeamProject, ctx.Authorization, ct);
            return sprints
                .Where(s => !string.IsNullOrEmpty(s.Path))
                .Select(s => new SprintInfo(s.DisplayName ?? s.Path!, s.Path!, s.Start, s.End))
                .OrderBy(s => s.Start ?? DateTime.MaxValue)
                .ToList();
        }

        // Ordem canônica das colunas do taskboard (estados). Desconhecidos vão para o fim.
        // "Todo" (sem espaco) e a grafia do GitHub Projects, e e o estado inicial de la. Sem ele
        // aqui, a coluna caia no fim como estado desconhecido — o board do GitProject abria com a
        // primeira coluna no lugar errado.
        private static readonly string[] TaskboardStateOrder =
            { "New", "To Do", "Todo", "Approved", "Committed", "Open", "Active", "In Progress", "Doing",
              "Resolved", "Done", "Completed", "Closed" };

        /// <summary>Monta o taskboard da sprint: Stories (linhas) com suas Tasks agrupadas por estado.</summary>
        public static Task<SprintBoard> BuildSprintBoardAsync(
            TfsConnectionOptions options, string iterationPath, CancellationToken ct = default)
            => BuildSprintBoardAsync(options, new[] { iterationPath }, ct);

        /// <summary>Versão multi-sprint: une os itens de várias iterações (OR de UNDER). Lista vazia
        /// ou com caminho vazio = todas as sprints (sem filtro de iteração).</summary>
        /// <summary>
        /// Medicao POR ETAPA da abertura do TaskBoard. Cada ida ao DevOps marca aqui o proprio
        /// tempo e a janela despeja tudo no load-perf.txt. Com so o total na mao, otimizar seria
        /// chute: o custo e de rede em chamadas enfileiradas, e e preciso ver qual delas pesa.
        /// </summary>
        /// <summary>
        /// Diario da carga do TASKBOARD — e so dele. Uma linha por etapa, com o que foi lido e o
        /// que foi resolvido; se a carga morrer no meio, a ultima linha diz ate onde ela chegou.
        ///
        /// Existe porque "parou de carregar" nao diz nada: pode ser consulta grande demais,
        /// ancestral que nao chegou, hierarquia que nao resolveu. Fica sempre ligado (sao poucas
        /// linhas por carga) e o arquivo se apaga sozinho ao passar de 512 KB.
        /// </summary>
        public static class BoardLog
        {
            private static readonly object Lock = new();

            public static string Path => System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NXProject.Community", "board-log.txt");

            public static void Write(string linha)
            {
                try
                {
                    lock (Lock)
                    {
                        var arquivo = Path;
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(arquivo)!);
                        if (System.IO.File.Exists(arquivo) && new System.IO.FileInfo(arquivo).Length > 512 * 1024)
                            System.IO.File.Delete(arquivo);
                        System.IO.File.AppendAllText(arquivo,
                            $"{DateTime.Now:dd/MM/yyyy HH:mm:ss}  {linha}{Environment.NewLine}");
                    }
                }
                catch { /* diagnostico nunca derruba a carga do board */ }
            }
        }

        public static class LoadTrace
        {
            private static readonly object Lock = new();
            private static readonly System.Collections.Generic.List<string> Marks = new();

            /// <summary>Desligada por padrao: a versao publicada nao mede etapa nenhuma. Quem liga
            /// e o TaskBoard, pela variavel de ambiente NXPROJECT_LOADPERF=1.</summary>
            public static bool Enabled { get; set; }

            public static void Reset() { lock (Lock) Marks.Clear(); }

            public static void Mark(string phase, long ms)
            {
                if (!Enabled) return;
                lock (Lock) Marks.Add(phase + " " + ms + "ms");
            }

            /// <summary>Cronometra uma etapa ja disparada (serve para a que roda em paralelo).</summary>
            public static async Task<T> TimeAsync<T>(string phase, Task<T> work)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { return await work; }
                finally { Mark(phase, sw.ElapsedMilliseconds); }
            }

            public static string Dump()
            {
                lock (Lock) return Marks.Count == 0 ? "(sem etapas)" : string.Join(" | ", Marks);
            }
        }

        public static async Task<SprintBoard> BuildSprintBoardAsync(
            TfsConnectionOptions options, System.Collections.Generic.IReadOnlyCollection<string> iterationPaths,
            CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "montar sprint");
            // Campo da data alvo e customizado (Data_Fim ou o configurado). A resolucao baixa a
            // lista de campos da organizacao: dispara JUNTO com o WIQL em vez de travar a carga
            // antes dele, e so e aguardada quando os itens forem montados.
            var finishRefTask = LoadTrace.TimeAsync("campos", ResolveFinishFieldRefAsync(options, ct));
            var proj = Uri.EscapeDataString(ctx.TeamProject);
            string Esc(string s) => s.Replace("'", "''");

            // 1) IDs da sprint (stories + tasks), via WIQL flat.
            var ids = new System.Collections.Generic.List<int>();
            // Sem filtro de WorkItemType: os nomes de tipo variam por processo (Agile/Scrum/CMMI)
            // e citar um tipo inexistente faz o DevOps devolver 400. Filtramos por tipo no código
            // (Task vira card; o resto vira linha de Story). O corpo é serializado com JsonSerializer
            // para escapar corretamente as barras do IterationPath (JSON exige \\, não \).
            // Sem caminho (ou caminho vazio) => "Todas as sprints": sem filtro de iteração.
            // Com vários => OR de UNDER (une as sprints selecionadas).
            var paths = (iterationPaths ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
            BoardLog.Write($"=== TaskBoard: carga iniciada — sprints: "
                + (paths.Count == 0 ? "TODAS (sem filtro de iteracao)" : string.Join(" | ", paths)));

            var iterFilter = paths.Count == 0
                ? string.Empty
                : " AND (" + string.Join(" OR ", paths.Select(p => "[System.IterationPath] UNDER '" + Esc(p) + "'")) + ")";
            var query = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '"
                        + Esc(ctx.TeamProject) + "'" + iterFilter
                        + " AND [System.State] <> 'Removed'";
            var wiql = JsonSerializer.Serialize(new { query });
            var wiqlUrl = $"{ctx.OrgBase}/{proj}/_apis/wit/wiql?{QueryApiVersion}";
            // Em paralelo com a carga: os estados que o processo dá à Task viram colunas.
            var taskTypeStatesTask = LoadTypeStatesAsync(ctx.OrgBase, proj, ctx.Authorization, "Task", ct);
            var wiqlWatch = System.Diagnostics.Stopwatch.StartNew();
            using (var req = new HttpRequestMessage(HttpMethod.Post, wiqlUrl)
            { Content = new StringContent(wiql, Encoding.UTF8, "application/json") })
            {
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("workItems", out var wi) && wi.ValueKind == JsonValueKind.Array)
                    foreach (var w in wi.EnumerateArray())
                        if (w.TryGetProperty("id", out var idp)) ids.Add(idp.GetInt32());
            }

            LoadTrace.Mark("wiql(" + ids.Count + " ids)", wiqlWatch.ElapsedMilliseconds);
            var boardFinishRef = await finishRefTask;
            // 2) Campos ($expand=all).
            var stories = new System.Collections.Generic.List<SprintStoryRow>();
            var storyById = new System.Collections.Generic.Dictionary<int, SprintStoryRow>();
            var storyParent = new System.Collections.Generic.Dictionary<int, int>(); // Story → Feature (pai)
            // Feature/EPIC/Project que estão na sprint: guardados à parte para virar LevelItems.
            // EpicType entra aqui porque o EPIC que vem como CARD do board nao passa pelo fetch
            // de ancestrais — e era exatamente por isso que o EPIC_GROUP sumia: o grupo estava na
            // sprint, virava card, e chegava na resolucao de hierarquia sem o EPIC_TYPE.
            var levelRaw = new System.Collections.Generic.List<(int Id, string Title, string Kind, string State,
                string Who, string Iter, string Tags, int? ParentId, string EpicType, double Rank)>();
            var tasks = new System.Collections.Generic.List<SprintTaskCard>();
            var people = new System.Collections.Generic.SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
            var statesSeen = new System.Collections.Generic.HashSet<string>();
            // Tipo de Story da sprint (User Story, Product Backlog Item, Requirement...): é dele
            // que se pedem os estados da Story ao processo.
            var storyTypesSeen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Pedacos de 100 EM PARALELO: numa tirada so de 143 itens o batch custava ~870ms, e o
            // tempo e de rede/payload, nao de CPU. As respostas so sao lidas depois, na ordem.
            var chunks = new System.Collections.Generic.List<System.Collections.Generic.List<int>>();
            for (int i = 0; i < ids.Count; i += 100)
                chunks.Add(ids.GetRange(i, Math.Min(100, ids.Count - i)));

            async Task<string> FetchBatchAsync(System.Collections.Generic.List<int> chunk)
            {
                var body = $"{{\"ids\":[{string.Join(",", chunk)}],\"$expand\":\"all\"}}";
                var batchUrl = $"{ctx.OrgBase}/_apis/wit/workitemsbatch?{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Post, batchUrl)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.Authorization = ctx.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct);
            }

            // Campo de duracao do bloqueio (opcional): resolve o reference name uma vez so. O
            // $expand=all ja traz o valor, entao ler nao custa chamada nenhuma a mais.
            string? blockDurRef = null;
            if (options.BlockDurationFieldEnabled && !string.IsNullOrWhiteSpace(options.BlockDurationFieldName))
            {
                try
                {
                    var fmap = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
                    blockDurRef = ResolveField(fmap, options.BlockDurationFieldName,
                        new[] { options.BlockDurationFieldName, "block_duration_hours" });
                }
                catch { /* campo opcional: sem ele o board abre igual */ }
            }

            // Percentual de conclusao da Task (opcional, padrao Perc_Conclusao): mesma ideia do
            // campo de bloqueio — o $expand=all ja traz o valor, so falta o reference name.
            string? percRef = null;
            try
            {
                var fmapPerc = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
                percRef = ResolveField(fmapPerc, options.PercConclusaoFieldName, PercConclusaoFieldNames);
            }
            catch { /* campo opcional: sem ele o card so nao oferece o percentual */ }

            BoardLog.Write($"    WIQL devolveu {ids.Count} work item(ns) em {chunks.Count} lote(s) de ate 200.");

            var batchWatch = System.Diagnostics.Stopwatch.StartNew();
            var payloads = await Task.WhenAll(chunks.Select(FetchBatchAsync));
            LoadTrace.Mark("batch(" + ids.Count + " em " + chunks.Count + ")", batchWatch.ElapsedMilliseconds);

            foreach (var payload in payloads)
            {
                using var doc = JsonDocument.Parse(payload);
                if (!doc.RootElement.TryGetProperty("value", out var vals)) continue;
                foreach (var it in vals.EnumerateArray())
                {
                    if (!it.TryGetProperty("id", out var idp) || !it.TryGetProperty("fields", out var f)) continue;
                    string S(string rn) => f.TryGetProperty(rn, out var v)
                        ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? ""
                           : v.ValueKind == JsonValueKind.Object && v.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? ""
                           : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "") : "";
                    var id = idp.GetInt32();
                    var type = S("System.WorkItemType");
                    var state = S("System.State");
                    if (IsStoryType(type)) storyTypesSeen.Add(type);
                    var who = S("System.AssignedTo");
                    if (!string.IsNullOrWhiteSpace(who)) people.Add(who);
                    // Criacao e ultima troca de estado: campos do proprio work item (nao e
                    // historico/revisao), ja vem no $expand=all. Valem para Task e para Story.
                    DateTime? createdOn = f.TryGetProperty("System.CreatedDate", out var crv)
                        && crv.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(crv.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var crd)
                        ? crd.ToLocalTime() : (DateTime?)null;
                    DateTime? stateOn = f.TryGetProperty("Microsoft.VSTS.Common.StateChangeDate", out var scv)
                        && scv.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(scv.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var scd)
                        ? scd.ToLocalTime() : (DateTime?)null;
                    if (string.Equals(type, "Task", StringComparison.OrdinalIgnoreCase))
                    {
                        int? parentId = f.TryGetProperty("System.Parent", out var pp) && pp.ValueKind == JsonValueKind.Number
                            ? pp.GetInt32() : (int?)null;
                        var effN = f.TryGetProperty("Microsoft.VSTS.Scheduling.OriginalEstimate", out var ev)
                            && ev.ValueKind == JsonValueKind.Number && ev.TryGetDouble(out var d) ? d : double.NaN;
                        var eff = double.IsNaN(effN) ? "" : effN.ToString("0.##", CultureInfo.CurrentCulture);
                        DateTime? closedDate = f.TryGetProperty("Microsoft.VSTS.Common.ClosedDate", out var cdv)
                            && cdv.ValueKind == JsonValueKind.String
                            && DateTime.TryParse(cdv.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var cdd)
                            ? cdd.ToLocalTime() : (DateTime?)null;
                        var prio = f.TryGetProperty("Microsoft.VSTS.Common.Priority", out var pv) && pv.ValueKind == JsonValueKind.Number
                            ? pv.GetInt32() : 0;
                        var compN = f.TryGetProperty("Microsoft.VSTS.Scheduling.CompletedWork", out var cwv)
                            && cwv.ValueKind == JsonValueKind.Number && cwv.TryGetDouble(out var cwd) ? cwd : (double?)null;
                        // MARCO nao e trabalho: e o artificio que sinaliza mudanca de fase no
                        // cronograma (Task com a tag MARCO-PROJECT e esforco zero). Fora do board,
                        // e nao so do desenho: assim nao entra em contagem, WIP nem resumo.
                        // Ele continua existindo no DevOps e no cronograma.
                        if (IsMilestoneTaskTag(S("System.Tags"))) continue;
                        double? blockDur = !string.IsNullOrEmpty(blockDurRef)
                            && f.TryGetProperty(blockDurRef!, out var bdv)
                            && bdv.ValueKind == JsonValueKind.Number && bdv.TryGetDouble(out var bdd)
                            ? bdd : (double?)null;
                        tasks.Add(new SprintTaskCard(id, S("System.Title"), state, who, eff, parentId, S("System.Tags"), closedDate, prio, ReadRank(f))
                        {
                            BlockDurationHours = blockDur,
                            IterationPath = S("System.IterationPath"),
                            EstimateHours = double.IsNaN(effN) ? (double?)null : effN,
                            CompletedHours = compN,
                            CreatedDate = createdOn,
                            StateChangeDate = stateOn,
                            // $expand=all ja traz as relacoes: os anexos saem daqui sem consulta extra.
                            Attachments = TfsAttachmentService.ParseAttachmentRelations(it),
                            PercentComplete = !string.IsNullOrEmpty(percRef)
                                && f.TryGetProperty(percRef!, out var pcv)
                                && pcv.ValueKind == JsonValueKind.Number && pcv.TryGetDouble(out var pcd)
                                    ? pcd : (double?)null,
                            FinishDate = !string.IsNullOrEmpty(boardFinishRef)
                                && f.TryGetProperty(boardFinishRef, out var fdv) && fdv.ValueKind == JsonValueKind.String
                                && DateTime.TryParse(fdv.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var fdd)
                                    ? fdd.Date : (DateTime?)null
                        });
                        statesSeen.Add(state);
                    }
                    else
                    {
                        // Feature/EPIC/Project atribuídos à sprint NÃO são Story: o item vai para a
                        // coluna do seu tipo (LevelItems), não para as colunas de estado. Antes tudo
                        // que não era Task virava linha de Story e a Feature aparecia como card.
                        var levelKind = IsBoardFeatureType(type) ? "Feature"
                                      : IsBoardEpicType(type)    ? "Epic"
                                      : IsBoardProjectType(type) ? "Project" : null;
                        if (levelKind != null)
                        {
                            int? lvParent = f.TryGetProperty("System.Parent", out var lpp) && lpp.ValueKind == JsonValueKind.Number
                                ? lpp.GetInt32() : (int?)null;
                            // O EPIC_TYPE e lido pelo SUFIXO do nome do campo: o DevOps devolve o
                            // reference name ("Custom.EPIC_TYPE") e a configuracao guarda o nome
                            // amigavel ("EPIC_TYPE").
                            var lvEpicType = "";
                            foreach (var prop in f.EnumerateObject())
                                if (prop.Value.ValueKind == JsonValueKind.String
                                    && NomeDeCampoCasa(prop.Name, string.IsNullOrWhiteSpace(options.EpicTypeFieldName)
                                        ? "EPIC_TYPE" : options.EpicTypeFieldName.Trim()))
                                { lvEpicType = prop.Value.GetString() ?? ""; break; }

                            levelRaw.Add((id, S("System.Title"), levelKind, state, who,
                                S("System.IterationPath"), S("System.Tags"), lvParent, lvEpicType, ReadRank(f)));
                            continue;
                        }

                        double? NumF(string k) => f.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number
                            && v.TryGetDouble(out var d2) ? d2 : (double?)null;
                        var row = new SprintStoryRow(id, S("System.Title"), state, who, new())
                        {
                            StackRank = ReadRank(f), IterationPath = S("System.IterationPath"),
                            Tags = S("System.Tags"), AcceptanceCriteria = S(AcceptanceCriteriaRef),
                            EstimateHours = NumF("Microsoft.VSTS.Scheduling.OriginalEstimate"),
                            CompletedHours = NumF("Microsoft.VSTS.Scheduling.CompletedWork"),
                            CreatedDate = createdOn,
                            StateChangeDate = stateOn,
                            ClosedDate = f.TryGetProperty("Microsoft.VSTS.Common.ClosedDate", out var scdv)
                                && scdv.ValueKind == JsonValueKind.String
                                && DateTime.TryParse(scdv.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var scdd)
                                ? scdd.ToLocalTime() : (DateTime?)null
                        };
                        stories.Add(row);
                        storyById[id] = row;
                        if (f.TryGetProperty("System.Parent", out var spp) && spp.ValueKind == JsonValueKind.Number)
                            storyParent[id] = spp.GetInt32();
                    }
                }
            }

            // 3) Distribui tasks nas stories. Task pendurada direto numa Feature (sem Story) vira
            // uma linha "(sem Story)" POR PAI — antes todas caiam num balde so, sem Feature, e o
            // board nao tinha como mostrar de qual entrega aquele trabalho era.
            var orphanByParent = new System.Collections.Generic.Dictionary<int, SprintStoryRow>();
            foreach (var t in tasks)
            {
                if (t.ParentId is int pid && storyById.TryGetValue(pid, out var st))
                {
                    st.Tasks.Add(t);
                    continue;
                }
                var opid = t.ParentId ?? 0;
                if (!orphanByParent.TryGetValue(opid, out var row))
                    orphanByParent[opid] = row = new SprintStoryRow(0, "(sem Story)", "", "", new())
                    { OrphanParentId = opid };
                row.Tasks.Add(t);
            }
            foreach (var row in orphanByParent.Values) stories.Add(row);

            // 3b) Feature (pai da Story) para agrupar por entrega: busca os títulos dos pais que
            // NÃO estão no board; os que já vieram como linha usam o próprio título.
            var featureTitle = new System.Collections.Generic.Dictionary<int, string>();
            var featureOwner = new System.Collections.Generic.Dictionary<int, string>();
            // Ancestrais (id -> título/pai/tipo) para subir Feature → EPIC → Work Item "Project".
            var nodeIter = new System.Collections.Generic.Dictionary<int, string>();
            var nodeRank = new System.Collections.Generic.Dictionary<int, double>();
            var nodeTitle = new System.Collections.Generic.Dictionary<int, string>();
            var nodeParent = new System.Collections.Generic.Dictionary<int, int>();
            var nodeType = new System.Collections.Generic.Dictionary<int, string>();
            var nodeEpicType = new System.Collections.Generic.Dictionary<int, string>();
            var nodeOwner = new System.Collections.Generic.Dictionary<int, string>();
            var nodeState = new System.Collections.Generic.Dictionary<int, string>();
            foreach (var fid in storyById.Keys) { featureTitle[fid] = storyById[fid].Title; featureOwner[fid] = storyById[fid].AssignedTo; } // pai já no board
            // Semeia os ancestrais com o que o board já sabe: itens que vieram como linha não
            // entram no fetch abaixo, então sem isto ficariam sem pai (e sem EPIC/Project).
            foreach (var kv in storyParent) nodeParent[kv.Key] = kv.Value;
            foreach (var li in levelRaw)
            {
                nodeTitle[li.Id] = li.Title; nodeType[li.Id] = li.Kind; nodeOwner[li.Id] = li.Who;
                if (!string.IsNullOrWhiteSpace(li.EpicType)) nodeEpicType[li.Id] = li.EpicType;
                // O RANK tambem: sem ele, EPIC que esta na sprint (e por isso chega como card, e
                // nao pelo fetch de ancestrais) ficava sem posicao, e a arvore do filtro o punha
                // onde desse — foi assim que o EPIC_GROUP e o EPIC da semana sairam do lugar.
                if (!double.IsNaN(li.Rank)) nodeRank[li.Id] = li.Rank;
                nodeState[li.Id] = li.State; nodeIter[li.Id] = li.Iter;
                if (li.ParentId is int lp && lp > 0) nodeParent[li.Id] = lp;
                if (li.Kind == "Feature") { featureTitle[li.Id] = li.Title; featureOwner[li.Id] = li.Who; }
            }

            // Nome do campo EPIC_TYPE nesta instalacao (o configurado, senao o do catalogo).
            var nomeEpicType = string.IsNullOrWhiteSpace(options.EpicTypeFieldName)
                ? "EPIC_TYPE" : options.EpicTypeFieldName.Trim();

            // Busca em lote id -> (título, pai, tipo, responsável) para os ids informados.
            async System.Threading.Tasks.Task FetchNodesAsync(System.Collections.Generic.List<int> ids, bool wantOwner)
            {
                for (int i = 0; i < ids.Count; i += 200)
                {
                    var chunk = ids.GetRange(i, Math.Min(200, ids.Count - i));
                    // $expand=all traz System.Parent E as relations (necessário em TFS on-prem,
                    // onde o campo System.Parent nem sempre volta numa consulta só de fields).
                    var body = $"{{\"ids\":[{string.Join(",", chunk)}],\"$expand\":\"all\"}}";
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{ctx.OrgBase}/_apis/wit/workitemsbatch?{QueryApiVersion}")
                    { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                    req.Headers.Authorization = ctx.Authorization;
                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode) continue;
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (!doc.RootElement.TryGetProperty("value", out var vals)) continue;
                    foreach (var it in vals.EnumerateArray())
                        if (it.TryGetProperty("id", out var idp) && it.TryGetProperty("fields", out var f))
                        {
                            var wid = idp.GetInt32();
                            var tt = f.TryGetProperty("System.Title", out var tp) ? tp.GetString() ?? "" : "";
                            nodeTitle[wid] = tt;
                            if (f.TryGetProperty("System.State", out var wst)) nodeState[wid] = wst.GetString() ?? "";
                            if (f.TryGetProperty("System.IterationPath", out var wip)) nodeIter[wid] = wip.GetString() ?? "";
                            nodeRank[wid] = ReadRank(f);
                            if (f.TryGetProperty("System.WorkItemType", out var wtp)) nodeType[wid] = wtp.GetString() ?? "";
                            // EPIC_TYPE do ancestral: e ele que distingue um EPIC comum de um
                            // EPIC_GROUP. Lido pelo SUFIXO do nome do campo porque aqui nao ha o
                            // mapa de campos — o DevOps devolve "Custom.EPIC_TYPE", "EPIC_TYPE"
                            // ou o nome que a organizacao tiver dado.
                            foreach (var prop in f.EnumerateObject())
                                if (prop.Value.ValueKind == JsonValueKind.String
                                    && NomeDeCampoCasa(prop.Name, nomeEpicType))
                                { nodeEpicType[wid] = prop.Value.GetString() ?? ""; break; }
                            // Pai: primeiro o campo System.Parent; senão, a relação Hierarchy-Reverse.
                            if (f.TryGetProperty("System.Parent", out var ppx) && ppx.ValueKind == JsonValueKind.Number)
                                nodeParent[wid] = ppx.GetInt32();
                            else if (it.TryGetProperty("relations", out var rels) && rels.ValueKind == JsonValueKind.Array)
                                foreach (var r in rels.EnumerateArray())
                                    if (r.TryGetProperty("rel", out var rt)
                                        && rt.GetString() == "System.LinkTypes.Hierarchy-Reverse"
                                        && r.TryGetProperty("url", out var ru)
                                        && int.TryParse((ru.GetString() ?? "").TrimEnd('/').Split('/').LastOrDefault(), out var pid2))
                                    { nodeParent[wid] = pid2; break; }
                            nodeOwner[wid] = ReadIdentityDisplayName(f, "System.AssignedTo");
                            if (wantOwner)
                            {
                                featureTitle[wid] = tt;
                                featureOwner[wid] = nodeOwner[wid];
                            }
                        }
                }
            }

            // Inclui os pais das Tasks orfas: sem eles a linha "(sem Story)" nao sabe o nome nem
            // o tipo do item em que as Tasks estao penduradas.
            var featureIds = storyParent.Values
                .Concat(orphanByParent.Keys.Where(k => k > 0))
                .Distinct().Where(fid => !featureTitle.ContainsKey(fid)).ToList();
            var featWatch = System.Diagnostics.Stopwatch.StartNew();
            await FetchNodesAsync(featureIds, wantOwner: true);
            LoadTrace.Mark("features(" + featureIds.Count + ")", featWatch.ElapsedMilliseconds);
            // Sobe a árvore genericamente (até 5 níveis) buscando os ancestrais ainda desconhecidos.
            for (int level = 0; level < 5; level++)
            {
                var nextIds = nodeParent.Values.Where(pid => pid > 0 && !nodeTitle.ContainsKey(pid)).Distinct().ToList();
                if (nextIds.Count == 0) break;
                var lvlWatch = System.Diagnostics.Stopwatch.StartNew();
                await FetchNodesAsync(nextIds, wantOwner: false);
                LoadTrace.Mark("ancestrais L" + (level + 1) + "(" + nextIds.Count + ")", lvlWatch.ElapsedMilliseconds);
            }

            var grupos = nodeEpicType
                .Where(kv => EpicTypes.IsGroup(kv.Value))
                .Select(kv => $"#{kv.Key} \"{(nodeTitle.TryGetValue(kv.Key, out var gt) ? gt : "?")}\" "
                            + $"rank={(nodeRank.TryGetValue(kv.Key, out var gr) && !double.IsNaN(gr) ? gr.ToString("0") : "(sem)")}")
                .ToList();
            BoardLog.Write($"    ancestrais: {nodeTitle.Count} no(s) | com EPIC_TYPE: {nodeEpicType.Count}"
                + $" | EPIC_GROUP: {(grupos.Count == 0 ? "nenhum" : string.Join(", ", grupos))}");

            // Classifica os ancestrais PELO TIPO do work item, não pela posição na árvore:
            // Feature vai para a coluna Feature, Epic para a coluna EPIC e Project para a do
            // Projeto. Quando o backlog não tem aquele nível (ex.: Story pendurada direto no
            // Epic), a coluna correspondente fica EM BRANCO — antes o board assumia
            // "pai = Feature, avô = EPIC" e escorregava tudo uma coluna.
            (string Feat, int FeatId, string FeatOwner, string FeatState,
             string Epic, int EpicId, string EpicState,
             string Project, int ProjId, string ProjState,
             string EpicGroup, int EpicGroupId)
                ResolveAncestry(int storyId)
            {
                string feat = "", featOwner = "", featState = "", epic = "", epicState = "", proj = "", projState = "";
                int featId = 0, epicId = 0, projId = 0;
                // O SEGUNDO EPIC da subida é o EPIC_GROUP: na hierarquia do NXProject, Epic sob
                // Epic só existe quando o de cima agrupa. Guardar os dois é o que permite o board
                // mostrar o grupo acima do nome do EPIC sem inventar uma coluna nova.
                string epicGroup = ""; int epicGroupId = 0;
                var cur = storyId; var guard = 0;
                while (nodeParent.TryGetValue(cur, out var par) && par > 0 && guard++ < 8)
                {
                    var t = nodeType.TryGetValue(par, out var tt) ? tt : "";
                    var title = nodeTitle.TryGetValue(par, out var nt) ? nt
                              : featureTitle.TryGetValue(par, out var ft2) ? ft2 : "";
                    var state = nodeState.TryGetValue(par, out var ns) ? ns : "";
                    // EPIC_GROUP primeiro: ele e um EPIC, mas NAO ocupa a coluna do EPIC. Antes
                    // isto era "o segundo EPIC que aparecer", suposicao que quebrava nos dois
                    // sentidos — Story pendurada direto no grupo mostrava o grupo como se fosse o
                    // EPIC dela, e o grupo sumia quando o caminho tinha um EPIC so.
                    if (IsBoardEpicType(t) && EpicTypes.IsGroup(nodeEpicType.TryGetValue(par, out var etp) ? etp : null))
                    {
                        if (epicGroupId == 0) { epicGroup = title; epicGroupId = par; }
                    }
                    else if (IsBoardFeatureType(t) && featId == 0)
                    {
                        feat = title; featId = par; featState = state;
                        featOwner = nodeOwner.TryGetValue(par, out var ow) ? ow
                                  : featureOwner.TryGetValue(par, out var ow2) ? ow2 : "";
                    }
                    else if (IsBoardEpicType(t) && epicId == 0) { epic = title; epicId = par; epicState = state; }
                    else if (IsBoardProjectType(t) && projId == 0) { proj = title; projId = par; projState = state; }
                    cur = par;
                }
                return (feat, featId, featOwner, featState, epic, epicId, epicState, proj, projId, projState,
                        epicGroup, epicGroupId);
            }

            foreach (var kv in storyParent)
                if (storyById.TryGetValue(kv.Key, out var st))
                {
                    var (featT, featI, featO, featS, epicT, epicI, epicS, projT, projI, projS, grpT, grpI)
                        = ResolveAncestry(kv.Key);
                    st.FeatureId = featI; st.FeatureTitle = featT; st.FeatureAssignedTo = featO; st.FeatureState = featS;
                    st.FeatureEpicTitle = epicT; st.FeatureEpicId = epicI; st.FeatureEpicState = epicS;
                    st.FeatureProjectTitle = projT; st.FeatureProjectId = projI; st.FeatureProjectState = projS;
                    st.FeatureEpicGroupTitle = grpT; st.FeatureEpicGroupId = grpI;
                    st.FeatureIterationPath = nodeIter.TryGetValue(featI, out var fit) ? fit : "";
                    st.FeatureOutOfSprint = featI > 0 && !InSprintScope(st.FeatureIterationPath);
                    st.FeatureRank = nodeRank.TryGetValue(featI, out var frk) ? frk : double.NaN;
                    st.FeatureEpicRank = nodeRank.TryGetValue(epicI, out var erk) ? erk : double.NaN;
                    st.FeatureEpicGroupRank = nodeRank.TryGetValue(grpI, out var grk) ? grk : double.NaN;
                    st.FeatureProjectRank = nodeRank.TryGetValue(projI, out var prk) ? prk : double.NaN;
                }

            // Esta dentro do recorte de sprint carregado? (mesma semantica do WIQL: UNDER)
            bool InSprintScope(string? iter)
            {
                if (paths.Count == 0) return true;                 // "todas as sprints"
                if (string.IsNullOrWhiteSpace(iter)) return false;
                return paths.Any(p => string.Equals(iter, p, StringComparison.OrdinalIgnoreCase)
                                      || iter!.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase));
            }

            // 3b-1) Task cuja STORY esta em OUTRA sprint: a Story existe, so nao veio no recorte.
            // Em vez de deixar a Task como "(sem Story)", traz a Story de verdade para o board,
            // marcada como fora da sprint — o card mostra a sprint dela em vermelho, para ajuste.
            foreach (var pid in orphanByParent.Keys.Where(k => k > 0).ToList())
            {
                var ptype0 = nodeType.TryGetValue(pid, out var pt0) ? pt0 : "";
                if (!IsStoryType(ptype0)) continue;
                var orphanRow = orphanByParent[pid];
                var promoted = new SprintStoryRow(pid,
                    nodeTitle.TryGetValue(pid, out var ptt) ? ptt : $"#{pid}",
                    nodeState.TryGetValue(pid, out var pss) ? pss : "",
                    nodeOwner.TryGetValue(pid, out var poo) ? poo : "",
                    orphanRow.Tasks)
                {
                    IterationPath = nodeIter.TryGetValue(pid, out var pii) ? pii : "",
                    OutOfSprint = true
                };
                var (pFeatT, pFeatI, pFeatO, pFeatS, pEpicT, pEpicI, pEpicS, pProjT, pProjI, pProjS, pGrpT, pGrpI)
                    = ResolveAncestry(pid);
                promoted.FeatureId = pFeatI; promoted.FeatureTitle = pFeatT;
                promoted.FeatureAssignedTo = pFeatO; promoted.FeatureState = pFeatS;
                promoted.FeatureEpicId = pEpicI; promoted.FeatureEpicTitle = pEpicT; promoted.FeatureEpicState = pEpicS;
                promoted.FeatureProjectId = pProjI; promoted.FeatureProjectTitle = pProjT; promoted.FeatureProjectState = pProjS;
                promoted.FeatureEpicGroupTitle = pGrpT; promoted.FeatureEpicGroupId = pGrpI;
                promoted.FeatureRank = nodeRank.TryGetValue(pFeatI, out var pfr) ? pfr : double.NaN;
                promoted.FeatureEpicRank = nodeRank.TryGetValue(pEpicI, out var per) ? per : double.NaN;
                promoted.FeatureEpicGroupRank = nodeRank.TryGetValue(pGrpI, out var pgr) ? pgr : double.NaN;
                promoted.FeatureProjectRank = nodeRank.TryGetValue(pProjI, out var ppr) ? ppr : double.NaN;
                promoted.FeatureIterationPath = nodeIter.TryGetValue(pFeatI, out var pfi) ? pfi : "";
                promoted.FeatureOutOfSprint = pFeatI > 0 && !InSprintScope(promoted.FeatureIterationPath);

                stories.Remove(orphanRow);
                orphanByParent.Remove(pid);
                stories.Add(promoted);
                storyById[pid] = promoted;
            }

            // 3b-2) Linha "(sem Story)": resolve a hierarquia PELO PROPRIO PAI das Tasks. Quando
            // o pai e uma Feature, ela aparece na coluna da Feature e o board pode oferecer a
            // criacao da Story que falta ali.
            foreach (var row in orphanByParent.Values.Where(r => r.OrphanParentId > 0))
            {
                var pid = row.OrphanParentId;
                var ptype = nodeType.TryGetValue(pid, out var pt) ? pt : "";
                var ptitle = nodeTitle.TryGetValue(pid, out var pti) ? pti
                           : featureTitle.TryGetValue(pid, out var pti2) ? pti2 : "";
                if (IsBoardFeatureType(ptype))
                {
                    row.FeatureId = pid;
                    row.FeatureTitle = ptitle;
                    row.FeatureAssignedTo = nodeOwner.TryGetValue(pid, out var pow) ? pow : "";
                    row.FeatureState = nodeState.TryGetValue(pid, out var pst) ? pst : "";
                    row.FeatureRank = nodeRank.TryGetValue(pid, out var prk2) ? prk2 : double.NaN;
                }
                var (_, _, _, _, oEpic, oEpicId, oEpicS, oProj, oProjId, oProjS, oGrp, oGrpId) = ResolveAncestry(pid);
                row.FeatureEpicId = oEpicId; row.FeatureEpicTitle = oEpic; row.FeatureEpicState = oEpicS;
                row.FeatureEpicGroupId = oGrpId; row.FeatureEpicGroupTitle = oGrp;
                row.FeatureProjectId = oProjId; row.FeatureProjectTitle = oProj; row.FeatureProjectState = oProjS;
                row.FeatureEpicRank = nodeRank.TryGetValue(oEpicId, out var oerk) ? oerk : double.NaN;
                row.FeatureProjectRank = nodeRank.TryGetValue(oProjId, out var oprk) ? oprk : double.NaN;
            }

            // O RANK do EPIC_GROUP em toda linha agrupada. Fica aqui, depois de montadas todas
            // elas, porque ha tres caminhos que criam linha (Story normal, Story promovida de
            // outra sprint e linha "(sem Story)") — preencher em cada um ja deixou passar um,
            // e a arvore do filtro mandava o grupo para o fim por falta justamente desse numero.
            foreach (var linha in stories)
                if (linha.FeatureEpicGroupId > 0 && double.IsNaN(linha.FeatureEpicGroupRank)
                    && nodeRank.TryGetValue(linha.FeatureEpicGroupId, out var rankGrupo))
                    linha.FeatureEpicGroupRank = rankGrupo;

            // 3c) Itens de nível (Feature/EPIC/Project na sprint) com EPIC/Project acima deles.
            var levelItems = new System.Collections.Generic.List<SprintLevelItem>();
            foreach (var li in levelRaw)
            {
                var (_, _, _, _, lEpic, lEpicId, lEpicS, lProj, lProjId, lProjS, _, _) = ResolveAncestry(li.Id);
                levelItems.Add(new SprintLevelItem(li.Id, li.Title, li.Kind, li.State, li.Who)
                {
                    IterationPath = li.Iter, Tags = li.Tags,
                    EpicId = lEpicId, EpicTitle = lEpic, EpicState = lEpicS,
                    ProjectId = lProjId, ProjectTitle = lProj, ProjectState = lProjS
                });
            }

            // 4) Colunas por estado, na ordem canônica. Os estados da Task no processo entram
            // mesmo sem card neles: só com os estados vistos, sprint toda em New tinha uma coluna
            // só e não havia para onde arrastar.
            var states = OrderTaskboardStates(statesSeen.Concat(await taskTypeStatesTask));
            if (states.Count == 0) states.Add("New");
            // Estados da Story no processo: a visão Projeto & Story e o seletor de estado da Story
            // oferecem todos, mesmo os que nenhuma Story da sprint tem agora.
            var storyTypeStates = (await Task.WhenAll(storyTypesSeen.Select(t =>
                    LoadTypeStatesAsync(ctx.OrgBase, proj, ctx.Authorization, t, ct))))
                .SelectMany(x => x).ToList();
            var storyStates = OrderTaskboardStates(storyTypeStates.Concat(stories.Select(x => x.State)));

            BoardLog.Write($"    board montado: {stories.Count} linha(s) | sem Feature: "
                + $"{stories.Count(x => x.FeatureId <= 0)} | sem EPIC: {stories.Count(x => x.FeatureEpicId <= 0)}"
                + $" | em EPIC_GROUP: {stories.Count(x => x.FeatureEpicGroupId > 0)}");
            BoardLog.Write("=== TaskBoard: carga concluida.");

            return new SprintBoard(states, stories, people.ToList()) { LevelItems = levelItems, StoryStates = storyStates };
        }

        // Nomes de exibicao dos campos customizados procurados, na ordem de
        // preferencia. O rotulo "HH Estimado" no formulario corresponde ao campo
        // "Esforço Estimado"; o inicio/fim sao "Data_Inicio"/"Data_Fim" (com
        // underscore — distintos de "Data Inicio"/"Data Fim"). Casamos pelo nome
        // EXATO (case-insensitive), sem remover espacos/underscores, para nao
        // confundir campos diferentes.
        // Os nomes aceitos vem do catalogo (NxDevOpsFieldCatalog): e a MESMA lista que a tela de
        // configuracao usa para detectar e que o Setup usa para criar. Tres copias da mesma regra
        // divergiram na primeira oportunidade, entao agora ha uma so.
        private static readonly string[] HoursFieldNames = NxDevOpsFieldCatalog.Names("effort");
        // Os tres de horas tambem saem do catalogo agora. O HH Original mantem, no fim da lista,
        // os apelidos do HH Estimado: ha organizacao que guarda o plano original no proprio campo
        // de esforco, e tirar isso quebraria quem ja importava assim.
        private static readonly string[] OriginalHoursFieldNames =
            NxDevOpsFieldCatalog.Names("originalHours")
                .Concat(new[] { "Esforço Estimado", "Esforco Estimado", "HH Estimado", "HH_Estimado" })
                .ToArray();
        private static readonly string[] RemainingHoursFieldNames = NxDevOpsFieldCatalog.Names("remainingHours");
        private static readonly string[] CurrentHoursFieldNames = NxDevOpsFieldCatalog.Names("currentHours");
        private static readonly string[] StartFieldNames = NxDevOpsFieldCatalog.Names("start");
        private static readonly string[] FinishFieldNames = NxDevOpsFieldCatalog.Names("finish");
        // Criterios de Aceitacao: campo padrao do DevOps (Agile/Scrum) em Feature/Epic/Story.
        // O reference name padrao e Microsoft.VSTS.Common.AcceptanceCriteria; os nomes de
        // exibicao variam com o idioma do processo.
        public const string AcceptanceCriteriaRef = "Microsoft.VSTS.Common.AcceptanceCriteria";
        private static readonly string[] AcceptanceFieldNames =
            { "Critérios de Aceitação", "Critério de Aceitação",
              "Criterios de Aceitacao", "Criterio de Aceitacao", "Acceptance Criteria" };
        private static readonly string[] PercAlocFieldNames = NxDevOpsFieldCatalog.Names("percAloc");
        private static readonly string[] PercConclusaoFieldNames = NxDevOpsFieldCatalog.Names("percConclusao");
        private static readonly string[] TipoCentroCustoFieldNames =
            { "Tipo_Centro_Custo", "TipoCentroCusto", "Tipo Centro Custo" };

        public static async Task<ImportResult> ImportAsync(
            TfsConnectionOptions options,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default,
            bool loadTasksOnImport = false)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (!options.IsValid)
                throw new InvalidOperationException("Conexão TFS incompleta: informe organização, projeto, PAT e o ID do work item raiz.");

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var authHeader = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // 1) Descobre os reference names dos campos customizados. Usa o nome
            //    configurado (config_nxproject.json) e, se nao achar, tenta os
            //    candidatos conhecidos como fallback.
            progress?.Report("Conectando e lendo os campos do DevOps...");
            var fieldMap = await LoadFieldMapAsync(orgBase, authHeader, cancellationToken);
            var hoursRef = ResolveField(fieldMap, options.EffortFieldName, HoursFieldNames);
            var remainingHoursRefImport = ResolveField(fieldMap, options.RemainingHoursFieldName, RemainingHoursFieldNames);
            var originalHoursRef = ResolveField(fieldMap, options.OriginalHoursFieldName, OriginalHoursFieldNames);
            var startRef = ResolveField(fieldMap, options.StartFieldName, StartFieldNames);
            var finishRef = ResolveField(fieldMap, options.FinishFieldName, FinishFieldNames);
            var percAlocRef = ResolveField(fieldMap, options.PercAlocFieldName, PercAlocFieldNames);
            var percConclusaoRef   = ResolveField(fieldMap, options.PercConclusaoFieldName, PercConclusaoFieldNames);
            var tipoCentroCustoRef = ResolveField(fieldMap, null, TipoCentroCustoFieldNames);
            var realizedHoursRef   = ResolveField(fieldMap, options.CurrentHoursFieldName, CurrentHoursFieldNames);

            // Sprints (iterations) do projeto. Carrega TODAS para o mapa de datas
            // (ancora das Stories sem data); as numeradas/exibidas serao so as
            // efetivamente usadas pelos work items (definidas apos baixar os itens).
            progress?.Report("Carregando as sprints (iterations) do projeto...");
            var allSprints = await LoadIterationsAsync(
                orgBase, options.TeamProject, authHeader, cancellationToken);
            var sprintStarts = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in allSprints)
                if (!string.IsNullOrEmpty(s.Path))
                    sprintStarts[s.Path!] = s.Start;

            // 2) Query recursiva de links hierarquicos a partir da raiz.
            progress?.Report("Consultando a hierarquia (Epic → Feature → Story)...");
            var edges = await LoadHierarchyEdgesAsync(orgBase, options.TeamProject, authHeader, options.RootWorkItemId, cancellationToken);

            // 3) Coleta todos os ids e baixa os campos em lote.
            var allIds = new HashSet<int> { options.RootWorkItemId };
            foreach (var (parent, child) in edges)
            {
                allIds.Add(parent);
                allIds.Add(child);
            }

            var requestedFields = new List<string>
            {
                "System.Id", "System.Title", "System.WorkItemType", "System.State",
                "System.AssignedTo", "System.IterationPath", "System.Description", "System.Tags",
                AcceptanceCriteriaRef,
                "Microsoft.VSTS.Common.StackRank",
                "Microsoft.VSTS.Common.BacklogPriority"
            };
            var syncVersionRef = ResolveField(fieldMap, options.SyncVersionFieldName, NxDevOpsFieldCatalog.Names("syncVersion"));
            var syncNameRef    = ResolveField(fieldMap, options.SyncNameFieldName,    new[] { "Sync_Name", "SyncName", "Sync Name" });
            // Tipo do EPIC (opcional): EPIC de BACKLOG não soma horas no total do projeto.
            var epicTypeRef = options.EpicTypeFieldEnabled && !string.IsNullOrWhiteSpace(options.EpicTypeFieldName)
                ? ResolveField(fieldMap, options.EpicTypeFieldName, new[] { options.EpicTypeFieldName, "EPIC_TYPE", "Tipo_Epic" })
                : null;
            if (epicTypeRef != null && !requestedFields.Contains(epicTypeRef)) requestedFields.Add(epicTypeRef);
            // Grupo administrador do NX (opcional): campo do work item raiz cujos membros podem sincronizar.
            var admGroupRef = options.AdmGroupFieldEnabled && !string.IsNullOrWhiteSpace(options.AdmGroupFieldName)
                ? ResolveField(fieldMap, options.AdmGroupFieldName, new[] { options.AdmGroupFieldName, "Adm_NX", "AdmNX" })
                : null;
            if (admGroupRef != null && !requestedFields.Contains(admGroupRef)) requestedFields.Add(admGroupRef);

            // Campos do work item raiz (Project) usados no apontamento de horas.
            var pepElementRef  = ResolveField(fieldMap, null, new[] { "Elemento_PEP", "Elemento PEP", "ElementoPEP" });
            var pepProjectRef  = ResolveField(fieldMap, null, new[] { "Nome_Projeto_PEP", "Nome Projeto PEP", "NomeProjetoPEP" });
            if (pepElementRef != null && !requestedFields.Contains(pepElementRef)) requestedFields.Add(pepElementRef);
            if (pepProjectRef != null && !requestedFields.Contains(pepProjectRef)) requestedFields.Add(pepProjectRef);

            if (hoursRef != null) requestedFields.Add(hoursRef);
            if (remainingHoursRefImport != null && !requestedFields.Contains(remainingHoursRefImport)) requestedFields.Add(remainingHoursRefImport);
            if (originalHoursRef != null) requestedFields.Add(originalHoursRef);
            if (startRef != null) requestedFields.Add(startRef);
            if (finishRef != null) requestedFields.Add(finishRef);
            if (percAlocRef != null) requestedFields.Add(percAlocRef);
            if (percConclusaoRef != null && !requestedFields.Contains(percConclusaoRef)) requestedFields.Add(percConclusaoRef);
            if (tipoCentroCustoRef != null) requestedFields.Add(tipoCentroCustoRef);
            if (realizedHoursRef   != null) requestedFields.Add(realizedHoursRef);
            if (syncVersionRef != null) requestedFields.Add(syncVersionRef);
            if (syncNameRef != null) requestedFields.Add(syncNameRef);

            // Campos Custom DevOps mapeados por tipo — adiciona ao requestedFields
            foreach (var kv in options.TypeFieldMappings)
                foreach (var fd in kv.Value.CustomDevopsFields)
                    if (!string.IsNullOrWhiteSpace(fd.Field) && !requestedFields.Contains(fd.Field))
                        requestedFields.Add(fd.Field);

            progress?.Report($"Baixando {allIds.Count} work item(s) em lote...");
            var items = await LoadWorkItemsAsync(
                orgBase, authHeader, allIds, requestedFields, cancellationToken, expandRelations: true);

            progress?.Report("Montando o cronograma...");
            if (!items.TryGetValue(options.RootWorkItemId, out var rootItem))
                throw new InvalidOperationException(
                    $"Work item raiz {options.RootWorkItemId} não encontrado ou sem acesso no projeto '{options.TeamProject}'.");

            // 4) Indexa filhos por pai (e pai por filho, para gravar TfsParentId).
            var childrenByParent = new Dictionary<int, List<int>>();
            var parentByChild = new Dictionary<int, int>();
            foreach (var (parent, child) in edges)
            {
                if (!childrenByParent.TryGetValue(parent, out var list))
                    childrenByParent[parent] = list = new List<int>();
                list.Add(child);
                parentByChild[child] = parent;
            }

            // 5) Monta o projeto NXProject.
            var rootStart = ReadDate(rootItem, startRef);

            // Data de início FIXA do projeto: o work item Project com a tag de início negociado
            // (a mesma das atividades, padrão DT-INI-NEG) diz "o projeto começa nesta data" — e
            // essa data ganha da âncora de sprint. Sem a tag, continua valendo a 1a sprint, que
            // é o que o NXProject sempre fez: a tag é a forma de dizer que a data foi decidida
            // por gente, não deduzida do calendário de sprints.
            var fixedTagName = string.IsNullOrWhiteSpace(options.FixedStartTagName)
                ? "DT-INI-NEG" : options.FixedStartTagName.Trim();
            var rootStartFixed = rootStart.HasValue
                && GetFixedStartTagAliases(fixedTagName)
                    .Any(tag => HasTag(rootItem.Tags, tag));

            // Lê as sprints (iterations) do DevOps para ancorar a numeração: a 1a
            // sprint usada pelo projeto vira "Sprint 1" e as seguintes contam em
            // sequência (2, 3, ...). Para isso, alinhamos a grade do cronograma —
            // início do projeto na 1a sprint e duração = cadência real das sprints.
            var (sprintAnchor, sprintDuration) = ComputeSprintAnchor(items.Values, sprintStarts);

            var project = new Project
            {
                Name = rootItem.Title,
                Description = $"Importado do TFS — {options.TeamProject} (#{options.RootWorkItemId})",
                StartDate = rootStartFixed ? rootStart!.Value
                          : sprintAnchor ?? rootStart ?? DateTime.Today,
                StartDateFixed = rootStartFixed,
                FirstSprintNumber = 1,
                SprintNumberingMode = "Sequencial",
                FilePath = null,
                DevOpsProjectOwner = string.IsNullOrWhiteSpace(rootItem.AssigneeName) ? null : rootItem.AssigneeName,
                PepElement     = ReadFieldText(rootItem, pepElementRef),
                PepProjectName = ReadFieldText(rootItem, pepProjectRef)
            };
            if (sprintDuration.HasValue)
                project.SprintDurationDays = sprintDuration.Value;
            // Processo do DevOps (Agile/Scrum/CMMI/Basic): define o campo de ordem do backlog
            // e é exibido no banner e na config do portfólio.
            project.DevOpsProcess = await LoadProcessNameAsync(orgBase, options.TeamProject, authHeader, cancellationToken);

            // Grupo administrador do NX: lê o campo do work item raiz e resolve os membros do grupo
            // do DevOps. Campo vazio/ausente = sem restrição (liberado para todos no Sincronizar).
            // O campo Adm_NX é de identidade (aponta um grupo) → valor é objeto {displayName,...}.
            // Lê pelo ref exato (resolvido pelo DISPLAY name) e cai no scan tolerante por nome.
            var admFieldNm = options.AdmGroupFieldEnabled ? options.AdmGroupFieldName?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(admFieldNm) && rootItem.Fields.ValueKind == JsonValueKind.Object)
            {
                // O campo Adm_NX aponta um grupo → valor objeto {displayName, id, descriptor}.
                var (admGroupName, admGroupId) = ReadGroupField(rootItem.Fields, admGroupRef, admFieldNm!);
                if (!string.IsNullOrWhiteSpace(admGroupName))
                {
                    project.AdmGroupName = admGroupName;
                    try
                    {
                        progress?.Report($"Resolvendo membros do grupo administrador '{admGroupName}'...");
                        project.AdmGroupMembers = await ResolveAdmGroupMemberKeysAsync(
                            options, orgBase, authHeader, admGroupName, admGroupId, cancellationToken);
                    }
                    catch (Exception ex) { progress?.Report($"Aviso: não foi possível resolver o grupo administrador '{admGroupName}': {ex.Message}"); }
                }
            }

            var resourcesByKey = new Dictionary<string, Resource>(StringComparer.OrdinalIgnoreCase);
            AddResourceIfAssigned(project, resourcesByKey, rootItem, options.HoursPerDay);

            // Sprints exibidas/numeradas: usadas pelos work items + futuras dentro da
            // janela configurada (FutureSprintDays) para o dropdown de escolha de sprint.
            foreach (var s in SelectUsedSprints(items.Values, allSprints, options.FutureSprintDays))
                project.Sprints.Add(s);

            var context = new BuildContext
            {
                Items = items,
                ChildrenByParent = childrenByParent,
                HoursRef = hoursRef,
                RemainingHoursRef = remainingHoursRefImport,
                OriginalHoursRef = originalHoursRef,
                StartRef = startRef,
                FinishRef = finishRef,
                PercAlocRef = percAlocRef,
                PercConclusaoRef = percConclusaoRef,
                TipoCentroCustoRef = tipoCentroCustoRef,
                CurrentHoursRef    = realizedHoursRef,
                SyncVersionRef = syncVersionRef,
                EpicTypeRef = epicTypeRef,
                HoursPerDay = options.HoursPerDay <= 0 ? ProjectCalendarService.WorkingHoursPerDay : options.HoursPerDay,
                ProjectStart = project.StartDate,
                SprintStartByPath = sprintStarts,
                ParentByChild = parentByChild,
                Project = project,
                ResourcesByKey = resourcesByKey,
                FixedStartTagName = string.IsNullOrWhiteSpace(options.FixedStartTagName) ? "DT-INI-NEG" : options.FixedStartTagName.Trim(),
                CustomDevopsFieldsByType = options.TypeFieldMappings
                    .Where(kv => kv.Value.CustomDevopsFields.Count > 0)
                    .ToDictionary(kv => kv.Key, kv => kv.Value.CustomDevopsFields, StringComparer.OrdinalIgnoreCase)
            };

            // Filhos diretos do raiz viram ramos do cronograma quando forem
            // Epic, Feature ou Story. Em alguns backlogs, Stories em New ficam
            // diretamente abaixo do item raiz, e nao dentro de um Epic.
            foreach (var childId in OrderedChildren(childrenByParent, options.RootWorkItemId, items))
            {
                if (!items.TryGetValue(childId, out var child)) continue;
                if (!IsImportRootType(child.WorkItemType)) continue;

                var task = BuildBranch(context, childId, level: 0);
                if (task != null)
                    project.Tasks.Add(task);
            }

            if (loadTasksOnImport)
            {
                progress?.Report("Carregando Tasks complementares das Stories...");
                var loadedTasks = await LoadStoryChildTasksOnImportAsync(
                    project,
                    options,
                    resourcesByKey,
                    progress,
                    cancellationToken);
                context.Report.LogInfo($"Tasks complementares: {loadedTasks} Task(s) carregada(s) na importação.");
            }

            NormalizeIds(project.Tasks);

            // Work item sem StackRank/BacklogPriority no DevOps: o NX CALCULA o rank que
            // falta a partir da posição em que o item veio, para a ordem ficar estável e
            // visível corretamente. O valor calculado sobe para o TFS no próximo
            // Export → Sincronizar (o Sync grava StackRank).
            var ranksCalculados = FillMissingBacklogRanks(project.Tasks);
            if (ranksCalculados.Count > 0)
            {
                // Informativo (não é falha nem aviso): o NX já mostra na ordem correta. Uma
                // linha só — antes listava cada item e inflava a contagem de "Avisos/Erros".
                context.Report.LogInfo($"Ordem do backlog: {ranksCalculados.Count} item(ns) vieram do DevOps sem StackRank. "
                    + "O NXProject calculou a ordem pela posição recebida e já mostra na ordem correta; "
                    + "use Export → Sincronizar para gravar esse rank no TFS.");
            }

            // Etapa 2: leitura separada dos links de predecessora via WIQL.
            progress?.Report("Lendo os links de predecessoras...");
            var depLinks = await LoadDependencyLinksAsync(
                orgBase, options.TeamProject, authHeader, allIds, cancellationToken);
            var externalPredTfsIds = ApplyTfsPredecessors(project.Tasks, depLinks);
            RepositionMarcosAfterPredecessors(project.Tasks);
            foreach (var t in project.Tasks)
                t.RecalcSummary();

            if (project.Tasks.Count == 0)
                throw new InvalidOperationException(
                    "Nenhum Epic/Feature/Story encontrado abaixo do work item raiz informado.");

            // Etapa 3: resolve predecessoras externas (fora do escopo deste import).
            if (externalPredTfsIds.Count > 0)
            {
                progress?.Report("Resolvendo predecessoras externas...");
                var extItems = await FetchWorkItemsByIdsAsync(
                    orgBase, options.TeamProject, authHeader, externalPredTfsIds, cancellationToken);
                foreach (var extId in externalPredTfsIds.OrderBy(x => x))
                {
                    context.Report.ExternalPredecessors++;
                    if (extItems.TryGetValue(extId, out var extItem))
                    {
                        if (IsStoryType(extItem.WorkItemType))
                            context.Report.LogWarning(
                                $"[PRED EXTERNA] #{extId} \"{extItem.Title}\" é uma Story fora do escopo deste import (type={extItem.WorkItemType}, state={extItem.State}).");
                        else
                            context.Report.LogWarning(
                                $"[PRED EXTERNA] #{extId} \"{extItem.Title}\" fora de escopo (type={extItem.WorkItemType}, state={extItem.State}).");
                    }
                    else
                    {
                        context.Report.LogWarning($"[PRED EXTERNA] #{extId} não encontrado no DevOps ou sem acesso.");
                    }
                }
            }

            return new ImportResult(project, context.Report);
        }

        // ── Sincronizacao (Export -> TFS/DevOps) ─────────────────────────────

        // ── Relatório de Importação ──────────────────────────────────────────

        public sealed class ImportReport
        {
            public int StoriesStateFixed;
            public int ExternalPredecessors;
            public List<SyncLogEntry> Log = new();

            public void LogInfo(string msg)    => Log.Add(new SyncLogEntry(SyncLogLevel.Success, msg));
            public void LogWarning(string msg) => Log.Add(new SyncLogEntry(SyncLogLevel.Warning, msg));
            public void LogError(string msg)   => Log.Add(new SyncLogEntry(SyncLogLevel.Error,   msg));

            public bool HasIssues => Log.Any(e => e.Level == SyncLogLevel.Error);
        }

        /// <summary>Log da ultima importacao, junto do projeto a que ele pertence. O relatorio e
        /// guardado porque a janela deixou de abrir sozinha quando da certo (sai pelo botao "Ver
        /// log"), e o projeto vem junto para o log nao aparecer solto quando se troca a combo.</summary>
        public sealed class LastImportLogInfo
        {
            public ImportReport Report { get; init; } = new();
            public int RootWorkItemId { get; init; }
            public string ProjectName { get; init; } = "";
        }

        public static LastImportLogInfo? LastImportLog { get; set; }

        public sealed class ImportResult
        {
            public Project Project { get; }
            public ImportReport Report { get; }
            public ImportResult(Project project, ImportReport report) { Project = project; Report = report; }
        }

        public enum SyncLogLevel { Success, Warning, Error }

        public sealed class SyncLogEntry
        {
            public SyncLogLevel Level { get; }
            public string Message { get; }
            public SyncLogEntry(SyncLogLevel level, string message) { Level = level; Message = message; }
        }

        public sealed class SyncConflictItem
        {
            public ProjectTask Task { get; init; } = null!;
            public int TfsVersion { get; init; }
            public int LocalVersion { get; init; }
            public string ChangedBy { get; init; } = "";
            public bool AllowStartedOverwrite { get; init; }
            // Snapshot dos valores TFS no momento do conflito
            public string TfsTitle  { get; init; } = "";
            public string TfsState  { get; init; } = "";
            public string TfsTags   { get; init; } = "";
            public double? TfsHours { get; init; }
            public DateTime? TfsStart  { get; init; }
            public DateTime? TfsFinish { get; init; }
            // Valores locais (lidos diretamente da tarefa)
            public string LocalTitle  => Task.Name ?? "";
            public string LocalState  => Task.TfsState ?? "";
            public string LocalTags   => Task.Tags ?? "";
            public double? LocalHours => Task.EstimatedHours;
            public DateTime? LocalStart  => Task.Start == default ? null : Task.Start;
            public DateTime? LocalFinish => GetTfsFinishDate(Task);
            public string TfsType => Task.TfsType ?? "";
            public int TfsId => Task.TfsId ?? 0;
            // Atividade já iniciada (% > 0) não deve ser sobrescrita automaticamente no merge.
            public double LocalPercentComplete => Task.PercentComplete;
            public bool IsStarted => Task.PercentComplete > 0.0001;
            public bool CanOverwrite => AllowStartedOverwrite || !IsStarted;
        }

        public sealed class SyncReport
        {
            public int Updated;
            public int Created;
            public int Reparented;
            public int Skipped;
            public int NotFound;
            public int Conflicts;
            // Detalhes por item (sucesso, aviso, erro).
            public List<SyncLogEntry> Log = new();
            // Features/Stories que ficaram sem sprint (IterationPath vazio).
            public List<string> WithoutSprint = new();
            // Itens com conflito de concorrência, para resolução manual.
            public List<SyncConflictItem> ConflictItems = new();

            // Mantido para compatibilidade; redireciona para Log.
            public List<string> Messages => Log
                .Where(e => e.Level != SyncLogLevel.Success)
                .Select(e => e.Message)
                .ToList();

            public void LogSuccess(string msg) => Log.Add(new SyncLogEntry(SyncLogLevel.Success, msg));
            public void LogWarning(string msg) => Log.Add(new SyncLogEntry(SyncLogLevel.Warning, msg));
            public void LogError(string msg)   => Log.Add(new SyncLogEntry(SyncLogLevel.Error,   msg));

            public override string ToString()
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Atualizados: {Updated}");
                if (Created > 0) sb.AppendLine($"Criados no DevOps: {Created}");
                if (Reparented > 0) sb.AppendLine($"Reparentados (parent atualizado): {Reparented}");
                sb.AppendLine($"Sem alteracao: {Skipped}");
                if (NotFound > 0) sb.AppendLine($"Nao encontrados no DevOps: {NotFound}");
                if (Conflicts > 0) sb.AppendLine($"⚠ CONFLITOS DE CONCORRÊNCIA: {Conflicts} item(ns) descartados — verifique o log (vermelho) e reimporte se necessário.");
                foreach (var e in Log.Where(e => e.Level != SyncLogLevel.Success))
                    sb.AppendLine(e.Message);
                if (WithoutSprint.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"Atividades sem sprint ({WithoutSprint.Count}):");
                    foreach (var name in WithoutSprint)
                        sb.AppendLine($"  • {name}");
                }
                return sb.ToString().TrimEnd();
            }
        }

        /// <summary>
        /// Sincroniza tarefas vinculadas de volta para o DevOps:
        ///  - TfsId == 0 → CRIA o work item (Epic/Feature/Story) e grava o id retornado;
        ///  - TfsId > 0 → atualiza Título/Descrição e horas quando mudaram;
        ///    início só se o TFS já tiver início não-nulo; fim só se o estado encerrado;
        ///    e reparenta no DevOps se o pai hierárquico mudou (validando antes).
        /// </summary>
        /// <summary>
        /// Falha se houver atividades com o MESMO ID interno (estado inconsistente que
        /// poderia criar/atualizar o work item errado). Chamado no início do Sync.
        /// </summary>
        public static void EnsureNoDuplicateTaskIds(Project project)
        {
            var all = new List<ProjectTask>();
            void Walk(IEnumerable<ProjectTask> ts)
            {
                foreach (var t in ts) { all.Add(t); Walk(t.Children); }
            }
            Walk(project.Tasks);

            var dupIds = all.GroupBy(t => t.Id).Where(g => g.Count() > 1).OrderBy(g => g.Key).ToList();
            if (dupIds.Count > 0)
                throw new InvalidOperationException(
                    "Sincronização bloqueada: existem atividades com o MESMO ID interno — " +
                    string.Join("; ", dupIds.Select(g => $"ID {g.Key}: " + string.Join(" | ", g.Select(t => $"\"{t.Name}\"")))) +
                    ". Feche sem salvar e reabra o cronograma antes de sincronizar.");
        }

        /// <summary>
        /// Falha se alguma Story tiver duas Tasks filhas com o MESMO nome — a recuperação
        /// de vínculo por nome e o merge do Task Plan dependem do nome ser único na Story.
        /// </summary>
        public static void EnsureNoDuplicateTaskNamesInStory(Project project)
        {
            var problems = new List<string>();
            void Walk(IEnumerable<ProjectTask> ts)
            {
                foreach (var t in ts)
                {
                    if (IsStoryType(t.TfsType))
                    {
                        var dups = t.Children
                            .Where(c => IsTaskType(c.TfsType) && !string.IsNullOrWhiteSpace(c.Name))
                            .GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                            .Where(g => g.Count() > 1)
                            .ToList();
                        foreach (var g in dups)
                            problems.Add($"Story \"{t.Name}\": Task \"{g.Key}\" (×{g.Count()})");
                    }
                    Walk(t.Children);
                }
            }
            Walk(project.Tasks);

            if (problems.Count > 0)
                throw new InvalidOperationException(
                    "Sincronização bloqueada: a mesma Story não pode ter duas Tasks com o MESMO nome — " +
                    string.Join("; ", problems) +
                    ". Renomeie ou remova as duplicadas antes de sincronizar.");
        }

        /// <summary>Andamento da sincronização, para a tela de progresso.
        /// Total = 0 quando a etapa não tem contagem (indeterminado).</summary>
        public sealed record SyncProgress(string Phase, int Current, int Total, string Item);

        public static async Task<SyncReport> SyncAsync(
            Project project, TfsConnectionOptions options, CancellationToken cancellationToken = default,
            HashSet<int>? forceOverwriteIds = null, IProgress<SyncProgress>? progress = null)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.OrganizationUrl) ||
                string.IsNullOrWhiteSpace(options.TeamProject) ||
                string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                throw new InvalidOperationException("Conexão TFS incompleta: informe organização, projeto e PAT (use Importar → TFS para configurar).");

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // Falha RÁPIDA (antes de qualquer chamada de rede): ID interno duplicado
            // e Tasks de mesmo nome na mesma Story.
            EnsureNoDuplicateTaskIds(project);
            EnsureNoDuplicateTaskNamesInStory(project);

            var fieldMap = await LoadFieldMapAsync(orgBase, auth, cancellationToken);
            var hoursRef = ResolveField(fieldMap, options.EffortFieldName, HoursFieldNames);
            var originalHoursRef  = ResolveField(fieldMap, options.OriginalHoursFieldName, OriginalHoursFieldNames);
            var remainingHoursRef = ResolveField(fieldMap, options.RemainingHoursFieldName, RemainingHoursFieldNames);
            var realizedHoursRef  = ResolveField(fieldMap, options.CurrentHoursFieldName, CurrentHoursFieldNames);
            var startRef = ResolveField(fieldMap, options.StartFieldName, StartFieldNames);
            var finishRef = ResolveField(fieldMap, options.FinishFieldName, FinishFieldNames);
            var percAlocRef = ResolveField(fieldMap, options.PercAlocFieldName, PercAlocFieldNames);
            var percConclusaoRef = ResolveField(fieldMap, options.PercConclusaoFieldName, PercConclusaoFieldNames);
            var syncVersionRef = ResolveField(fieldMap, options.SyncVersionFieldName, NxDevOpsFieldCatalog.Names("syncVersion"));
            var syncNameRef    = ResolveField(fieldMap, options.SyncNameFieldName,    new[] { "Sync_Name", "SyncName", "Sync Name" });
            // Tipo do EPIC (opcional): só é gravado de volta quando MUDOU no cronograma.
            var syncEpicTypeRef = options.EpicTypeFieldEnabled && !string.IsNullOrWhiteSpace(options.EpicTypeFieldName)
                ? ResolveField(fieldMap, options.EpicTypeFieldName, new[] { options.EpicTypeFieldName, "EPIC_TYPE", "Tipo_Epic" })
                : null;

            // Campo de aprovação da Task (opcional): a sincronização OFICIALIZA a aprovação —
            // uma Task que chega como não aprovada sai daqui aprovada.
            var approvedRef = options.ApprovedFieldEnabled && !string.IsNullOrWhiteSpace(options.ApprovedFieldName)
                ? ResolveField(fieldMap, options.ApprovedFieldName, new[] { options.ApprovedFieldName, "Approved", "Aprovado" })
                : null;

            // Resolve refs por tipo (TypeFieldMappings sobrescreve os globais por tipo)
            string? ResolveForType(string? tfsType, Func<TypeFieldConfig, string?> getter, string? globalRef)
            {
                if (tfsType != null &&
                    options.TypeFieldMappings.TryGetValue(tfsType, out var cfg) &&
                    !string.IsNullOrWhiteSpace(getter(cfg)))
                    return ResolveField(fieldMap, getter(cfg), Array.Empty<string>()) ?? getter(cfg)!.Trim();
                return globalRef;
            }

            // Atualiza datas de início/fim das sprints a partir do DevOps.
            var allSprints = await LoadIterationsAsync(orgBase, options.TeamProject, auth, cancellationToken);
            foreach (var s in allSprints)
            {
                if (string.IsNullOrEmpty(s.Path)) continue;
                var existing = project.Sprints.FirstOrDefault(ps =>
                    string.Equals(ps.Path, s.Path, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Start = s.Start;
                    existing.End   = s.End;
                }
            }

            // Top-down: pais antes dos filhos (garante criar o pai antes de criar/reparentar o filho).
            var tasks = new List<ProjectTask>();
            CollectLinkedTasks(project.Tasks, tasks);
            var tasksById = tasks
                .GroupBy(t => t.Id)
                .ToDictionary(g => g.Key, g => g.First());

            var report = new SyncReport();
            progress?.Report(new SyncProgress("Preparando a sincronização...", 0, 0, ""));

            // ORDEM DO BACKLOG, nos dois sentidos. O que diz quem mandou e o rank COMO VEIO NO
            // IMPORT, guardado aqui antes de qualquer recalculo:
            //
            //   • mudou no cronograma (desejado != importado)  -> voce arrastou no NX: publica;
            //   • mudou so no servidor (atual != importado)    -> arrastaram no DevOps: respeita.
            //
            // Sem essa terceira referencia, "desejado != atual" misturava os dois casos — e era
            // por isso que um EPIC arrastado no DevOps voltava sozinho para a posicao antiga.
            var rankImportado = tasks
                .Where(t => t.TfsId is > 0)
                .GroupBy(t => t.TfsId!.Value)
                .ToDictionary(g => g.Key, g => g.First().TfsStackRank);

            var rankChanges = new List<StackRankChange>();
            ApplyDesiredStackRanks(project.Tasks, rankChanges);
            if (rankChanges.Count > 0)
            {
                report.LogWarning($"⚠ Ordem do backlog: {rankChanges.Count} item(ns) mudaram de posicao no cronograma "
                    + "e terao a POSICAO publicada no DevOps. Item reordenado NO DEVOPS depois do import e respeitado.");
                foreach (var c in rankChanges)
                    report.LogWarning($"    • \"{c.Name}\" (em \"{c.Parent}\"): rank "
                        + $"{(c.FromRank.HasValue ? c.FromRank.Value.ToString("0") : "sem rank")} → {c.ToRank:0}");
            }

            report.LogSuccess($"[config] hoursRef={hoursRef ?? "(não resolvido)"} | startRef={startRef ?? "(não resolvido)"} | finishRef={finishRef ?? "(não resolvido)"} | percAlocRef={percAlocRef ?? "(não resolvido)"} | percConclusaoRef={percConclusaoRef ?? "(não resolvido)"}");

            if (tasks.Count == 0)
            {
                report.LogWarning("Nenhuma tarefa vinculada ao DevOps (clique no ID para vincular ou digite 0 para criar).");
                return report;
            }

            // Lê os itens existentes (TfsId > 0) com relations (para detectar o pai atual).
            var existingIds = tasks.Where(t => t.TfsId.HasValue && t.TfsId.Value > 0).Select(t => t.TfsId!.Value).ToList();
            var requested = new List<string> { "System.Id", "System.Title", "System.State", "System.Description" };
            if (hoursRef != null) requested.Add(hoursRef);
            if (originalHoursRef  != null && !requested.Contains(originalHoursRef))  requested.Add(originalHoursRef);
            if (remainingHoursRef != null && !requested.Contains(remainingHoursRef)) requested.Add(remainingHoursRef);
            if (realizedHoursRef  != null && !requested.Contains(realizedHoursRef))  requested.Add(realizedHoursRef);
            if (startRef != null) requested.Add(startRef);
            if (finishRef != null) requested.Add(finishRef);
            if (percAlocRef != null) requested.Add(percAlocRef);
            if (percConclusaoRef != null && !requested.Contains(percConclusaoRef)) requested.Add(percConclusaoRef);
            if (syncVersionRef != null) requested.Add(syncVersionRef);
            if (syncNameRef != null) requested.Add(syncNameRef);
            requested.Add("Microsoft.VSTS.Common.Priority"); // Priority para Tasks
            requested.Add("Microsoft.VSTS.Common.StackRank");
            requested.Add("Microsoft.VSTS.Common.BacklogPriority");

            void AddRequestedMappedField(string? fieldName)
            {
                if (string.IsNullOrWhiteSpace(fieldName)) return;
                var refName = ResolveField(fieldMap, fieldName, Array.Empty<string>()) ?? fieldName.Trim();
                if (!requested.Contains(refName))
                    requested.Add(refName);
            }

            foreach (var cfg in options.TypeFieldMappings.Values)
            {
                AddRequestedMappedField(cfg.EffortField);
                AddRequestedMappedField(cfg.StartField);
                AddRequestedMappedField(cfg.FinishField);
                AddRequestedMappedField(cfg.PercAlocField);
                AddRequestedMappedField(cfg.PercConclusaoField);
            }

            // Campos Custom DevOps — necessário para comparar valor atual antes de enviar patch
            foreach (var kv in options.TypeFieldMappings)
                foreach (var fd in kv.Value.CustomDevopsFields)
                    if (!string.IsNullOrWhiteSpace(fd.Field) && !requested.Contains(fd.Field))
                        requested.Add(fd.Field);

            var current = existingIds.Count > 0
                ? await LoadWorkItemsAsync(orgBase, auth, existingIds, requested, cancellationToken, expandRelations: true)
                : new Dictionary<int, WorkItem>();

            var preCreatedIds = new List<int>();

            progress?.Report(new SyncProgress("Criando itens novos...", 0, 0, ""));
            // Pré-etapa: qualquer atividade interna (I:) que já tenha tipo DevOps precisa
            // virar TfsId antes de sincronizarmos links de predecessora de outras atividades.
            foreach (var task in tasks)
            {
                if (IsNoDevOpsType(task.TfsType)
                    || task.HasTfsLink)
                    continue;

                var desiredParent = ResolveDesiredParent(task, options.RootWorkItemId);
                if (desiredParent <= 0)
                    continue;

                var createType = task.TfsType;
                if (string.IsNullOrWhiteSpace(createType))
                {
                    createType = task.Parent?.TfsType switch
                    {
                        "Epic"    => "Feature",
                        "Feature" => "User Story",
                        _         => "User Story"
                    };
                    task.TfsType = createType;
                }

                var existingChild = await FindExistingChildByTitleAndTypeAsync(
                    orgBase,
                    options.TeamProject,
                    auth,
                    desiredParent,
                    createType,
                    task.Name,
                    cancellationToken);

                if (existingChild != null)
                {
                    task.TfsId = existingChild.Id;
                    task.TfsParentId = desiredParent;
                    task.IsPendingTfsCreate = false;
                    current[existingChild.Id] = existingChild;
                    report.LogSuccess($"{createType} - #{existingChild.Id} ({task.Name}): já existia no DevOps; vínculo recuperado pelo nome no mesmo pai.");
                    await PostPlanObservationAsync(options, task, report, cancellationToken);
                    continue;
                }

                var createHoursRef  = ResolveForType(task.TfsType, c => c.EffortField,        hoursRef);
                var createStartRef  = ResolveForType(task.TfsType, c => c.StartField,         startRef);
                var createFinishRef = ResolveForType(task.TfsType, c => c.FinishField,        finishRef);
                var createPercAloc  = ResolveForType(task.TfsType, c => c.PercAlocField,      percAlocRef);
                var createPercConc  = ResolveForType(task.TfsType, c => c.PercConclusaoField, percConclusaoRef);

                options.TypeFieldMappings.TryGetValue(task.TfsType ?? "", out var cfgForClass);
                if (cfgForClass == null) options.TypeFieldMappings.TryGetValue("*", out cfgForClass);
                var classFields = cfgForClass?.CustomDevopsFields ?? [];
                if (classFields.Count == 0
                    && string.Equals(task.TfsType, "Feature", StringComparison.OrdinalIgnoreCase))
                {
                    classFields = [new ClassificationFieldDef { Field = "Custom.Type", FieldType = "Picklist" }];
                    if (string.IsNullOrWhiteSpace(task.TfsClassification))
                        task.TfsClassification = "Feature";
                }

                var createOps = BuildCreateOps(
                    task,
                    desiredParent,
                    orgBase,
                    createHoursRef,
                    createStartRef,
                    createFinishRef,
                    tasksById,
                    syncPredecessorLinks: false,
                    percAlocRef: createPercAloc,
                    originalHoursRef: originalHoursRef,
                    remainingHoursRef: remainingHoursRef,
                    realizedHoursRef: realizedHoursRef,
                    extraFields: options.ExtraCreateFields,
                    classificationFields: classFields,
                    percConcRef: createPercConc,
                    approvedRef: approvedRef,
                    process: project.DevOpsProcess,
                    fixedStartTagName: options.FixedStartTagName);
                var newId = await CreateWorkItemAsync(orgBase, auth, options.TeamProject, createType, createOps, cancellationToken);
                task.TfsId = newId;
                task.TfsParentId = desiredParent;
                task.IsPendingTfsCreate = false;
                preCreatedIds.Add(newId);
                report.Created++;
                report.LogSuccess($"{createType} - #{newId} ({task.Name}): criado.");
                await PostPlanObservationAsync(options, task, report, cancellationToken);
            }

            if (preCreatedIds.Count > 0)
            {
                var createdItems = await LoadWorkItemsAsync(
                    orgBase,
                    auth,
                    preCreatedIds,
                    requested,
                    cancellationToken,
                    expandRelations: true);
                foreach (var item in createdItems)
                    current[item.Key] = item.Value;
            }

            var syncTotal = tasks.Count;
            var syncDone = 0;
            foreach (var task in tasks)
            {
                // Andamento por item (Epic/Feature/Story/Task) para a tela de progresso.
                syncDone++;
                progress?.Report(new SyncProgress("Sincronizando itens", syncDone, syncTotal,
                    $"{TaskSyncLabel(task)} — {task.Name}"));
                // Declarados antes do try para ficarem acessíveis no catch (retry sem predecessoras).
                var ops              = new List<object>();
                var changes          = new List<string>();
                var predecessorAddOps = new List<object>();
                try
                {
                    // Tarefas marcadas como "No DevOps" ou com TfsId negativo nunca são enviadas ao TFS.
                    if (IsNoDevOpsType(task.TfsType)
                        || task.TfsId < 0)
                        continue;

                    // Pai desejado = pai na hierarquia do NXProject (usa TfsId atualizado, inclusive
                    // se o pai acabou de ser criado nesta mesma execução de SyncAsync).
                    // IsPendingTfsCreate ou TfsId == 0/null → item ainda não existe no DevOps.
                    var parentTask = task.Parent;
                    int desiredParent = ResolveDesiredParent(task, options.RootWorkItemId);

                    // Task só grava/sincroniza sob uma STORY. Se o ancestral vinculado mais
                    // próximo não é Story (ex.: a Story pai ainda não ganhou o ID DevOps),
                    // pula com aviso — nunca cria/reparenta a Task sob Feature/Epic/Project.
                    var parentViolation = TaskParentViolation(task);
                    if (parentViolation != null)
                    {
                        report.LogWarning($"{TaskSyncLabel(task)} ({task.Name}): Task só pode ficar sob uma Story no DevOps — o pai vinculado mais próximo é \"{parentViolation}\". Sincronize/vincule a Story pai primeiro.");
                        continue;
                    }

                    if (task.IsPendingTfsCreate || !task.TfsId.HasValue || task.TfsId.Value == 0)
                    {
                        // CRIAR no DevOps.
                        if (desiredParent <= 0)
                        {
                            // Se o pai tem TfsType != "No DevOps" e está no cronograma, é provável
                            // que o pai precise ser criado primeiro e está fora da ordem de coleção.
                            if (parentTask != null && !string.Equals(parentTask.TfsType?.Trim(), "No DevOps", StringComparison.OrdinalIgnoreCase))
                                report.LogWarning($"{TaskSyncLabel(task)} ({task.Name}): o pai \"{parentTask.Name}\" ainda não tem vínculo DevOps. Sincronize novamente após vincular/criar o pai.");
                            else
                                report.LogWarning($"{TaskSyncLabel(task)} ({task.Name}): pai sem vínculo DevOps; vincule/crie o pai primeiro.");
                            continue;
                        }

                        // Infere o tipo a partir do pai quando não definido.
                        var createType = task.TfsType;
                        if (string.IsNullOrWhiteSpace(createType))
                        {
                            // Filho de um EPIC_GROUP e outro EPIC, nao uma Feature: o grupo
                            // agrupa EPICs (Melhorias por sprint, por exemplo) e pular esse nivel
                            // criaria entrega sem o EPIC que a explica.
                            createType = EpicTypes.IsGroup(task.Parent?.EpicType) ? "Epic"
                                : task.Parent?.TfsType switch
                                {
                                    "Epic"    => "Feature",
                                    "Feature" => "User Story",
                                    _         => "User Story"
                                };
                            task.TfsType = createType;
                        }

                        // Resolve refs por tipo para criação (antes de ter o loop principal que define typeHoursRef etc.)
                        var createHoursRef  = ResolveForType(task.TfsType, c => c.EffortField,        hoursRef);
                        var createStartRef  = ResolveForType(task.TfsType, c => c.StartField,         startRef);
                        var createFinishRef = ResolveForType(task.TfsType, c => c.FinishField,        finishRef);
                        var createPercAloc  = ResolveForType(task.TfsType, c => c.PercAlocField,      percAlocRef);
                        var createPercConc  = ResolveForType(task.TfsType, c => c.PercConclusaoField, percConclusaoRef);
                        // Campos de classificação configurados para este tipo
                        options.TypeFieldMappings.TryGetValue(task.TfsType ?? "", out var cfgForClass);
                        if (cfgForClass == null) options.TypeFieldMappings.TryGetValue("*", out cfgForClass);
                        var classFields = cfgForClass?.CustomDevopsFields ?? [];
                        // Compat: Feature sem mapeamento → Custom.Type como padrão
                        if (classFields.Count == 0
                            && string.Equals(task.TfsType, "Feature", StringComparison.OrdinalIgnoreCase))
                        {
                            classFields = [new ClassificationFieldDef { Field = "Custom.Type", FieldType = "Picklist" }];
                            if (string.IsNullOrWhiteSpace(task.TfsClassification))
                                task.TfsClassification = "Feature";
                        }
                        // Atividade exibida como I: ainda não tem vínculo real com DevOps.
                        // Antes de criar, tenta recuperar um filho já existente no mesmo pai,
                        // com o mesmo tipo e nome, e reaproveitar o ID do DevOps.
                        var shouldRecoverInternalLink = !task.HasTfsLink;
                        var existingChild = shouldRecoverInternalLink
                            ? await FindExistingChildByTitleAndTypeAsync(
                                orgBase,
                                options.TeamProject,
                                auth,
                                desiredParent,
                                createType,
                                task.Name,
                                cancellationToken)
                            : null;

                        if (existingChild != null)
                        {
                            task.TfsId = existingChild.Id;
                            task.TfsParentId = desiredParent;
                            task.IsPendingTfsCreate = false;
                            current[existingChild.Id] = existingChild;
                            report.LogSuccess($"{createType} - #{existingChild.Id} ({task.Name}): já existia no DevOps; vínculo recuperado pelo nome no mesmo pai.");
                            await PostPlanObservationAsync(options, task, report, cancellationToken);
                        }
                        else
                        {
                            var createOps = BuildCreateOps(task, desiredParent, orgBase, createHoursRef, createStartRef, createFinishRef, tasksById, options.SyncPredecessorLinks, createPercAloc, originalHoursRef, remainingHoursRef, realizedHoursRef, options.ExtraCreateFields, classFields, createPercConc, approvedRef, project.DevOpsProcess, options.FixedStartTagName);
                            var newId = await CreateWorkItemAsync(orgBase, auth, options.TeamProject, createType, createOps, cancellationToken);
                            task.TfsId = newId;
                            task.TfsParentId = desiredParent;
                            task.IsPendingTfsCreate = false;
                            report.Created++;
                            report.LogSuccess($"{createType} - #{newId} ({task.Name}): criado.");
                            await PostPlanObservationAsync(options, task, report, cancellationToken);
                            continue;
                        }
                    }

                    // ATUALIZAR item existente.
                    if (!current.TryGetValue(task.TfsId.Value, out var wi))
                    {
                        report.NotFound++;
                        report.LogError($"{TaskSyncLabel(task)} ({task.Name}): não encontrado no DevOps.");
                        continue;
                    }

                    // ── Controle de concorrência ────────────────────────────────────────
                    // Compara a versão que temos (importada) com a versão atual no TFS.
                    // Se o TFS tem versão maior, só registra conflito depois de comparar
                    // os atributos que realmente seriam gravados pelo NXProject.
                    int? versionAheadTfsVersion = null;
                    string? versionAheadSavedBy = null;
                    bool versionAheadByCurrentUser = false;
                    if (syncVersionRef != null && task.SyncVersion.HasValue)
                    {
                        var tfsVersion = (int)(ReadDouble(wi, syncVersionRef) ?? 0);
                        bool forcedOverwrite = forceOverwriteIds != null && task.TfsId.HasValue && forceOverwriteIds.Contains(task.TfsId.Value);
                        if (!forcedOverwrite && tfsVersion > task.SyncVersion.Value)
                        {
                            var whoSaved = ReadSyncUserName(wi, syncNameRef);
                            versionAheadTfsVersion = tfsVersion;
                            versionAheadSavedBy = whoSaved;
                            versionAheadByCurrentUser = IsCurrentSyncUser(whoSaved);
                        }
                        else if (task.HasSyncConflict)
                        {
                            task.HasSyncConflict = false;
                        }
                    }

                    ops.Clear();
                    changes.Clear();
                    predecessorAddOps.Clear();

                    bool isTask             = IsTaskType(task.TfsType);
                    bool isEpicOrFeature    = IsEpicOrFeatureType(task.TfsType);
                    bool isStoryLike        = IsStoryType(task.TfsType) || isEpicOrFeature;

                    // Campos possivelmente sobrescritos por tipo via TypeFieldMappings
                    var typeHoursRef    = ResolveForType(task.TfsType, c => c.EffortField,       hoursRef);
                    var typeStartRef    = ResolveForType(task.TfsType, c => c.StartField,        startRef);
                    var typeFinishRef   = ResolveForType(task.TfsType, c => c.FinishField,       finishRef);
                    var typePercAloc    = ResolveForType(task.TfsType, c => c.PercAlocField,     percAlocRef);
                    var typePercConc    = ResolveForType(task.TfsType, c => c.PercConclusaoField,percConclusaoRef);

                    if (!string.Equals((task.Name ?? string.Empty).Trim(), (wi.Title ?? string.Empty).Trim(), StringComparison.Ordinal))
                    {
                        ops.Add(PatchAdd("/fields/System.Title", task.Name ?? string.Empty));
                        changes.Add("título");
                    }

                    if (task.Description != null || !string.IsNullOrWhiteSpace(task.Justificativa))
                    {
                        var desiredDesc = MergeJustificativa(task.Description, task.Justificativa);
                        var currentDesc = wi.Description ?? string.Empty;
                        // A descrição no DevOps é HTML (pode ter formatação, tabelas e imagens),
                        // mas em grades/planilhas ela circula como texto puro. Se o texto desejado
                        // for só a projeção em texto do HTML atual, NÃO regrava: seria trocar o
                        // conteúdo rico por texto simples sem o usuário ter mudado nada.
                        bool sameAsPlainText =
                            !string.IsNullOrWhiteSpace(currentDesc) &&
                            string.Equals(ToPlainText(desiredDesc), ToPlainText(currentDesc), StringComparison.Ordinal);

                        // TEXTO PURO NAO APAGA IMAGEM: grade e planilha so conhecem texto, e
                        // regravar trocaria a imagem/tabela do DevOps por letras. Em vez de perder
                        // o que o usuario escreveu, o texto vira TRAMITE (comentario, que e sempre
                        // acrescentado) e a descricao com imagem fica como esta.
                        bool plainOverRich = HasRichDescriptionContent(currentDesc)
                                             && !HasRichDescriptionContent(desiredDesc);

                        if (!string.Equals(desiredDesc.Trim(), currentDesc.Trim(), StringComparison.Ordinal)
                            && !sameAsPlainText && plainOverRich)
                        {
                            var asTramite = "<div><i>Descrição alterada no NXProject (a descrição no DevOps "
                                + "tem imagem e foi preservada):</i></div>" + PlainTextToSimpleHtml(desiredDesc);
                            var postedAsComment = false;
                            if (task.TfsId is > 0)
                            {
                                try { postedAsComment = await AddWorkItemCommentIfChangedAsync(options, task.TfsId.Value, asTramite); }
                                catch { postedAsComment = false; }
                            }
                            report.LogWarning($"{TaskSyncLabel(task)} ({task.Name}): descrição preservada no DevOps porque tem imagem; "
                                + (postedAsComment
                                    ? "o texto alterado foi registrado como trâmite."
                                    : "o texto alterado NÃO pôde ser registrado como trâmite — altere pelo editor de descrição do NX."));
                        }
                        else if (!string.Equals(desiredDesc.Trim(), currentDesc.Trim(), StringComparison.Ordinal)
                                 && !sameAsPlainText)
                        {
                            ops.Add(PatchAdd("/fields/System.Description", desiredDesc));
                            changes.Add("descrição");
                        }
                    }

                    // % conclusão (Perc_Conclusao) — a Task também tem o campo no DevOps.
                    if (typePercConc != null)
                    {
                        var percConc = (int)Math.Round(Math.Clamp(task.PercentComplete, 0, 100));
                        var currentConc = ReadDouble(wi, typePercConc);
                        if (currentConc == null || Math.Abs(currentConc.Value - percConc) > 0.5)
                        {
                            ops.Add(PatchAdd($"/fields/{typePercConc}", percConc));
                            var oldC = currentConc.HasValue ? $"{currentConc.Value:0}%→" : "";
                            changes.Add($"% conclusão: {oldC}{percConc}%");
                        }
                    }

                    // Aprovação da Task: sincronizar oficializa. Se o campo está vazio ou
                    // "não aprovado", grava aprovado; já aprovado não gera operação.
                    if (isTask && approvedRef != null)
                    {
                        var currentApproved = IsApprovedValue(ReadFieldText(wi, approvedRef));
                        // Com valor definido no cronograma (grade do Tech Lead / Task Plan),
                        // manda o que está aqui — e só quando mudou. Sem valor, sincronizar
                        // apenas OFICIALIZA a aprovação.
                        var desiredApproved = task.Approved ?? true;
                        if (desiredApproved != currentApproved)
                        {
                            ops.Add(PatchAdd($"/fields/{approvedRef}",
                                ApprovedWriteValue(orgBase, wi, approvedRef, desiredApproved)));
                            changes.Add(desiredApproved ? "aprovação" : "aprovação removida");
                        }
                    }

                    // Tipo do EPIC: grava só se mudou (compara com o que está no DevOps).
                    if (syncEpicTypeRef != null && IsEpicType(task.TfsType)
                        && !string.IsNullOrWhiteSpace(task.EpicType))
                    {
                        var desiredEpicType = NormalizeEpicType(task.EpicType);
                        var currentEpicType = NormalizeEpicType(ReadFieldText(wi, syncEpicTypeRef));
                        if (desiredEpicType != null && !string.Equals(desiredEpicType, currentEpicType, StringComparison.OrdinalIgnoreCase))
                        {
                            ops.Add(PatchAdd($"/fields/{syncEpicTypeRef}", desiredEpicType));
                            changes.Add($"tipo do EPIC: {currentEpicType ?? "(vazio)"}→{desiredEpicType}");
                        }
                    }

                    // ── Campos exclusivos de Story / Feature / Epic (não Task) ──────────
                    if (!isTask)
                    {
                        // Critérios de Aceitação — só a Story tem o campo. Grava apenas quando o
                        // texto difere do TFS (comparação em texto puro, para não reescrever por HTML).
                        if (IsStoryType(task.TfsType) && !string.IsNullOrWhiteSpace(task.AcceptanceCriteria))
                        {
                            var currentAc = ReadFieldText(wi, AcceptanceCriteriaRef);
                            if (!string.Equals(ToPlainText(task.AcceptanceCriteria), ToPlainText(currentAc), StringComparison.Ordinal))
                            {
                                ops.Add(PatchAdd($"/fields/{AcceptanceCriteriaRef}", task.AcceptanceCriteria));
                                changes.Add("critérios de aceitação");
                            }
                        }

                        // Tags (ex.: "Block") — sincroniza se o conjunto mudou.
                        if (!TagsEqual(task.Tags, wi.Tags))
                        {
                            ops.Add(PatchAdd("/fields/System.Tags", NormalizeTagsForWrite(task.Tags)));
                            changes.Add("tags");
                        }

                        // Ordem (StackRank/BacklogPriority): grava SO quando a posicao mudou no
                        // cronograma. Se mudou apenas no servidor, quem arrastou la tem razao —
                        // e o relatorio diz que o cronograma vai se ajustar no proximo import.
                        if (task.TfsStackRank.HasValue)
                        {
                            var currentRank = GetBacklogRank(wi.Fields);
                            var importedRank = rankImportado.TryGetValue(task.TfsId!.Value, out var ri) ? ri : null;
                            var mudouNoCronograma = importedRank == null
                                || Math.Abs(task.TfsStackRank.Value - importedRank.Value) > 0.0001;
                            var mudouNoServidor = currentRank.HasValue && importedRank.HasValue
                                && Math.Abs(currentRank.Value - importedRank.Value) > 0.0001;

                            if (mudouNoCronograma)
                            {
                                // O rank sai dos vizinhos COMO ESTAO NO SERVIDOR agora, e nao dos
                                // que vieram no import: entre ler e gravar alguem pode ter mexido
                                // no backlog, e um numero calculado sobre valores velhos cairia no
                                // lugar errado. E a mesma ideia do DevOps — encaixar ENTRE os dois
                                // vizinhos —, so que com os valores de agora.
                                var rankParaGravar = RankEntreVizinhosAtuais(task, current, project.Tasks) ?? task.TfsStackRank.Value;
                                task.TfsStackRank = rankParaGravar;

                                // Agile/CMMI ordenam por StackRank; Scrum, por BacklogPriority —
                                // grava nos campos que o work item tem, senao a ordem nao muda no board.
                                foreach (var campo in BacklogRankFieldsToWrite(wi.Fields, project.DevOpsProcess))
                                    ops.Add(PatchAdd($"/fields/{campo}", rankParaGravar));
                                changes.Add("ordem");
                            }
                            else if (mudouNoServidor)
                            {
                                report.LogWarning($"Ordem do backlog: \"{task.Name}\" foi reordenado no DevOps depois do "
                                    + "import. A posicao de la foi mantida — reimporte para o cronograma acompanhar.");
                            }
                        }

                        // HH Estimado (Esforço Estimado / Effort).
                        var desiredHours = GetSyncHours(task);
                        if (typeHoursRef != null && desiredHours.HasValue && typeHoursRef != originalHoursRef)
                        {
                            var currentHours = ReadDouble(wi, typeHoursRef);
                            if (currentHours == null || Math.Abs(currentHours.Value - desiredHours.Value) > 0.0001)
                            {
                                ops.Add(PatchAdd($"/fields/{typeHoursRef}", desiredHours.Value));
                                var oldH = currentHours.HasValue ? $"{currentHours.Value:0.##}→" : "";
                                changes.Add($"HH: {oldH}{desiredHours.Value:0.##}h");
                            }
                        }

                        // HH Original — só envia se o valor realmente diferir do TFS.
                        if (originalHoursRef != null && task.OriginalEstimatedHours is > 0)
                        {
                            var currentOrigH = ReadDouble(wi, originalHoursRef);
                            bool differs = currentOrigH == null
                                || Math.Abs(currentOrigH.Value - task.OriginalEstimatedHours.Value) > 0.0001;
                            if (differs)
                            {
                                ops.Add(PatchAdd($"/fields/{originalHoursRef}", task.OriginalEstimatedHours.Value));
                                var oldH = currentOrigH.HasValue ? $"{currentOrigH.Value:0.##}→" : "";
                                changes.Add($"HH Original: {oldH}{task.OriginalEstimatedHours.Value:0.##}h");
                            }
                        }

                        var desiredAssignee = GetDesiredAssigneeEmail(task);
                        if (!string.IsNullOrWhiteSpace(desiredAssignee) && !AssigneeEquals(wi, desiredAssignee))
                        {
                            ops.Add(PatchAdd("/fields/System.AssignedTo", desiredAssignee));
                            changes.Add($"responsável: {desiredAssignee}");
                        }

                        if (typePercAloc != null)
                        {
                            // % de alocação é decimal (2 casas) no NXProject/XML/TFS.
                            var primaryAloc = task.Resources.Count > 0 ? Math.Round(task.Resources[0].AllocationPercent, 2) : 100.0;
                            var currentAloc = ReadDouble(wi, typePercAloc);
                            if (currentAloc == null || Math.Abs(currentAloc.Value - primaryAloc) > 0.005)
                            {
                                ops.Add(PatchAdd($"/fields/{typePercAloc}", primaryAloc));
                                var oldA = currentAloc.HasValue ? $"{currentAloc.Value:0.##}%→" : "";
                                changes.Add($"% aloc.: {oldA}{primaryAloc:0.##}%");
                            }
                        }

                        // Work item PROJECT (a raiz): a data que vai para o servidor e a do
                        // PROJETO, nao a da linha — a linha e um RESUMO e carrega a menor data
                        // dos filhos, que e justamente o que a data negociada veio substituir.
                        var ehRaiz = task.TfsId == options.RootWorkItemId;
                        if (ehRaiz && project.StartDateFixed && typeStartRef != null)
                        {
                            var atualRaiz = ReadDate(wi, typeStartRef);
                            if (atualRaiz == null || atualRaiz.Value.Date != project.StartDate.Date)
                            {
                                ops.Add(PatchAdd($"/fields/{typeStartRef}",
                                                 FormatDateForTfs(project.StartDate.Date)));
                                changes.Add($"início do projeto: {project.StartDate:dd/MM} (fixado)");
                            }
                        }
                        else if (typeStartRef != null && task.Start > DateTime.MinValue.AddYears(1))
                        {
                            var currentStart = ReadDate(wi, typeStartRef);
                            var effectiveStateForStart = string.IsNullOrWhiteSpace(task.TfsState) ? wi.State : task.TfsState;
                            bool isClosed = IsClosedState(effectiveStateForStart) || task.PercentComplete >= 100;
                            var sprintObj = string.IsNullOrWhiteSpace(task.TfsIterationPath)
                                ? null
                                : project.Sprints.FirstOrDefault(s =>
                                    string.Equals(s.Path, task.TfsIterationPath, StringComparison.OrdinalIgnoreCase));
                            bool startDiffersFromSprint = sprintObj == null || task.Start.Date != sprintObj.Start.Date;
                            if (isClosed || task.StartFixed || startDiffersFromSprint)
                            {
                                if (currentStart == null || currentStart.Value.Date != task.Start.Date)
                                {
                                    ops.Add(PatchAdd($"/fields/{typeStartRef}", FormatDateForTfs(task.Start)));
                                    changes.Add(task.StartFixed
                                        ? $"início: {task.Start:dd/MM} (fixado)"
                                        : $"início: {task.Start:dd/MM}");
                                }
                            }
                        }

                        // Data Fim: o modelo guarda Finish como limite exclusivo; o TFS deve receber a data exibida.
                        var tfsFinish = GetTfsFinishDate(task);
                        if (typeFinishRef != null && tfsFinish.HasValue)
                        {
                            var currentFinish = ReadDate(wi, typeFinishRef);
                            if (currentFinish == null || currentFinish.Value.Date != tfsFinish.Value.Date)
                            {
                                ops.Add(PatchAdd($"/fields/{typeFinishRef}", FormatDateForTfs(tfsFinish.Value)));
                                changes.Add($"fim: {tfsFinish.Value:dd/MM}");
                            }
                        }

                        // Tag de data fixada.
                        {
                            var fixedTag      = string.IsNullOrWhiteSpace(options.FixedStartTagName) ? "DT-INI-NEG" : options.FixedStartTagName.Trim();
                            var fixedTagAliases = GetFixedStartTagAliases(fixedTag);
                            var currentTags   = wi.Tags ?? string.Empty;
                            bool hasFixedTagNow = fixedTagAliases.Any(tag => HasTag(currentTags, tag));
                            // Na raiz quem decide a tag e o PROJETO: a linha e resumo e nunca
                            // tem StartFixed proprio.
                            var querTag = ehRaiz ? project.StartDateFixed : task.StartFixed;
                            if (querTag && !hasFixedTagNow)
                            {
                                var newTags = (currentTags.Trim().TrimEnd(';') + "; " + fixedTag).Trim().TrimStart(';').Trim();
                                ops.Add(PatchAdd("/fields/System.Tags", newTags));
                                changes.Add($"tag: +{fixedTag}");
                            }
                            else if (!querTag && hasFixedTagNow)
                            {
                                var parts = currentTags
                                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .Where(t => !fixedTagAliases.Any(tag => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)));
                                ops.Add(PatchAdd("/fields/System.Tags", string.Join("; ", parts)));
                                changes.Add($"tag: -{string.Join("/", fixedTagAliases)}");
                                // Não fazemos PatchRemove do campo de data aqui: ao deixar de ser
                                // fixada, a data calculada prevalece e já é gravada pelo bloco
                                // acima (typeStartRef), evitando duas atualizações do mesmo campo
                                // no mesmo patch (erro VS403691 do DevOps).
                            }
                        }

                        // Sprint (System.IterationPath).
                        if (!string.IsNullOrWhiteSpace(task.TfsIterationPath) &&
                            !string.Equals(task.TfsIterationPath.Trim(), (wi.IterationPath ?? string.Empty).Trim(),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            ops.Add(PatchAdd("/fields/System.IterationPath", task.TfsIterationPath.Trim()));
                            var sprintName = task.TfsIterationPath.Trim().Split('\\').LastOrDefault() ?? task.TfsIterationPath.Trim();
                            changes.Add($"sprint: {sprintName}");
                        }
                    } // end !isTask

                    if (isTask)
                    {
                        var currentTags = wi.Tags ?? string.Empty;
                        var desiredTags = currentTags;
                        var tagChanges = new List<string>();

                        var fixedTag = string.IsNullOrWhiteSpace(options.FixedStartTagName) ? "DT-INI-NEG" : options.FixedStartTagName.Trim();
                        var fixedTagAliases = GetFixedStartTagAliases(fixedTag);
                        var hasFixedTagNow = fixedTagAliases.Any(tag => HasTag(currentTags, tag));

                        if (task.StartFixed && !hasFixedTagNow)
                        {
                            desiredTags = AddTag(desiredTags, fixedTag);
                            tagChanges.Add($"tag: +{fixedTag}");
                        }
                        else if (!task.StartFixed && hasFixedTagNow)
                        {
                            desiredTags = string.Join("; ",
                                SplitTags(desiredTags)
                                    .Where(t => !fixedTagAliases.Any(tag =>
                                        string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))));
                            tagChanges.Add($"tag: -{string.Join("/", fixedTagAliases)}");
                        }

                        if (IsDevOpsMilestoneType(task.TfsType) && !HasTag(desiredTags, "MARCO-PROJECT"))
                        {
                            desiredTags = AddTag(desiredTags, "MARCO-PROJECT");
                            tagChanges.Add("tag: +MARCO-PROJECT");
                        }

                        if (!TagsEqual(desiredTags, currentTags))
                        {
                            ops.Add(PatchAdd("/fields/System.Tags", NormalizeTagsForWrite(desiredTags)));
                            changes.AddRange(tagChanges);
                        }
                    }

                    // ── Campos de horas para Story/Feature/Epic ────────────────────────────
                    if (!isTask)
                    {
                        // HH Restante.
                        if (remainingHoursRef != null && task.EstimatedHours is >= 0)
                        {
                            var remainingH  = task.EstimatedHours.Value;
                            var currentRemH = ReadDouble(wi, remainingHoursRef);
                            if (currentRemH == null || Math.Abs(currentRemH.Value - remainingH) > 0.0001)
                            {
                                ops.Add(PatchAdd($"/fields/{remainingHoursRef}", remainingH));
                                var oldRem = currentRemH.HasValue ? $"{currentRemH.Value:0.##}→" : "";
                                changes.Add($"HH Restante: {oldRem}{remainingH:0.##}h");
                            }
                        }

                        // HH Atual.
                        if (realizedHoursRef != null && task.CurrentHours.HasValue)
                        {
                            var currentH    = task.CurrentHours.Value;
                            var currentTfsH = ReadDouble(wi, realizedHoursRef);
                            if (currentTfsH == null || Math.Abs(currentTfsH.Value - currentH) > 0.0001)
                            {
                                ops.Add(PatchAdd($"/fields/{realizedHoursRef}", currentH));
                                var oldR = currentTfsH.HasValue ? $"{currentTfsH.Value:0.##}→" : "";
                                changes.Add($"HH Atual: {oldR}{currentH:0.##}h");
                            }
                        }
                    }

                    // ── Task: Original Estimate (Decimal) + Priority (Integer, default 5) ──
                    if (isTask)
                    {
                        // Os campos nativos da Task sao o PADRAO, nao uma certeza: eles vem de
                        // fabrica no Agile e no CMMI, mas a Task do Scrum traz Remaining Work. Por
                        // isso o nome sai da configuracao por tipo quando ela existe, e so entao
                        // cai no nativo.
                        var OriginalEstimateRef = ResolveForType(task.TfsType, c => c.OriginalHoursField,
                                                                 "Microsoft.VSTS.Scheduling.OriginalEstimate")!;
                        var CompletedWorkRef    = ResolveForType(task.TfsType, c => c.CurrentHoursField,
                                                                 "Microsoft.VSTS.Scheduling.CompletedWork")!;
                        var taskRemainingRef    = ResolveForType(task.TfsType, c => c.RemainingHoursField, null);

                        var taskHours = task.EstimatedHours ?? task.CurrentHours;
                        if (taskHours.HasValue)
                        {
                            var currentOrig = ReadDouble(wi, OriginalEstimateRef);
                            if (currentOrig == null || Math.Abs(currentOrig.Value - taskHours.Value) > 0.0001)
                            {
                                ops.Add(PatchAdd($"/fields/{OriginalEstimateRef}", taskHours.Value));
                                var oldH = currentOrig.HasValue ? $"{currentOrig.Value:0.##}→" : "";
                                changes.Add($"Original Estimate: {oldH}{taskHours.Value:0.##}h");
                            }
                        }

                        // Completed Work = HH Atual (CurrentHours).
                        if (task.CurrentHours.HasValue && task.CurrentHours.Value > 0)
                        {
                            var currentCompleted = ReadDouble(wi, CompletedWorkRef);
                            if (currentCompleted == null || Math.Abs(currentCompleted.Value - task.CurrentHours.Value) > 0.0001)
                            {
                                ops.Add(PatchAdd($"/fields/{CompletedWorkRef}", task.CurrentHours.Value));
                                var oldC = currentCompleted.HasValue ? $"{currentCompleted.Value:0.##}→" : "";
                                changes.Add($"Completed Work: {oldC}{task.CurrentHours.Value:0.##}h");
                            }
                        }

                        // HH Restante na Task: so quando a configuracao do tipo aponta um campo.
                        // Nao ha nativo assumido aqui — no Agile a Task nem costuma ter esse campo,
                        // e inventar um gravaria em cima de algo que nao e nosso.
                        if (taskRemainingRef != null && task.EstimatedHours is { } taskRem && taskRem >= 0)
                        {
                            var currentTaskRem = ReadDouble(wi, taskRemainingRef);
                            if (currentTaskRem == null || Math.Abs(currentTaskRem.Value - taskRem) > 0.0001)
                            {
                                ops.Add(PatchAdd($"/fields/{taskRemainingRef}", taskRem));
                                var oldTr = currentTaskRem.HasValue ? $"{currentTaskRem.Value:0.##}→" : "";
                                changes.Add($"HH Restante: {oldTr}{taskRem:0.##}h");
                            }
                        }

                        // Priority (Microsoft.VSTS.Common.Priority). Padrão DevOps: 1–4;
                        // faixa personalizada opcional na configuração TFS.
                        var currentPriority = ReadDouble(wi, "Microsoft.VSTS.Common.Priority");
                        int rawPriority = task.Priority is > 0 ? task.Priority.Value : 4;
                        int desiredPriority = ClampTaskPriority(options, rawPriority);
                        if (currentPriority == null || (int)currentPriority.Value != desiredPriority)
                        {
                            ops.Add(PatchAdd("/fields/Microsoft.VSTS.Common.Priority", desiredPriority));
                            changes.Add($"Priority: {desiredPriority}");
                        }
                        if (!task.Priority.HasValue && currentPriority.HasValue && currentPriority.Value > 0)
                            task.Priority = (int)currentPriority.Value;

                        // Data Inicio / Data Fim da previsao da Task no cronograma.
                        if (typeStartRef != null && task.Start > DateTime.MinValue.AddYears(1))
                        {
                            var currentStart = ReadDate(wi, typeStartRef);
                            if (currentStart == null || currentStart.Value.Date != task.Start.Date)
                            {
                                ops.Add(PatchAdd($"/fields/{typeStartRef}", FormatDateForTfs(task.Start)));
                                changes.Add($"início: {task.Start:dd/MM}");
                            }
                        }

                        var tfsTaskFinish = GetTfsFinishDate(task);
                        if (typeFinishRef != null && tfsTaskFinish.HasValue)
                        {
                            var currentFinish = ReadDate(wi, typeFinishRef);
                            if (currentFinish == null || currentFinish.Value.Date != tfsTaskFinish.Value.Date)
                            {
                                ops.Add(PatchAdd($"/fields/{typeFinishRef}", FormatDateForTfs(tfsTaskFinish.Value)));
                                changes.Add($"fim: {tfsTaskFinish.Value:dd/MM}");
                            }
                        }

                        // % alocação da Task: grava só quando a Task difere da Story pai.
                        if (typePercAloc != null &&
                            TryGetTaskAllocationDifferentFromStory(task, out var taskAllocation))
                        {
                            var desiredAloc = Math.Round(taskAllocation, 2);
                            var currentAloc = ReadDouble(wi, typePercAloc);
                            if (currentAloc == null || Math.Abs(currentAloc.Value - desiredAloc) > 0.005)
                            {
                                ops.Add(PatchAdd($"/fields/{typePercAloc}", desiredAloc));
                                var oldA = currentAloc.HasValue ? $"{currentAloc.Value:0.##}%→" : "";
                                changes.Add($"% aloc.: {oldA}{desiredAloc:0.##}%");
                            }
                        }

                        // Mesmo com Perc_Conclusao configurado, 100% no cronograma fecha a Task pelo estado.
                        if (task.PercentComplete >= 100)
                        {
                            var currentState = task.TfsState?.Trim();
                            if (!string.Equals(currentState, "Closed", StringComparison.OrdinalIgnoreCase))
                            {
                                task.TfsState = "Closed";
                                changes.Add("State: → Closed (100%)");
                            }
                        }
                    }

                    // Ajuste automático de estado baseado no % de conclusão (Story, Feature e Epic).
                    if (isStoryLike)
                    {
                        if (task.PercentComplete >= 100 &&
                            !string.Equals(task.TfsState?.Trim(), "Closed", StringComparison.OrdinalIgnoreCase))
                        {
                            task.TfsState = "Closed";
                        }
                        else if (task.PercentComplete < 100 &&
                                 string.Equals(task.TfsState?.Trim(), "Closed", StringComparison.OrdinalIgnoreCase))
                        {
                            task.TfsState = "Active";
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(task.TfsState) &&
                        !string.Equals(task.TfsState.Trim(), wi.State?.Trim() ?? string.Empty, StringComparison.Ordinal))
                    {
                        ops.Add(PatchAdd("/fields/System.State", task.TfsState.Trim()));
                        changes.Add($"estado: {task.TfsState.Trim()}");
                    }

                    // Campos Custom DevOps: sincroniza valores que mudaram no NXProject → DevOps
                    if (task.CustomDevopsFieldValues.Count > 0
                        && options.TypeFieldMappings.TryGetValue(task.TfsType ?? "", out var cfgCustom)
                        && cfgCustom.CustomDevopsFields.Count > 0)
                    {
                        foreach (var fd in cfgCustom.CustomDevopsFields)
                        {
                            if (!task.CustomDevopsFieldValues.TryGetValue(fd.Field, out var desiredVal)
                                || string.IsNullOrWhiteSpace(desiredVal)) continue;
                            var currentVal = ReadString(wi, fd.Field) ?? "";
                            if (!string.Equals(desiredVal, currentVal, StringComparison.Ordinal))
                            {
                                ops.Add(PatchAdd($"/fields/{fd.Field}", desiredVal));
                                changes.Add($"{fd.Field}: {desiredVal}");
                            }
                        }
                    }

                    // Parent: reparenta SÓ se o pai mudou em relação ao que está no DevOps.
                    var (currentParent, relIndex) = FindParentRelation(wi);
                    bool reparent = desiredParent > 0 && desiredParent != currentParent;

                    // TRAVA: Epic já criado no DevOps (TfsId>0) NÃO muda de pai (Work Item
                    // tipo Project) pelo NXProject — só direto no DevOps. Evita reparentar
                    // para outro root ao alternar cronogramas.
                    if (reparent && task.TfsId is > 0 &&
                        string.Equals(task.TfsType?.Trim(), "Epic", StringComparison.OrdinalIgnoreCase))
                    {
                        report.LogWarning($"Epic #{task.TfsId} ({task.Name}): a mudança de Work Item pai não é sincronizada pelo NXProject (Epic já criado). Faça a mudança de EPIC para outro Work Item Project no DevOps.");
                        reparent = false;
                    }

                    var relationRemovals = new List<int>();
                    if (reparent && relIndex >= 0)
                        relationRemovals.Add(relIndex);

                    if (options.SyncPredecessorLinks && ShouldSyncPredecessors(task))
                    {
                        TryGetDesiredPredecessorTfsIds(task, tasksById, out var desiredPredecessors, out var invalidPredecessors);

                        // Avisa sobre IDs não resolvíveis, mas ainda assim sincroniza
                        // os válidos e remove os que saíram do cronograma.
                        if (invalidPredecessors.Count > 0)
                            report.LogWarning(
                                $"#{task.TfsId} ({task.Name}): predecessora(s) não resolvida(s) no cronograma ({string.Join(", ", invalidPredecessors)}) — ignoradas na sincronização.");

                        var currentPredecessorRelations = FindPredecessorRelations(wi);
                        var currentPredecessors = currentPredecessorRelations
                            .Select(p => p.id)
                            .ToHashSet();

                        if (!currentPredecessors.SetEquals(desiredPredecessors))
                        {
                            // Remove links que existem no TFS mas não estão mais no cronograma.
                            foreach (var predecessor in currentPredecessorRelations)
                            {
                                if (!desiredPredecessors.Contains(predecessor.id))
                                    relationRemovals.Add(predecessor.index);
                            }
                            // Adiciona links que estão no cronograma mas não existem no TFS.
                            foreach (var predecessorId in desiredPredecessors)
                            {
                                if (!currentPredecessors.Contains(predecessorId))
                                {
                                    var predOp = AddPredecessorRelation(orgBase, predecessorId);
                                    ops.Add(predOp);
                                    predecessorAddOps.Add(predOp);
                                }
                            }
                            changes.Add("predecessoras");
                        }
                    }

                    foreach (var index in relationRemovals.Distinct().OrderByDescending(i => i))
                        ops.Add(new { op = "remove", path = $"/relations/{index}" });

                    if (reparent)
                    {
                        ops.Add(new
                        {
                            op = "add",
                            path = "/relations/-",
                            value = new
                            {
                                rel = "System.LinkTypes.Hierarchy-Reverse",
                                url = $"{orgBase}/_apis/wit/workItems/{desiredParent}"
                            }
                        });
                        changes.Add($"pai→#{desiredParent}");
                    }

                    if (versionAheadTfsVersion.HasValue)
                    {
                        var isStoryOrTaskConflictType = isTask || IsStoryType(task.TfsType);
                        if (ShouldRegisterSyncConflict(
                                tfsVersionAhead: true,
                                hasPendingWrites: ops.Count > 0,
                                isStoryOrTask: isStoryOrTaskConflictType,
                                isCurrentSyncUser: versionAheadByCurrentUser,
                                tfsState: wi.State))
                        {
                            task.HasSyncConflict = true;
                            report.Conflicts++;
                            var by = string.IsNullOrWhiteSpace(versionAheadSavedBy) ? "" : $" (por {versionAheadSavedBy})";
                            report.LogError($"⚠ CONFLITO {TaskSyncLabel(task)} ({task.Name}): versão TFS={versionAheadTfsVersion.Value} > local={task.SyncVersion!.Value}{by}. Alterações descartadas — reimporte para atualizar.");
                            report.ConflictItems.Add(new SyncConflictItem
                            {
                                Task         = task,
                                TfsVersion   = versionAheadTfsVersion.Value,
                                LocalVersion = task.SyncVersion.Value,
                                ChangedBy    = versionAheadSavedBy ?? "",
                                TfsTitle     = wi.Title ?? "",
                                TfsState     = wi.State ?? "",
                                TfsTags      = wi.Tags ?? "",
                                TfsHours     = ReadDouble(wi, typeHoursRef),
                                TfsStart     = ReadDate(wi, typeStartRef),
                                TfsFinish    = ReadDate(wi, typeFinishRef),
                            });
                            report.Skipped++;
                            continue;
                        }

                        if (ops.Count == 0)
                        {
                            task.SyncVersion = versionAheadTfsVersion.Value;
                            task.HasSyncConflict = false;
                        }
                        else if (versionAheadByCurrentUser && !IsClosedState(wi.State))
                        {
                            var previousLocalVersion = task.SyncVersion!.Value;
                            task.SyncVersion = versionAheadTfsVersion.Value;
                            task.HasSyncConflict = false;
                            report.LogWarning($"{TaskSyncLabel(task)} ({task.Name}): versão TFS={versionAheadTfsVersion.Value} > local={previousLocalVersion}, mas a última gravação foi do usuário atual ({versionAheadSavedBy}); sincronização liberada.");
                        }
                    }

                    // Sem mudanças reais → pula sem incrementar versão.
                    if (ops.Count == 0)
                    {
                        task.HasBrokenPredecessorLink = false;
                        report.Skipped++;
                        continue;
                    }

                    // Há mudanças reais → incrementa versão de concorrência.
                    if (syncVersionRef != null)
                    {
                        var tfsVersion = (int)(ReadDouble(wi, syncVersionRef) ?? 0);
                        var newVersion = tfsVersion >= int.MaxValue ? 1 : tfsVersion + 1;
                        ops.Add(PatchAdd($"/fields/{syncVersionRef}", newVersion));
                        task.SyncVersion = newVersion;
                        task.HasSyncConflict = false;
                        changes.Add($"syncVer:{newVersion}");
                    }
                    if (syncNameRef != null)
                        ops.Add(PatchAdd($"/fields/{syncNameRef}", Environment.UserName));

                    // bypassRules=true garante que campos customizados (Perc_Aloc, Sync_version,
                    // Sync_Name identity) e itens fechados sejam gravados sem bloqueio de regras.
                    await PatchWorkItemAsync(orgBase, auth, task.TfsId.Value, ops, cancellationToken, bypassRules: true);
                    task.HasBrokenPredecessorLink = false;
                    report.Updated++;
                    report.LogSuccess($"{TaskSyncLabel(task)} ({task.Name ?? "(sem nome)"}): [{string.Join(", ", changes)}]");
                    if (reparent)
                    {
                        report.Reparented++;
                        task.TfsParentId = desiredParent;
                    }
                }
                catch (Exception ex)
                {
                    // 404 de acesso a link (work item predecessora excluído ou sem permissão):
                    // retry sem as ops de predecessora e marca a task no cronograma.
                    var msg = ex.Message;
                    var linkMatch = System.Text.RegularExpressions.Regex.Match(
                        msg, @"Work item (\d+) does not exist", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (linkMatch.Success && msg.Contains("404") && msg.Contains("WorkItemLink")
                        && predecessorAddOps.Count > 0 && task.TfsId.HasValue)
                    {
                        var missingId   = int.Parse(linkMatch.Groups[1].Value);
                        var missingName = tasks.FirstOrDefault(t => t.TfsId == missingId)?.Name ?? $"#{missingId}";
                        report.LogWarning(
                            $"{TaskSyncLabel(task)} ({task.Name}): predecessora \"{missingName}\" (#{missingId}) não existe mais no DevOps — link marcado no cronograma.");

                        // Retry sem ops de predecessora (demais campos ainda precisam ser sincronizados).
                        var opsWithoutPredecessors = ops.Except(predecessorAddOps).ToList();
                        try
                        {
                            if (opsWithoutPredecessors.Count > 0)
                            {
                                await PatchWorkItemAsync(orgBase, auth, task.TfsId.Value, opsWithoutPredecessors, cancellationToken, bypassRules: true);
                                report.Updated++;
                                report.LogSuccess($"{TaskSyncLabel(task)} ({task.Name}): sincronizado sem predecessora quebrada.");
                            }
                        }
                        catch (Exception retryEx)
                        {
                            report.LogError($"{TaskSyncLabel(task)} ({task.Name}): erro no retry — {retryEx.Message}");
                        }

                        task.HasBrokenPredecessorLink = true;
                    }
                    else
                    {
                        report.LogError($"{TaskSyncLabel(task)} ({task.Name}): erro — {msg}");
                    }
                }
            }

            progress?.Report(new SyncProgress("Finalizando...", syncTotal, syncTotal, ""));
            // Aviso final: Features/Stories que ficaram sem sprint associada.
            foreach (var task in tasks)
                if (IsFeatureOrStory(task) && string.IsNullOrWhiteSpace(task.TfsIterationPath))
                    report.WithoutSprint.Add(task.Name);

            // Atualiza o resumo de alocação (dono + horas das Tasks) por Story para a decomposição
            // do HH na alocação. Best-effort: não falha o Sync se o DevOps não responder.
            try { await UpdateTaskAllocationSummariesAsync(project, options, null, cancellationToken); }
            catch { /* resumo é auxiliar; não invalida o Sync já concluído */ }

            return report;
        }

        private static bool IsFeatureOrStory(ProjectTask task) =>
            string.Equals(task.TfsType, "Feature", StringComparison.OrdinalIgnoreCase) ||
            IsStoryType(task.TfsType);

        /// <summary>
        /// Recalcula o StackRank desejado para refletir a ordem do NXProject, por
        /// grupo de irmãos: itens já em ordem crescente mantêm o rank (idempotente);
        /// itens movidos ou novos (id=0) recebem um rank encaixado entre o irmão
        /// anterior e o próximo (ou anterior + passo). Só itens com vínculo DevOps
        /// participam. Muta task.TfsStackRank (que vira o valor a sincronizar).
        /// </summary>
        /// <summary>
        /// Reordenação que o Sync VAI gravar no DevOps: item cujo rank muda de valor, ou
        /// seja, cuja posição no backlog do TFS será reescrita pela ordem do cronograma.
        /// </summary>
        public sealed record StackRankChange(string Name, double? FromRank, double ToRank, string Parent);

        /// <summary>
        /// Rank que coloca a atividade entre os IRMAOS QUE ELA TEM NO CRONOGRAMA, usando o rank
        /// que esses irmaos tem NO SERVIDOR neste momento.
        ///
        /// E a tradução do "ponto" do DevOps para o NXProject: o numero em si nao significa nada,
        /// o que vale e cair entre o anterior e o proximo. Pegar os vizinhos vivos — em vez dos
        /// que vieram no import — e o que faz a posicao valer mesmo quando o backlog andou
        /// enquanto o cronograma estava aberto.
        ///
        /// Devolve null quando nao da para situar (sem irmaos com rank no servidor); nesse caso
        /// quem chama mantem o rank que o cronograma ja tinha.
        /// </summary>
        private static double? RankEntreVizinhosAtuais(ProjectTask task, Dictionary<int, WorkItem> noServidor,
                                                       System.Collections.ObjectModel.ObservableCollection<ProjectTask> raiz)
        {
            // Item de topo nao tem Parent: os irmaos dele sao as atividades da raiz — e e
            // justamente nesse nivel que ficam os EPICs do caso real.
            var irmaos = task.Parent?.Children ?? raiz;
            if (irmaos == null) return null;

            var indice = irmaos.IndexOf(task);
            if (indice < 0) return null;

            double? RankDe(ProjectTask t) =>
                t.TfsId is > 0 && noServidor.TryGetValue(t.TfsId.Value, out var wi)
                    ? GetBacklogRank(wi.Fields) : null;

            double? anterior = null;
            for (var i = indice - 1; i >= 0; i--)
                if (RankDe(irmaos[i]) is { } r) { anterior = r; break; }

            double? proximo = null;
            for (var i = indice + 1; i < irmaos.Count; i++)
                if (RankDe(irmaos[i]) is { } r && (!anterior.HasValue || r > anterior.Value))
                { proximo = r; break; }

            if (!anterior.HasValue && !proximo.HasValue) return null;
            return BacklogOrderService.NextRank(anterior, proximo);
        }

        private static void ApplyDesiredStackRanks(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> siblings,
            List<StackRankChange>? changes = null,
            string parentName = "raiz")
        {
            double? prev = null;
            for (int i = 0; i < siblings.Count; i++)
            {
                var child = siblings[i];
                if (child.TfsId.HasValue)
                {
                    var rankBefore = child.TfsId.Value > 0 ? child.TfsStackRank : null;
                    double? cur = child.TfsId.Value > 0 ? child.TfsStackRank : null;
                    double desired;
                    if (cur.HasValue && (!prev.HasValue || cur.Value > prev.Value))
                    {
                        desired = cur.Value; // já em ordem -> mantém
                    }
                    else
                    {
                        // Próximo irmão com rank maior que o anterior (limite superior).
                        double? next = null;
                        for (int j = i + 1; j < siblings.Count; j++)
                        {
                            var s = siblings[j];
                            if (s.TfsId is > 0 && s.TfsStackRank.HasValue &&
                                (!prev.HasValue || s.TfsStackRank.Value > prev.Value))
                            { next = s.TfsStackRank.Value; break; }
                        }

                        // Encaixa entre os vizinhos: meio quando há os dois, senão encadeia.
                        // A regra mora no BacklogOrderService porque é a MESMA ideia que o
                        // GitProject aplica movendo item na view — só muda a aritmética.
                        desired = BacklogOrderService.NextRank(prev, next);
                    }

                    child.TfsStackRank = desired;
                    prev = desired;

                    // Rank mudou = a posição desse item NO BACKLOG DO TFS será reescrita
                    // pela ordem do cronograma. O usuário precisa saber ANTES de exportar:
                    // se a ordem no NX veio errada (ex.: item importado sem rank), o Sync
                    // propaga o erro para o DevOps.
                    if (changes != null && child.TfsId.Value > 0
                        && (rankBefore == null || Math.Abs(rankBefore.Value - desired) > 0.0001))
                        changes.Add(new StackRankChange(child.Name ?? "", rankBefore, desired, parentName));
                }

                ApplyDesiredStackRanks(child.Children, changes, child.Name ?? parentName);
            }
        }

        // Inclui tarefas vinculadas (TfsId definido, inclusive 0 = criar) e tarefas sem
        // vínculo ainda (TfsId null) cujo pai já tem TfsId — serão criadas automaticamente.
        /// <summary>
        /// Resolve o pai DevOps de uma task subindo a árvore até encontrar um ancestral com TfsId > 0.
        /// Se nenhum ancestral tiver TfsId, usa rootWorkItemId como pai.
        /// </summary>
        private static string TaskSyncLabel(ProjectTask task)
        {
            var type = task.TfsType?.Trim() switch
            {
                "Epic"                              => "Epic",
                "Feature"                           => "Feature",
                "User Story" or "Story"             => "Story",
                "Task"                              => "Task",
                { } t when !string.IsNullOrEmpty(t) => t,
                _                                   => "Item"
            };
            var id = task.TfsId is > 0 ? $"{task.TfsId}:T" : $"{task.Id}:I";
            return $"{type} - {id}";
        }

        /// <summary>
        /// Task comum só pode ficar sob uma STORY no DevOps. Marco-DevOps é exceção:
        /// ele é criado como Task com tag MARCO-PROJECT e pode ficar sob Epic/Feature/Story
        /// ou outro tipo vinculado usado como contêiner do marco.
        /// Retorna o tipo do pai inválido quando o ancestral vinculado mais próximo NÃO é
        /// Story; null se ok.
        /// </summary>
        public static string? TaskParentViolation(ProjectTask task)
        {
            if (!IsTaskType(task.TfsType)) return null;
            if (IsDevOpsMilestoneType(task.TfsType)) return null;
            for (var p = task.Parent; p != null; p = p.Parent)
                if (p.TfsId is > 0)
                    return IsStoryType(p.TfsType) ? null : (p.TfsType ?? "?");
            return null;   // sem ancestral vinculado: o fluxo de "pai sem vínculo" já trata
        }

        private static int ResolveDesiredParent(ProjectTask task, int rootWorkItemId)
        {
            // Sem pai no cronograma, só Epic pode nascer direto sob o Work Item Project.
            // Feature/Story/Task órfãs não podem cair no raiz: isso esconderia perda de
            // hierarquia local e criaria o item no lugar errado no DevOps.
            if (task.Parent == null)
                return string.Equals(task.TfsType?.Trim(), "Epic", StringComparison.OrdinalIgnoreCase)
                    ? rootWorkItemId
                    : 0;

            var p = task.Parent;
            while (p != null)
            {
                if (p.TfsId is > 0)
                {
                    // Marco-DevOps pode ficar sob Epic/Feature/Story ou outro item vinculado,
                    // mas nunca direto sob o Work Item Project raiz.
                    if (IsDevOpsMilestoneType(task.TfsType) && p.TfsId.Value == rootWorkItemId)
                        return 0;
                    return p.TfsId.Value;
                }
                // Pai com TfsId=0 pode ter acabado de ser criado neste loop — valor já atualizado.
                // Pai "No DevOps" (TfsId negativo) é transparente: sobe para o avô.
                p = p.Parent;
            }

            // Tem pai no cronograma, mas NENHUM ancestral com vínculo DevOps: NÃO cai no
            // Work Item Project (senão a Task nasce fora da Story, no root). Retorna 0 →
            // o chamador avisa "crie/vincule o pai primeiro" e pula o item nesta sincronização.
            return 0;
        }

        private static void CollectLinkedTasks(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> tasks,
            List<ProjectTask> acc,
            bool parentIsLinked = false)
        {
            foreach (var t in tasks)
            {
                // Inclui se: tem TfsId (mesmo = 0 = "a criar"), ou se o pai tem vínculo,
                // ou se algum descendente tem TfsId (para garantir que o pai seja criado primeiro).
                bool isNoDevOps = IsNoDevOpsType(t.TfsType)
                                  || t.TfsId < 0;
                bool hasLinkedDescendant = !isNoDevOps && HasLinkedDescendant(t.Children);
                var include = (!isNoDevOps && (t.TfsId.HasValue || t.IsPendingTfsCreate)) || parentIsLinked || hasLinkedDescendant;
                if (include)
                    acc.Add(t);
                CollectLinkedTasks(t.Children, acc, include || (t.TfsId is > 0));
            }
        }

        private static bool HasLinkedDescendant(System.Collections.ObjectModel.ObservableCollection<ProjectTask> tasks)
        {
            foreach (var t in tasks)
            {
                if ((t.TfsId.HasValue || t.IsPendingTfsCreate) && !IsNoDevOpsType(t.TfsType))
                    return true;
                if (HasLinkedDescendant(t.Children)) return true;
            }
            return false;
        }

        private static List<int> ApplyTfsPredecessors(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> tasks,
            List<(int predecessor, int successor)> depLinks)
        {
            var externalIds = new List<int>();
            if (depLinks.Count == 0)
                return externalIds;

            var flatTasks = new List<ProjectTask>();
            CollectAllTasks(tasks, flatTasks);

            // Índice TfsId → tarefa interna.
            var taskByTfsId = flatTasks
                .Where(t => t.TfsId.HasValue && t.TfsId.Value > 0)
                .GroupBy(t => t.TfsId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            // Conjunto de todos os TfsIds do projeto para detectar externos.
            var projectTfsIds = new HashSet<int>(taskByTfsId.Keys);

            // Agrupa links por successor.
            var linksBySuccessor = depLinks
                .GroupBy(l => l.successor)
                .ToDictionary(g => g.Key, g => g.Select(l => l.predecessor).Distinct().ToList());

            foreach (var task in flatTasks)
            {
                if (!task.TfsId.HasValue || task.TfsId.Value <= 0)
                    continue;
                if (!linksBySuccessor.TryGetValue(task.TfsId.Value, out var predecessorTfsIds))
                    continue;

                task.PredecessorIds.Clear();
                foreach (var predTfsId in predecessorTfsIds)
                {
                    if (taskByTfsId.TryGetValue(predTfsId, out var predecessor))
                    {
                        // Predecessora está no projeto: armazena Id interno (estável).
                        task.PredecessorIds.Add(predecessor.Id);
                    }
                    else
                    {
                        // Predecessora externa ao projeto: armazena o TfsId diretamente.
                        task.PredecessorIds.Add(predTfsId);
                        if (!externalIds.Contains(predTfsId))
                            externalIds.Add(predTfsId);
                    }
                }
            }
            return externalIds;
        }

        private static void CollectAllTasks(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> tasks, List<ProjectTask> acc)
        {
            foreach (var task in tasks)
            {
                acc.Add(task);
                CollectAllTasks(task.Children, acc);
            }
        }

        private static async Task<Dictionary<int, WorkItem>> FetchWorkItemsByIdsAsync(
            string orgBase, string teamProject,
            AuthenticationHeaderValue authHeader,
            IEnumerable<int> ids,
            CancellationToken ct)
        {
            var result = new Dictionary<int, WorkItem>();
            var idList = ids.Distinct().ToList();
            if (idList.Count == 0) return result;

            // API suporta até 200 IDs por chamada.
            const int batchSize = 200;
            for (int i = 0; i < idList.Count; i += batchSize)
            {
                var batch = idList.Skip(i).Take(batchSize);
                var idsParam = string.Join(",", batch);
                var url = $"{orgBase}/{Uri.EscapeDataString(teamProject)}/_apis/wit/workitems?ids={idsParam}&$expand=none&{ApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = authHeader;
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                try
                {
                    using var doc = await SendAsync(req, ct);
                    if (doc.RootElement.TryGetProperty("value", out var arr))
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            if (!el.TryGetProperty("fields", out var fields)) continue;
                            var wi = new WorkItem
                            {
                                Id = el.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0,
                                Fields = fields
                            };
                            if (fields.TryGetProperty("System.Title", out var t)) wi.Title = t.GetString() ?? "";
                            if (fields.TryGetProperty("System.WorkItemType", out var wt)) wi.WorkItemType = wt.GetString() ?? "";
                            if (fields.TryGetProperty("System.State", out var st)) wi.State = st.GetString() ?? "";
                            if (fields.TryGetProperty("System.Tags", out var tg)) wi.Tags = tg.GetString() ?? "";
                            if (wi.Id == 0) continue;
                            result[wi.Id] = wi;
                        }
                    }
                }
                catch { /* ignora erros de itens inacessíveis */ }
            }
            return result;
        }

        /// <summary>
        /// Reposiciona cada marco (Marco-DevOps) pela predecessora que faz sentido na hierarquia:
        /// irmã no mesmo pai, ou o próprio pai. Predecessoras externas não movem o marco na árvore.
        /// </summary>
        private static void RepositionMarcosAfterPredecessors(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> roots)
        {
            var allTasks = new List<ProjectTask>();
            CollectAllTasks(roots, allTasks);
            var byId = allTasks.ToDictionary(t => t.Id);
            var byTfsId = allTasks
                .Where(t => t.TfsId is > 0)
                .GroupBy(t => t.TfsId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var marco in allTasks.Where(t => t.IsMilestone))
            {
                if (marco.Parent == null || marco.PredecessorIds.Count == 0) continue;

                var siblings = marco.Parent.Children;
                siblings.Remove(marco);

                var anchor = FindMarcoPositionAnchor(marco, siblings, byId, byTfsId);
                if (anchor == null)
                {
                    siblings.Add(marco);
                    continue;
                }

                if (ReferenceEquals(anchor, marco.Parent))
                {
                    siblings.Insert(0, marco);
                    continue;
                }

                var idx = siblings.IndexOf(anchor);
                if (idx < 0) { siblings.Add(marco); continue; }
                siblings.Insert(Math.Min(idx + 1, siblings.Count), marco);
            }
        }

        private static ProjectTask? FindMarcoPositionAnchor(
            ProjectTask marco,
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> siblings,
            Dictionary<int, ProjectTask> byId,
            Dictionary<int, ProjectTask> byTfsId)
        {
            ProjectTask? parentAnchor = null;
            ProjectTask? siblingAnchor = null;
            var siblingIndex = -1;
            DateTime? siblingFinish = null;

            foreach (var pid in marco.PredecessorIds)
            {
                var predecessor = ResolvePredecessorForPosition(pid, byId, byTfsId);
                if (predecessor == null)
                    continue;

                if (ReferenceEquals(predecessor, marco.Parent))
                {
                    parentAnchor = predecessor;
                    continue;
                }

                if (!ReferenceEquals(predecessor.Parent, marco.Parent))
                    continue;

                var idx = siblings.IndexOf(predecessor);
                if (idx < 0)
                    continue;

                var finish = ProjectCalendarService.GetInclusiveFinishDate(predecessor.Start, predecessor.Finish);
                if (siblingAnchor == null || finish > siblingFinish || (finish == siblingFinish && idx > siblingIndex))
                {
                    siblingAnchor = predecessor;
                    siblingFinish = finish;
                    siblingIndex = idx;
                }
            }

            return siblingAnchor ?? parentAnchor;
        }

        private static ProjectTask? ResolvePredecessorForPosition(
            int predecessorId,
            Dictionary<int, ProjectTask> byId,
            Dictionary<int, ProjectTask> byTfsId)
        {
            if (byId.TryGetValue(predecessorId, out var byInternalId))
                return byInternalId;

            return predecessorId > 0 && byTfsId.TryGetValue(predecessorId, out var byTfs)
                ? byTfs
                : null;
        }

        private static bool ShouldSyncPredecessors(ProjectTask task) =>
            task.Children.All(c => c.IsMilestone) &&
            (IsStoryType(task.TfsType) || IsTaskType(task.TfsType) ||
             IsEpicOrFeatureType(task.TfsType));

        private static bool CanBeDevOpsPredecessor(ProjectTask task) =>
            task.TfsId is > 0 &&
            !IsNoDevOpsType(task.TfsType) &&
            (IsStoryType(task.TfsType) || IsTaskType(task.TfsType) ||
             IsEpicOrFeatureType(task.TfsType));

        private static bool IsStoryTask(ProjectTask task) =>
            IsStoryType(task.TfsType);

        private static bool IsNoDevOpsType(string? type)
        {
            var normalized = (type ?? string.Empty)
                .Trim()
                .Replace(" ", string.Empty)
                .Replace("-", string.Empty)
                .Replace("_", string.Empty);
            return string.Equals(normalized, "NoDevOps", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Task que na verdade e um MARCO do cronograma (tag MARCO-PROJECT).</summary>
        public static bool IsMilestoneTaskTag(string? tags) => HasTag(tags, "MARCO-PROJECT");

        private static string ResolveImportType(string? workItemType, string? tags) =>
            string.Equals(workItemType, "Task", StringComparison.OrdinalIgnoreCase) && HasTag(tags, "MARCO-PROJECT")
                ? "Marco-DevOps"
                : workItemType ?? "";

        private static bool IsMarcoDevOpsItem(WorkItem item) =>
            string.Equals(ResolveImportType(item.WorkItemType, item.Tags), "Marco-DevOps", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Encontra recursivamente todas as Tasks marcadas MARCO-PROJECT abaixo de um item,
        /// descendo por Tasks comuns intermediárias (que não viram nó na árvore do cronograma).
        /// Não desce em Epic/Feature/Story filhos: esses constroem seus próprios marcos.
        /// </summary>
        private static void CollectMarcoDescendants(BuildContext ctx, int parentId, List<WorkItem> result)
        {
            if (!ctx.ChildrenByParent.TryGetValue(parentId, out var children)) return;
            foreach (var childId in children)
            {
                if (!ctx.Items.TryGetValue(childId, out var child)) continue;
                if (IsMarcoDevOpsItem(child))
                {
                    result.Add(child);
                    continue;
                }
                if (IsType(child, "Task"))
                    CollectMarcoDescendants(ctx, childId, result);
            }
        }

        /// <summary>Constrói uma Task marcada MARCO-PROJECT como marco (milestone) filho de Epic/Feature/Story.</summary>
        private static ProjectTask BuildMilestoneChild(BuildContext ctx, WorkItem item, int level, DateTime anchor)
        {
            return new ProjectTask
            {
                Id = item.Id,
                Name = item.Title,
                Level = level,
                IsSummary = false,
                IsMilestone = true,
                Start = anchor,
                Finish = anchor,
                PercentComplete = StateToPercent(item.State),
                TfsId = item.Id,
                TfsParentId = ctx.GetParent(item.Id),
                TfsType = "Marco-DevOps",
                TfsState = item.State,
                Description = item.Description,
                Tags = item.Tags,
                TfsStackRank = item.StackRank,
                TfsIterationPath = item.IterationPath,
                Notes = $"TFS #{item.Id} · Marco-DevOps · {item.State}"
            };
        }

        private static bool IsDevOpsMilestoneType(string? type)
        {
            var normalized = (type ?? string.Empty)
                .Trim()
                .Replace(" ", string.Empty)
                .Replace("-", string.Empty)
                .Replace("_", string.Empty);
            return string.Equals(normalized, "MarcoDevops", StringComparison.OrdinalIgnoreCase);
        }

        // O marco do NXProject e um tipo proprio e continua entrando aqui: ele e Task para todos
        // os efeitos de cronograma, so com duracao zero.
        private static bool IsTaskType(string? type) =>
            NxLevelMap.Current.Is(type, NxLevel.Task) || IsDevOpsMilestoneType(type);

        private static bool IsEpicOrFeatureType(string? type) =>
            string.Equals(type, "Epic", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "Feature", StringComparison.OrdinalIgnoreCase);

        private static HashSet<int> GetDesiredPredecessorTfsIds(
            ProjectTask task,
            Dictionary<int, ProjectTask> tasksById)
        {
            TryGetDesiredPredecessorTfsIds(task, tasksById, out var desired, out _);
            return desired;
        }

        private static bool TryGetDesiredPredecessorTfsIds(
            ProjectTask task,
            Dictionary<int, ProjectTask> tasksById,
            out HashSet<int> desired,
            out List<int> invalidPredecessors)
        {
            desired = new HashSet<int>();
            invalidPredecessors = new List<int>();

            // Índice auxiliar: TfsId → tarefa, para detectar IDs armazenados como TfsId.
            var tasksByTfsId = tasksById.Values
                .Where(t => t.TfsId.HasValue && t.TfsId.Value > 0)
                .GroupBy(t => t.TfsId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var storedId in task.PredecessorIds)
            {
                // IDs negativos são internos de tarefas "No DevOps" — nunca enviar ao DevOps.
                if (storedId < 0)
                    continue;

                // 1. Tarefa interna (Id interno) com TfsId resolvível.
                if (tasksById.TryGetValue(storedId, out var predecessor) &&
                    CanBeDevOpsPredecessor(predecessor))
                {
                    desired.Add(predecessor.TfsId!.Value);
                    continue;
                }

                // 2. O valor armazenado é o próprio TfsId (tarefa de outro escopo ou
                //    salva antes da resolução de IDs). Usa diretamente se > 0.
                if (storedId > 0 && !tasksById.ContainsKey(storedId))
                {
                    // Pode ser TfsId de tarefa interna (já resolvida acima) ou externa.
                    // Se bate com um TfsId do projeto, usa a tarefa interna.
                    if (tasksByTfsId.TryGetValue(storedId, out var byTfs) &&
                        CanBeDevOpsPredecessor(byTfs))
                    {
                        desired.Add(storedId);
                        continue;
                    }
                    // Externo: aceita diretamente como TfsId do DevOps.
                    desired.Add(storedId);
                    continue;
                }

                invalidPredecessors.Add(storedId);
            }

            if (desired.Count == 0 && IsDevOpsMilestoneType(task.TfsType))
            {
                var implicitPredecessor = ResolveImplicitMarcoPredecessorTfsId(task);
                if (implicitPredecessor is > 0)
                    desired.Add(implicitPredecessor.Value);
            }

            return invalidPredecessors.Count == 0;
        }

        private static int? ResolveImplicitMarcoPredecessorTfsId(ProjectTask task)
        {
            if (!IsDevOpsMilestoneType(task.TfsType))
                return null;

            var siblings = task.Parent?.Children;
            if (siblings != null)
            {
                var index = siblings.IndexOf(task);
                if (index > 0)
                {
                    for (var i = index - 1; i >= 0; i--)
                    {
                        var previous = siblings[i];
                        if (previous.TfsId is > 0)
                            return previous.TfsId.Value;
                    }
                }
            }

            return task.Parent?.TfsId is > 0 ? task.Parent.TfsId.Value : null;
        }

        private static object AddPredecessorRelation(string orgBase, int predecessorId) =>
            new
            {
                op = "add",
                path = "/relations/-",
                value = new
                {
                    rel = "System.LinkTypes.Dependency-Reverse",
                    url = $"{orgBase}/_apis/wit/workItems/{predecessorId}"
                }
            };

        // Retorna apenas o e-mail do primeiro recurso alocado.
        // Usamos só e-mail (uniqueName no Azure DevOps) para evitar ambiguidade de
        // nomes de exibição que o TFS não consegue resolver e retornaria erro 400,
        // derrubando todo o PATCH — inclusive as horas.
        private static string? GetDesiredAssigneeEmail(ProjectTask task)
        {
            var resource = task.Resources
                .Select(r => r.Resource)
                .FirstOrDefault(r => r != null);

            return string.IsNullOrWhiteSpace(resource?.Email) ? null : resource.Email.Trim();
        }

        private static bool AssigneeEquals(WorkItem wi, string desiredEmail)
        {
            var desired = desiredEmail.Trim();
            return string.Equals(desired, wi.AssigneeEmail?.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(desired, wi.Assignee?.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        // Horas a enviar para o TFS.
        // Ordem de prioridade:
        //   1. task.EstimatedHours — valor que o usuário editou explicitamente
        //   2. Soma de resource.EstimatedHours — alocações com HH manual
        //   3. Soma de GetAssignmentHours — derivado de duração × %alocação
        // Retorna null só se a tarefa for milestone (duração 0) ou não tiver recurso e duração zero.
        private static double? GetSyncHours(ProjectTask task)
        {
            if (task.EstimatedHours.HasValue && task.EstimatedHours.Value > 0)
                return task.EstimatedHours.Value;

            var assignmentExplicit = task.Resources
                .Where(r => r.EstimatedHours.HasValue && r.EstimatedHours.Value > 0)
                .Sum(r => r.EstimatedHours!.Value);
            if (assignmentExplicit > 0)
                return assignmentExplicit;

            // Fallback: duração * % de alocação por recurso.
            if (task.Resources.Count > 0)
            {
                var durationBased = task.Resources
                    .Sum(r => TaskScheduleService.GetAssignmentHours(task, r));
                if (durationBased > 0)
                    return durationBased;
            }
            else if (task.DurationHours > 0)
            {
                // Sem recurso: usa a duração diretamente.
                return task.DurationHours;
            }

            return null;
        }

        private static List<object> BuildCreateOps(
            ProjectTask task, int parentId, string orgBase,
            string? hoursRef, string? startRef, string? finishRef,
            Dictionary<int, ProjectTask> tasksById,
            bool syncPredecessorLinks = true,
            string? percAlocRef = null,
            string? originalHoursRef = null,
            string? remainingHoursRef = null,
            string? realizedHoursRef = null,
            IEnumerable<ExtraWorkItemField>? extraFields = null,
            IReadOnlyList<ClassificationFieldDef>? classificationFields = null,
            string? percConcRef = null,
            string? approvedRef = null,
            string? process = null,
            string? fixedStartTagName = null)
        {
            bool isTaskCreate        = IsTaskType(task.TfsType);
            bool isEpicOrFeatureCreate = IsEpicOrFeatureType(task.TfsType);

            var ops = new List<object>
            {
                PatchAdd("/fields/System.Title", task.Name ?? "Novo item")
            };

            // % conclusão (Perc_Conclusao) — Task também tem o campo no DevOps.
            if (percConcRef != null)
                ops.Add(PatchAdd($"/fields/{percConcRef}", (int)Math.Round(Math.Clamp(task.PercentComplete, 0, 100))));

            // Aprovação: Task criada pela sincronização já nasce aprovada.
            if (isTaskCreate && approvedRef != null)
                ops.Add(PatchAdd($"/fields/{approvedRef}",
                    IsBooleanField(orgBase, approvedRef) ? true : ApprovedTrueValue));

            // Campos de classificação (picklist obrigatórios na criação, ex.: Custom.Type).
            if (classificationFields != null)
            {
                bool first = true;
                foreach (var fd in classificationFields.Where(f => !string.IsNullOrWhiteSpace(f.Field)))
                {
                    // Valor, do mais especifico ao mais generico: o que esta no item → a
                    // classificacao dele (so o primeiro campo, compat) → o PADRAO configurado →
                    // o tipo do work item. O tipo e o ultimo recurso de proposito: a picklist
                    // raramente aceita "User Story" como valor, e a criacao falhava por um
                    // valor que ninguem escolheu.
                    string classValue;
                    if (task.CustomDevopsFieldValues.TryGetValue(fd.Field, out var dictVal) && !string.IsNullOrWhiteSpace(dictVal))
                        classValue = dictVal;
                    else if (first && !string.IsNullOrWhiteSpace(task.TfsClassification))
                        classValue = task.TfsClassification;
                    else if (!string.IsNullOrWhiteSpace(fd.DefaultValue))
                        classValue = fd.DefaultValue!.Trim();
                    else
                        classValue = task.TfsType ?? "";
                    ops.Add(PatchAdd($"/fields/{fd.Field}", classValue));
                    first = false;
                }
            }

            // Campos fixos obrigatórios do processo do cliente (ex.: Custom.Type).
            if (extraFields != null)
                foreach (var f in extraFields)
                    if (!string.IsNullOrWhiteSpace(f.Ref) && f.Value != null)
                        ops.Add(PatchAdd($"/fields/{f.Ref}", f.Value));

            if (!string.IsNullOrWhiteSpace(task.Description))
                ops.Add(PatchAdd("/fields/System.Description", MergeJustificativa(task.Description, task.Justificativa)));

            if (!isTaskCreate)
            {
                if (!string.IsNullOrWhiteSpace(task.Tags))
                    ops.Add(PatchAdd("/fields/System.Tags", NormalizeTagsForWrite(task.Tags)));

                if (!string.IsNullOrWhiteSpace(task.TfsState))
                    ops.Add(PatchAdd("/fields/System.State", task.TfsState.Trim()));

                if (task.TfsStackRank.HasValue)
                    // Criacao: ainda nao ha campos do work item para inspecionar — usa o campo
                    // do processo (Scrum = BacklogPriority; Agile/CMMI/Basic = StackRank).
                    foreach (var campo in BacklogRankFieldsToWrite(null, process))
                        ops.Add(PatchAdd($"/fields/{campo}", task.TfsStackRank.Value));

                var desiredHours = GetSyncHours(task);
                if (hoursRef != null && desiredHours.HasValue && hoursRef != originalHoursRef)
                    ops.Add(PatchAdd($"/fields/{hoursRef}", desiredHours.Value));

                if (originalHoursRef != null && task.OriginalEstimatedHours is > 0 && task.PercentComplete < 0.0001)
                    ops.Add(PatchAdd($"/fields/{originalHoursRef}", task.OriginalEstimatedHours.Value));

                var desiredAssignee = GetDesiredAssigneeEmail(task);
                if (!string.IsNullOrWhiteSpace(desiredAssignee))
                    ops.Add(PatchAdd("/fields/System.AssignedTo", desiredAssignee));

                if (percAlocRef != null)
                {
                    // % de alocação decimal (2 casas) na criação no DevOps.
                    var primaryAloc = task.Resources.Count > 0 ? Math.Round(task.Resources[0].AllocationPercent, 2) : 100.0;
                    ops.Add(PatchAdd($"/fields/{percAlocRef}", primaryAloc));
                }

                if (startRef != null && task.Start > DateTime.MinValue.AddYears(1))
                    ops.Add(PatchAdd($"/fields/{startRef}", FormatDateForTfs(task.Start)));

                var tfsFinish = GetTfsFinishDate(task);
                if (finishRef != null && IsClosedState(task.TfsState) && tfsFinish.HasValue)
                    ops.Add(PatchAdd($"/fields/{finishRef}", FormatDateForTfs(tfsFinish.Value)));
            }
            else
            {
                // Task: campos de planejamento/progresso na criação.
                var taskHours = task.EstimatedHours ?? task.CurrentHours;
                if (taskHours.HasValue)
                    ops.Add(PatchAdd("/fields/Microsoft.VSTS.Scheduling.OriginalEstimate", taskHours.Value));
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Common.Priority", 4));

                if (startRef != null && task.Start > DateTime.MinValue.AddYears(1))
                    ops.Add(PatchAdd($"/fields/{startRef}", FormatDateForTfs(task.Start)));

                var tfsTaskFinish = GetTfsFinishDate(task);
                if (finishRef != null && tfsTaskFinish.HasValue)
                    ops.Add(PatchAdd($"/fields/{finishRef}", FormatDateForTfs(tfsTaskFinish.Value)));

                if (percAlocRef != null && TryGetTaskAllocationDifferentFromStory(task, out var taskAllocation))
                    ops.Add(PatchAdd($"/fields/{percAlocRef}", Math.Round(taskAllocation, 2)));

                if (percConcRef != null)
                    ops.Add(PatchAdd($"/fields/{percConcRef}", (int)Math.Round(Math.Clamp(task.PercentComplete, 0, 100))));

                var taskTags = task.StartFixed
                    ? AddTag(task.Tags, string.IsNullOrWhiteSpace(fixedStartTagName) ? "DT-INI-NEG" : fixedStartTagName.Trim())
                    : task.Tags;
                if (IsDevOpsMilestoneType(task.TfsType))
                    taskTags = AddTag(taskTags, "MARCO-PROJECT");
                if (!string.IsNullOrWhiteSpace(taskTags))
                    ops.Add(PatchAdd("/fields/System.Tags", NormalizeTagsForWrite(taskTags)));
            }

            // HH Restante e HH Atual: apenas para Story/Feature/Epic.
            if (!isTaskCreate)
            {
                if (remainingHoursRef != null && task.EstimatedHours is >= 0)
                    ops.Add(PatchAdd($"/fields/{remainingHoursRef}", task.EstimatedHours.Value));

                if (realizedHoursRef != null && task.CurrentHours is > 0)
                    ops.Add(PatchAdd($"/fields/{realizedHoursRef}", task.CurrentHours.Value));
            }

            ops.Add(new
            {
                op = "add",
                path = "/relations/-",
                value = new
                {
                    rel = "System.LinkTypes.Hierarchy-Reverse",
                    url = $"{orgBase}/_apis/wit/workItems/{parentId}"
                }
            });

            if (syncPredecessorLinks && ShouldSyncPredecessors(task))
            {
                foreach (var predecessorId in GetDesiredPredecessorTfsIds(task, tasksById))
                    ops.Add(AddPredecessorRelation(orgBase, predecessorId));
            }

            return ops;
        }

        // Mapeia o tipo do NXProject para o nome do work item type no DevOps.
        private static string MapWorkItemType(string type) =>
            string.Equals(type, "Story", StringComparison.OrdinalIgnoreCase) ? "User Story" :
            IsDevOpsMilestoneType(type) ? "Task" :
            type;

        private static async Task<WorkItem?> FindExistingChildByTitleAndTypeAsync(
            string orgBase,
            string project,
            AuthenticationHeaderValue auth,
            int parentId,
            string type,
            string? title,
            CancellationToken ct)
        {
            if (parentId <= 0 || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(title))
                return null;

            var edges = await LoadDirectHierarchyEdgesAsync(orgBase, project, auth, parentId, ct);
            var childIds = edges
                .Where(e => e.parent == parentId)
                .Select(e => e.child)
                .Distinct()
                .ToList();
            if (childIds.Count == 0)
                return null;

            var items = await LoadWorkItemsAsync(
                orgBase,
                auth,
                childIds,
                ["System.Id", "System.Title", "System.WorkItemType", "System.State"],
                ct,
                expandRelations: true);

            var mappedType = MapWorkItemType(type);
            var normalizedTitle = NormalizeTitleForMatch(title);

            return items.Values.FirstOrDefault(item =>
                string.Equals(MapWorkItemType(item.WorkItemType), mappedType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NormalizeTitleForMatch(item.Title), normalizedTitle, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeTitleForMatch(string? value) =>
            Regex.Replace((value ?? string.Empty).Trim(), @"\s+", " ");

        private static async Task<int> CreateWorkItemAsync(
            string orgBase, AuthenticationHeaderValue auth, string project, string type,
            List<object> ops, CancellationToken ct)
        {
            var typeName = MapWorkItemType(type);
            var url = $"{orgBase}/{Uri.EscapeDataString(project)}/_apis/wit/workitems/{Uri.EscapeDataString("$" + typeName)}?{ApiVersion}";
            var body = JsonSerializer.Serialize(ops);

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var doc = await SendAsync(req, ct);
            return doc.RootElement.GetProperty("id").GetInt32();
        }

        private static object PatchAdd(string path, object? value) =>
            new { op = "add", path, value = value ?? string.Empty };

        private static object PatchRemove(string path) =>
            new { op = "remove", path };

        private static string[] SplitTags(string? tags) =>
            string.IsNullOrWhiteSpace(tags)
                ? Array.Empty<string>()
                : tags.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        /// <summary>Compara dois conjuntos de tags ignorando ordem, espaços e caixa.</summary>
        private static bool TagsEqual(string? a, string? b)
        {
            var sa = new HashSet<string>(SplitTags(a), StringComparer.OrdinalIgnoreCase);
            var sb = new HashSet<string>(SplitTags(b), StringComparer.OrdinalIgnoreCase);
            return sa.SetEquals(sb);
        }

        /// <summary>Normaliza tags para o formato aceito pelo DevOps ("tag1; tag2").</summary>
        private static string NormalizeTagsForWrite(string? tags) =>
            string.Join("; ", SplitTags(tags));

        private static string AddTag(string? tags, string tag)
        {
            var parts = SplitTags(tags).ToList();
            if (!parts.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                parts.Add(tag);
            return string.Join("; ", parts);
        }

        public static bool IsClosedStateName(string? state) => IsClosedState(state);

        /// <summary>Decisão pura (sem rede) de liberar um conflito de versão na sincronização.
        /// Esta decisão só é consultada quando a versão do TFS está à frente da versão local.
        /// No Sync geral, só libera quando a última gravação foi do próprio usuário atual
        /// e o item online ainda não está encerrado. Itens 100%/Closed com versão à frente
        /// ficam em conflito e só podem ser sobrescritos pelo fluxo manual da linha rosa.</summary>
        public static bool ShouldReleaseSyncConflict(bool isCurrentSyncUser, double localPercentComplete, string? tfsState)
            => isCurrentSyncUser && !IsClosedState(tfsState);

        public static bool ShouldRegisterSyncConflict(
            bool tfsVersionAhead,
            bool hasPendingWrites,
            bool isStoryOrTask,
            bool isCurrentSyncUser,
            string? tfsState)
            => tfsVersionAhead
               && hasPendingWrites
               && isStoryOrTask
               && !ShouldReleaseSyncConflict(isCurrentSyncUser, 0, tfsState);

        public static async Task<SyncConflictItem> LoadManualConflictItemAsync(
            ProjectTask task,
            TfsConnectionOptions options,
            CancellationToken cancellationToken = default)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (task.TfsId is not > 0)
                throw new InvalidOperationException("A atividade não está vinculada a um item do DevOps.");
            if (string.IsNullOrWhiteSpace(options.OrganizationUrl) ||
                string.IsNullOrWhiteSpace(options.TeamProject) ||
                string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                throw new InvalidOperationException("Conexão TFS incompleta: informe organização, projeto e PAT (use Importar → TFS para configurar).");

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var fieldMap = await LoadFieldMapAsync(orgBase, auth, cancellationToken);
            var hoursRef = ResolveField(fieldMap, options.EffortFieldName, HoursFieldNames);
            var startRef = ResolveField(fieldMap, options.StartFieldName, StartFieldNames);
            var finishRef = ResolveField(fieldMap, options.FinishFieldName, FinishFieldNames);
            var syncVersionRef = ResolveField(fieldMap, options.SyncVersionFieldName, NxDevOpsFieldCatalog.Names("syncVersion"));
            var syncNameRef = ResolveField(fieldMap, options.SyncNameFieldName, NxDevOpsFieldCatalog.Names("syncName"));

            string? ResolveForType(string? tfsType, Func<TypeFieldConfig, string?> getter, string? globalRef)
            {
                if (tfsType != null &&
                    options.TypeFieldMappings.TryGetValue(tfsType, out var cfg) &&
                    !string.IsNullOrWhiteSpace(getter(cfg)))
                    return ResolveField(fieldMap, getter(cfg), Array.Empty<string>()) ?? getter(cfg)!.Trim();
                return globalRef;
            }

            var typeHoursRef = ResolveForType(task.TfsType, c => c.EffortField, hoursRef);
            var typeStartRef = ResolveForType(task.TfsType, c => c.StartField, startRef);
            var typeFinishRef = ResolveForType(task.TfsType, c => c.FinishField, finishRef);

            var requested = new List<string>
            {
                "System.Id",
                "System.Title",
                "System.WorkItemType",
                "System.State",
                "System.Tags",
                "System.ChangedBy"
            };
            if (typeHoursRef != null) requested.Add(typeHoursRef);
            if (typeStartRef != null) requested.Add(typeStartRef);
            if (typeFinishRef != null) requested.Add(typeFinishRef);
            if (syncVersionRef != null) requested.Add(syncVersionRef);
            if (syncNameRef != null) requested.Add(syncNameRef);

            var items = await LoadWorkItemsAsync(
                orgBase,
                auth,
                [task.TfsId.Value],
                requested.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                cancellationToken,
                expandRelations: false);

            if (!items.TryGetValue(task.TfsId.Value, out var wi))
                throw new InvalidOperationException($"Item #{task.TfsId.Value} não encontrado no DevOps.");

            var syncUser = ReadSyncUserName(wi, syncNameRef);
            var changedBy = string.IsNullOrWhiteSpace(syncUser)
                ? ReadSyncUserName(wi, "System.ChangedBy") ?? ""
                : syncUser!;

            return new SyncConflictItem
            {
                Task = task,
                TfsVersion = (int)(ReadDouble(wi, syncVersionRef) ?? 0),
                LocalVersion = task.SyncVersion ?? 0,
                ChangedBy = changedBy,
                AllowStartedOverwrite = true,
                TfsTitle = wi.Title,
                TfsState = wi.State,
                TfsTags = wi.Tags,
                TfsHours = ReadDouble(wi, typeHoursRef),
                TfsStart = ReadDate(wi, typeStartRef),
                TfsFinish = ReadDate(wi, typeFinishRef)
            };
        }

        private static bool IsClosedState(string? state) =>
            state?.Trim().ToLowerInvariant() switch
            {
                "closed" or "resolved" or "done" or "completed" => true,
                _ => false
            };

        /// <summary>
        /// Estado "em andamento". Alem do Active do DevOps (Agile/CMMI), entram as grafias dos
        /// outros destinos e processos: "In Progress" (Scrum e GitHub Projects), "Doing" e as
        /// versoes em portugues. Sem isso, tudo que o board so oferece na Task em andamento —
        /// a data alvo editavel e o % conclusao — simplesmente nao aparecia no GitProject, onde
        /// a coluna nunca se chama "Active".
        /// </summary>
        private static bool IsActiveState(string? state) =>
            state?.Trim().ToLowerInvariant() switch
            {
                "active" or "actived" or "in progress" or "inprogress" or "doing"
                    or "em andamento" or "em progresso" or "fazendo" => true,
                _ => false
            };

        /// <summary>Incoerência entre o estado da Story e o das suas Tasks, para o TaskBoard
        /// destacar. Nenhuma delas impede nada — são avisos de que o DevOps ficou desalinhado
        /// com o trabalho real.</summary>
        public enum StoryStateAlert
        {
            /// <summary>Story e Tasks coerentes.</summary>
            None,
            /// <summary>Story ainda em New, mas ja existe Task que saiu de New (o trabalho comecou
            /// e a Story nao foi movida).</summary>
            NewWithStartedTask,
            /// <summary>Story em Active sem nenhuma Task em Active (nada em andamento sustentando
            /// a Story aberta — inclui a Story ativa sem Task alguma).</summary>
            ActiveWithoutActiveTask
        }

        /// <summary>Confere a coerencia entre o estado da Story e o das suas Tasks.
        /// Tasks em Removed sao ignoradas (nao representam trabalho).</summary>
        public static StoryStateAlert CheckStoryStateAlert(string? storyState, IEnumerable<string?> taskStates)
        {
            var states = (taskStates ?? Enumerable.Empty<string?>())
                .Where(st => !IsRemovedState(st))
                .ToList();

            if (IsNewState(storyState))
                return states.Any(st => !IsNewState(st))
                    ? StoryStateAlert.NewWithStartedTask
                    : StoryStateAlert.None;

            if (IsActiveState(storyState))
                return states.Any(IsActiveState)
                    ? StoryStateAlert.None
                    : StoryStateAlert.ActiveWithoutActiveTask;

            return StoryStateAlert.None;
        }

        private static bool IsRemovedState(string? state) =>
            state?.Trim().ToLowerInvariant() switch
            {
                "removed" or "removida" or "removido" => true,
                _ => false
            };

        /// <summary>Normaliza o estado da task numa categoria estável para o resumo:
        /// "Closed", "Active", "New" ou "Other".</summary>
        public static string NormalizeTaskState(string? state) =>
            IsClosedState(state) ? "Closed"
            : IsActiveState(state) ? "Active"
            : IsNewState(state) ? "New"
            : "Other";

        /// <summary>Regra do mapa/alocação: um resumo de task conta quando o estado é Active ou
        /// Closed. Estado vazio = arquivo legado (sem estado gravado) → conta, para não sumir dados.</summary>
        public static bool AllocationCountsState(string? state) =>
            string.IsNullOrWhiteSpace(state) || IsClosedState(state) || IsActiveState(state);

        /// <summary>
        /// Estado "ainda nao comecou". Alem do New do DevOps, entram as grafias dos outros
        /// destinos e processos: "Todo"/"To Do" (GitHub Projects e Scrum) e "Proposed" (CMMI).
        /// Sem isso, o que depende de "item novo" — como o 🗑 do card — simplesmente nao
        /// aparecia fora do Azure DevOps.
        /// </summary>
        private static bool IsNewState(string? state) =>
            state?.Trim().ToLowerInvariant() switch
            {
                "new" or "novo" or "todo" or "to do" or "proposed" or "a fazer" => true,
                _ => false
            };

        /// <summary>Formata a data como meia-noite local em UTC (ex.: 04/05 BRT -> 2026-05-04T03:00:00Z),
        /// para casar com o formato que o DevOps já usa nesses campos.</summary>
        private static string FormatDateForTfs(DateTime date)
        {
            var offset = TimeZoneInfo.Local.GetUtcOffset(date.Date);
            var local = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, offset);
            return local.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        }

        private static DateTime? GetTfsFinishDate(ProjectTask task)
        {
            if (task.Finish <= DateTime.MinValue.AddYears(1))
                return null;

            return ProjectCalendarService.GetInclusiveFinishDate(task.Start, task.Finish);
        }

        private static async Task PatchWorkItemAsync(
            string orgBase, AuthenticationHeaderValue auth, int id, List<object> ops, CancellationToken ct,
            bool bypassRules = false)
        {
            var url = bypassRules
                ? $"{orgBase}/_apis/wit/workitems/{id}?{ApiVersion}&bypassRules=true"
                : $"{orgBase}/_apis/wit/workitems/{id}?{ApiVersion}";
            var body = JsonSerializer.Serialize(ops);

            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var doc = await SendAsync(req, ct);
        }

        // ── Construcao da hierarquia ─────────────────────────────────────────

        private sealed class BuildContext
        {
            public Dictionary<int, WorkItem> Items = new();
            public Dictionary<int, List<int>> ChildrenByParent = new();
            public string? HoursRef;
            public string? RemainingHoursRef;
            public string? OriginalHoursRef;
            public string? StartRef;
            public string? FinishRef;
            public string? PercAlocRef;
            public string? PercConclusaoRef;
            public string? SyncVersionRef;
            public string? EpicTypeRef;
            public string? TipoCentroCustoRef;
            public string? CurrentHoursRef;
            /// <summary>Campos Custom DevOps por tipo DevOps (ex: "Feature" → [Custom.Type, ...]).</summary>
            public Dictionary<string, List<ClassificationFieldDef>> CustomDevopsFieldsByType = new(StringComparer.OrdinalIgnoreCase);
            public double HoursPerDay = 8.0;
            public DateTime ProjectStart;

            // Data de inicio de cada sprint (System.IterationPath -> startDate).
            public Dictionary<string, DateTime> SprintStartByPath = new();

            // Pai (DevOps id) de cada work item, para gravar TfsParentId.
            public Dictionary<int, int> ParentByChild = new();
            public Project Project = null!;
            public Dictionary<string, Resource> ResourcesByKey = new(StringComparer.OrdinalIgnoreCase);

            public int? GetParent(int devOpsId) =>
                ParentByChild.TryGetValue(devOpsId, out var p) ? p : null;

            // Cursor de encadeamento por FILA = (responsavel, sprint). Cada fila
            // comeca na data de inicio da sprint; pessoas diferentes (ou sprints
            // diferentes) correm em paralelo. Assim, mover a Story para outra
            // sprint a faz escorregar para a janela da nova sprint.
            public Dictionary<string, DateTime> CursorByLane = new();
            public string FixedStartTagName = "DT-INI-NEG";
            public ImportReport Report = new();

            public DateTime? GetSprintStart(string? iterationPath)
            {
                if (string.IsNullOrWhiteSpace(iterationPath)) return null;
                return SprintStartByPath.TryGetValue(iterationPath.Trim(), out var d) ? d : null;
            }
        }

        /// <summary>
        /// Constroi recursivamente um ramo da arvore:
        /// nivel 0 = Epic, 1 = Feature, 2 = Story. Tasks (e abaixo) sao ignoradas.
        /// </summary>
        /// <summary>
        /// O import deve montar um RAMO a partir deste work item?
        ///
        /// A regra é por TIPO, com o mapa de níveis decidindo — e não por profundidade fixa, que
        /// é o que quebrava com o EPIC_GROUP (um EPIC que agrupa EPICs acrescenta um nível). Story
        /// entra em qualquer profundidade (há backlog com Story pendurada direto no Epic), Task
        /// nunca vira ramo, e tipo que o NXProject não modela fica de fora.
        ///
        /// O limite de profundidade continua existindo, alto: ele não desenha a hierarquia, só
        /// protege de um ciclo de links no servidor.
        /// </summary>
        public static bool ImportShouldDescend(string? workItemType, int level)
        {
            if (level >= 12) return false;
            if (IsStoryType(workItemType)) return true;
            if (IsTaskType(workItemType)) return false;
            var nivel = NxLevelMap.Current.LevelOf(workItemType);
            return nivel is not null && nivel.Value < NxLevel.Story;
        }

        private static ProjectTask? BuildBranch(BuildContext ctx, int id, int level)
        {
            if (!ctx.Items.TryGetValue(id, out var item))
                return null;

            // Story/User Story vira atividade de cronograma independentemente do
            // nivel em que apareceu na hierarquia do DevOps. Isso evita perder
            // Stories em estado New quando o backlog nao esta exatamente em
            // Epic -> Feature -> Story.
            if (IsStoryType(item.WorkItemType))
                return BuildStory(ctx, item, Math.Max(level, 2));

            // Quem vira RAMO do cronograma é decidido pelo TIPO, não pela profundidade.
            //
            // Antes isto era `if (level >= 2) return null`, assumindo que a árvore tinha no
            // máximo Epic (0) → Feature (1) → Story (2). Com o EPIC_GROUP essa conta ficou curta
            // em um nível: a Feature caía no 2 e era descartada em silêncio — o grupo aparecia no
            // cronograma com os EPICs vazios, sem Feature nem Story.
            if (!ImportShouldDescend(item.WorkItemType, level))
                return null;

            // Bloqueio derivado: Task filha direta com tag Block (só visão).
            bool summaryBlocked = ctx.ChildrenByParent.TryGetValue(item.Id, out var directChildren) &&
                directChildren.Any(cid => ctx.Items.TryGetValue(cid, out var c) &&
                    IsType(c, "Task") && HasBlockTag(c.Tags));

            var task = new ProjectTask
            {
                Id = id,
                Name = item.Title,
                Level = level,
                IsSummary = true,
                PercentComplete = StateToPercent(item.State),
                TfsId = item.Id,
                TfsParentId = ctx.GetParent(item.Id),
                TfsType = ResolveImportType(item.WorkItemType, item.Tags),
                TfsState = item.State,
                Description = item.Description,
                AcceptanceCriteria = ReadFieldText(item, AcceptanceCriteriaRef),
                Tags = item.Tags,
                BlockedByChild = summaryBlocked,
                TfsStackRank = item.StackRank,
                TfsIterationPath = item.IterationPath,
                Justificativa = ParseJustificativa(item.Description),
                TipoCentroCusto = ReadTipoCentroCusto(item, ctx.TipoCentroCustoRef),
                // EPIC_TYPE (opcional): BACKLOG tira o EPIC do total de horas do projeto.
                EpicType = NormalizeEpicType(ReadString(item, ctx.EpicTypeRef))
            };

            // Lê valores dos campos Custom DevOps para Epic/Feature
            if (ctx.CustomDevopsFieldsByType.TryGetValue(item.WorkItemType ?? "", out var summaryCustomFields)
                || ctx.CustomDevopsFieldsByType.TryGetValue("*", out summaryCustomFields))
            {
                foreach (var fd in summaryCustomFields)
                {
                    var val = ReadString(item, fd.Field);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        task.CustomDevopsFieldValues[fd.Field] = val;
                        if (string.IsNullOrWhiteSpace(task.TfsClassification))
                            task.TfsClassification = val;
                    }
                }
            }

            AssignResource(ctx, task, item);

            foreach (var childId in OrderedChildren(ctx.ChildrenByParent, id, ctx.Items))
            {
                if (ctx.Items.TryGetValue(childId, out var child) && IsType(child, "Task"))
                    continue;

                var childTask = BuildBranch(ctx, childId, level + 1);
                if (childTask != null)
                {
                    childTask.Parent = task;
                    task.Children.Add(childTask);
                }
            }

            // Marcos (Tasks MARCO-PROJECT) diretamente sob este Epic/Feature, ou sob
            // Tasks comuns intermediárias, viram filhos-marco aqui mesmo.
            var marcoItems = new List<WorkItem>();
            CollectMarcoDescendants(ctx, id, marcoItems);
            foreach (var m in marcoItems)
            {
                var marco = BuildMilestoneChild(ctx, m, level + 1, ctx.ProjectStart);
                marco.Parent = task;
                task.Children.Add(marco);
            }

            if (task.Children.Count > 0)
            {
                task.RecalcSummary();
            }
            else
            {
                // Epic/Feature sem Story: mantem como resumo vazio com datas neutras.
                task.Start = ctx.ProjectStart;
                task.Finish = ctx.ProjectStart;
            }

            return task;
        }

        private static ProjectTask BuildStory(BuildContext ctx, WorkItem item, int level)
        {
            // HH Restante tem prioridade; fallback para HoursRef (campo de esforço geral).
            var remainingHours = ctx.RemainingHoursRef != null ? ReadDouble(item, ctx.RemainingHoursRef) : null;
            var effortHours = ReadDouble(item, ctx.HoursRef);
            var hours = remainingHours ?? effortHours;
            var explicitStart = ReadDate(item, ctx.StartRef);
            var explicitFinish = ReadDate(item, ctx.FinishRef);
            // HH Atual lido diretamente para usar no cálculo de duração total.
            var currentHoursRaw = ctx.CurrentHoursRef != null && ReadDouble(item, ctx.CurrentHoursRef) is { } rh2 && rh2 > 0 ? rh2 : (double?)null;
            var percAlocRaw = ctx.PercAlocRef != null ? ReadDouble(item, ctx.PercAlocRef) : null;
            var allocationFactor = (percAlocRaw is > 0 and <= 100 ? percAlocRaw.Value : 100.0) / 100.0;

            // HH ausente/vazia -> 1 dia util. Milestone real exige duração total 0:
            // HH Atual + HH Restante == 0. Uma atividade concluída costuma ter
            // HH Restante = 0, mas HH Atual > 0, e não deve virar milestone.
            var totalRawHours = (currentHoursRaw ?? 0) + (hours ?? 0);
            bool isMilestone = hours.HasValue && totalRawHours <= 0.0001;
            int workDays = hours.HasValue && hours.Value > 0
                ? Math.Max(1, (int)Math.Ceiling(hours.Value / ctx.HoursPerDay))
                : 1;

            var assignee = string.IsNullOrWhiteSpace(item.Assignee) ? "(sem responsável)" : item.Assignee;

            // Bloqueio derivado: se qualquer Task filha tem a tag Block, a Story
            // aparece bloqueada (só visão — nunca sincronizado de volta).
            bool blockedByChild = false;
            if (ctx.ChildrenByParent.TryGetValue(item.Id, out var taskChildren))
                blockedByChild = taskChildren.Any(cid =>
                    ctx.Items.TryGetValue(cid, out var c) && HasBlockTag(c.Tags));

            // Story fechada/resolvida com Task filha ainda aberta → corrige estado para Active e loga.
            bool stateFixedToActive = false;
            if (IsCompletedState(item.State) && ctx.ChildrenByParent.TryGetValue(item.Id, out var childTaskIds))
            {
                bool hasOpenTask = childTaskIds.Any(cid =>
                    ctx.Items.TryGetValue(cid, out var c) &&
                    IsType(c, "Task") &&
                    IsOpenState(c.State));
                if (hasOpenTask)
                {
                    stateFixedToActive = true;
                    ctx.Report.StoriesStateFixed++;
                    ctx.Report.LogInfo(
                        $"[ESTADO CORRIGIDO] Story #{item.Id} \"{item.Title}\" estava {item.State} mas tem Tasks em aberto → ajustado para Active.");
                }
            }

            var effectiveState = stateFixedToActive ? "Active" : item.State;
            // Item encerrado é 100% mesmo com o campo de % vazio ou zerado no DevOps.
            var percentComplete =
                IsClosedState(effectiveState) ? 100
                : ctx.PercConclusaoRef != null && ReadDouble(item, ctx.PercConclusaoRef) is { } pc && pc >= 0 && pc <= 100
                    ? pc
                    : StateToPercent(effectiveState);

            // Sem Data_Inicio, a Story ancora no inicio da SPRINT dela. A fila e
            // por (pessoa, sprint): a 1a Story da fila comeca na data de inicio da
            // sprint e as seguintes encadeiam; ao mover a Story para outra sprint,
            // ela cai em outra fila e escorrega para a janela da nova sprint.
            var sprintStart = ctx.GetSprintStart(item.IterationPath) ?? ctx.ProjectStart;
            var laneKey = assignee + " @@ " + (item.IterationPath ?? string.Empty);

            DateTime baseStart = ctx.CursorByLane.TryGetValue(laneKey, out var cursor)
                ? cursor
                : sprintStart;

            bool hasFixedTag = GetFixedStartTagAliases(ctx.FixedStartTagName)
                .Any(tag => HasTag(item.Tags, tag));
            DateTime start = ResolveImportStart(explicitStart, baseStart, hasFixedTag, effectiveState, percentComplete);
            // O inicio do projeto e o PISO do que ainda nao comecou: atividade por fazer nao
            // pode cair antes da data declarada no work item Project. Vale para a data vinda da
            // sprint, da fila do recurso ou do proprio Data_Inicio — planejar trabalho futuro
            // para antes do comeco do projeto e planejar para o passado. O que ja comecou ou
            // terminou fica onde esta: esse e o registro do que aconteceu.
            start = NaoAntesDoProjeto(start, ctx.ProjectStart, effectiveState, percentComplete);
            var durationHours = hours.HasValue
                ? Math.Max(0.0, hours.Value)
                : ctx.HoursPerDay > 0
                    ? ctx.HoursPerDay
                    : ProjectCalendarService.WorkingHoursPerDay;

            // Item encerrado sem HH Restante explícito NÃO tem restante: o esforço já está no
            // HH Atual (CompletedWork). Usar o estimado como restante contaria as horas duas
            // vezes (ex.: Completed 30 + Estimado 30 => 60). Ver ResolveTaskScheduleHours.
            var restanteHours = ResolveImportRemainingHours(remainingHours, durationHours, IsClosedState(effectiveState)) ?? 0.0;
            // Duração total = HH Atual + HH Restante.
            var totalDurationHours = (currentHoursRaw ?? 0) + restanteHours;

            DateTime finish = isMilestone
                ? start
                : (explicitFinish ?? ProjectCalendarService.AddWorkingHours(start, totalDurationHours));
            if (finish < start) finish = isMilestone ? start : ProjectCalendarService.AddWorkingHours(start, totalDurationHours);

            // Avanca a fila (pessoa, sprint) — SO para frente. Uma Story com data
            // explicita anterior nao pode puxar o cursor para tras (senao as
            // proximas se sobreporiam).
            ctx.CursorByLane[laneKey] = finish > baseStart ? finish : baseStart;

            var task = new ProjectTask
            {
                Id = item.Id,
                Name = item.Title,
                Level = level,
                IsSummary = false,
                IsMilestone = isMilestone,
                Start = start,
                Finish = finish,
                // Encerrada: HH Restante = remaining explícito (0 se vazio), nunca o estimado —
                // senão o AbsorbRemainingHoursWhenComplete somaria o estimado no HH Atual e dobraria.
                EstimatedHours = ResolveImportRemainingHours(remainingHours, hours, IsClosedState(effectiveState)),
                OriginalEstimatedHours = ReadDouble(item, ctx.OriginalHoursRef) is { } origH && origH > 0 ? origH : null,
                PercentComplete = percentComplete,
                TfsId = item.Id,
                TfsParentId = ctx.GetParent(item.Id),
                TfsType = ResolveImportType(item.WorkItemType, item.Tags),
                TfsState = effectiveState,
                Description = item.Description,
                AcceptanceCriteria = ReadFieldText(item, AcceptanceCriteriaRef),
                Tags = item.Tags,
                BlockedByChild = blockedByChild,
                TfsStackRank = item.StackRank,
                TfsIterationPath = item.IterationPath,
                StartFixed = hasFixedTag,
                FinishFixed = false,
                Justificativa = ParseJustificativa(item.Description),
                TipoCentroCusto = ReadTipoCentroCusto(item, ctx.TipoCentroCustoRef),
                CurrentHours  = ctx.CurrentHoursRef  != null && ReadDouble(item, ctx.CurrentHoursRef)  is { } rh && rh > 0 ? rh : null,
                SyncVersion = ctx.SyncVersionRef != null ? (int?)ReadDouble(item, ctx.SyncVersionRef).GetValueOrDefault(0) : null,
                HasSyncConflict = false,
                Notes = $"TFS #{item.Id} · {item.WorkItemType} · {effectiveState}"
                    + (string.IsNullOrWhiteSpace(item.Assignee) ? "" : $" · {item.Assignee}")
            };

            if (!(remainingHours is > 0))
            {
                var plannedHours =
                    task.OriginalEstimatedHours is > 0 ? task.OriginalEstimatedHours.Value :
                    effortHours is > 0 ? effortHours.Value :
                    totalDurationHours > 0 ? totalDurationHours :
                    ProjectCalendarService.CountWorkingHours(task.Start, task.Finish);
                ScheduleHoursService.ApplyMissingProgressHours(task, plannedHours);
            }

            // Lê valores dos campos Custom DevOps mapeados para este tipo
            if (ctx.CustomDevopsFieldsByType.TryGetValue(item.WorkItemType ?? "", out var customFields)
                || ctx.CustomDevopsFieldsByType.TryGetValue("*", out customFields))
            {
                foreach (var fd in customFields)
                {
                    var val = ReadString(item, fd.Field);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        task.CustomDevopsFieldValues[fd.Field] = val;
                        // compat: primeiro campo → TfsClassification
                        if (string.IsNullOrWhiteSpace(task.TfsClassification))
                            task.TfsClassification = val;
                    }
                }
            }

            AssignResource(ctx, task, item, task.EstimatedHours);

            // Recalcula o fim considerando o % de alocação do recurso (apenas quando não fixado).
            // AssignResource é chamado depois do cálculo inicial do finish, então precisamos corrigir.
            // Quando StartFixed, a duração é negociada — não recalculamos o Finish, mas guardamos
            // o Finish calculado em CalculatedFinish para o Gantt exibir como alerta visual.
            bool hasNonDefaultFactor =
                task.Resources.Any(r => Math.Abs(r.AllocationPercent - 100.0) > 0.01) ||
                task.Resources.Any(r => r.Resource != null && Math.Abs(r.Resource.AvailabilityPercent - 100.0) > 0.01);
            if (!task.FinishFixed && !task.IsMilestone &&
                task.Resources.Count > 0 && hasNonDefaultFactor)
            {
                // Cálculo único e centralizado (mesma fórmula do cronograma e da abertura de arquivo).
                var calcFinish = TaskScheduleService.CalculateFinishFromAssignments(task, task.Start);
                if (calcFinish > task.Start)
                {
                    if (task.StartFixed)
                    {
                        // Duração negociada: mantém Finish, registra o calculado para alerta visual.
                        if (calcFinish.Date != task.Finish.Date)
                            task.CalculatedFinish = calcFinish;
                    }
                    else
                    {
                        task.Finish = calcFinish;
                        ctx.CursorByLane[laneKey] = task.Finish > baseStart ? task.Finish : baseStart;
                    }
                }
            }

            // Conta Tasks filhas no DevOps para a coluna TKs
            task.DevopsTaskCount = ctx.ChildrenByParent.TryGetValue(item.Id, out var tkChildren)
                ? tkChildren.Count(cid => ctx.Items.TryGetValue(cid, out var tk) && IsType(tk, "Task"))
                : 0;

            // Marcos (Tasks MARCO-PROJECT) diretamente sob esta Story, ou sob
            // Tasks comuns intermediárias, viram filhos-marco aqui mesmo.
            var marcoItems = new List<WorkItem>();
            CollectMarcoDescendants(ctx, item.Id, marcoItems);
            foreach (var m in marcoItems)
            {
                var marco = BuildMilestoneChild(ctx, m, level + 1, task.Finish);
                marco.Parent = task;
                task.Children.Add(marco);
            }

            return task;
        }

        private static void AssignResource(BuildContext ctx, ProjectTask task, WorkItem item, double? estimatedHours = null)
        {
            var resource = AddResourceIfAssigned(ctx.Project, ctx.ResourcesByKey, item, ctx.HoursPerDay);
            if (resource == null)
                return;

            var percAloc = ctx.PercAlocRef != null ? ReadDouble(item, ctx.PercAlocRef) : null;

            task.Resources.Add(new TaskResource
            {
                ResourceId = resource.Id,
                Resource = resource,
                AllocationPercent = (percAloc.HasValue && percAloc.Value > 0 && percAloc.Value <= 100) ? percAloc.Value : 100,
                EstimatedHours = estimatedHours
            });
        }

        private static async Task<int> LoadStoryChildTasksOnImportAsync(
            Project project,
            TfsConnectionOptions options,
            Dictionary<string, Resource> resourcesByKey,
            IProgress<string>? progress,
            CancellationToken ct)
        {
            var stories = FlattenTasks(project.Tasks)
                .Where(t => IsStoryType(t.TfsType) && t.TfsId is > 0)
                .ToList();
            var loaded = 0;

            for (var i = 0; i < stories.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var story = stories[i];
                progress?.Report($"Carregando Tasks complementares {i + 1}/{stories.Count}...");

                var childTasks = await FetchChildTasksFromDevOpsAsync(options, story.TfsId!.Value, ct);
                if (childTasks == null)
                    continue;

                story.DevopsTaskCount = childTasks.Count;
                if (childTasks.Count == 0)
                    continue;

                var existingIds = story.Children
                    .Where(c => IsTaskType(c.TfsType) && c.TfsId.HasValue)
                    .Select(c => c.TfsId!.Value)
                    .ToHashSet();

                foreach (var info in childTasks
                    .Where(t => t.TfsId > 0 && !existingIds.Contains(t.TfsId))
                    .OrderBy(t => t.Priority > 0 ? t.Priority : 5)
                    .ThenBy(t => t.BacklogRank ?? double.MaxValue)
                    .ThenBy(t => t.TfsId))
                {
                    var (currentHours, remainingHours) = ResolveTaskScheduleHours(
                        info.EstimatedHours,
                        info.CompletedHours,
                        info.PercentComplete);
                    var fixedStart = info.StartFixed && info.StartDate.HasValue;
                    var task = new ProjectTask
                    {
                        Name = info.Title,
                        Description = string.IsNullOrWhiteSpace(info.Description) ? null : info.Description.Trim(),
                        Level = story.Level + 1,
                        Parent = story,
                        TfsId = info.TfsId,
                        TfsParentId = story.TfsId,
                        TfsType = "Task",
                        TfsState = info.State,
                        Tags = info.Tags,
                        TfsStackRank = info.BacklogRank,
                        TfsIterationPath = string.IsNullOrWhiteSpace(info.IterationPath) ? story.TfsIterationPath : info.IterationPath,
                        SprintNumber = story.SprintNumber,
                        Priority = info.Priority > 0 ? info.Priority : 5,
                        EstimatedHours = remainingHours,
                        OriginalEstimatedHours = info.EstimatedHours > 0 ? info.EstimatedHours : null,
                        CurrentHours = currentHours,
                        PercentComplete = info.PercentComplete,
                        Approved = info.Approved != null ? IsApprovedValue(info.Approved) : null,
                        Start = fixedStart ? info.StartDate!.Value.Date : story.Start,
                        StartFixed = fixedStart,
                        Finish = story.Finish,
                        Notes = $"TFS #{info.TfsId} · Task · {info.State}"
                    };

                    AssignDevOpsTaskResource(project, resourcesByKey, story, task, info, options.HoursPerDay);
                    if (task.StartFixed && !task.FinishFixed && !task.IsMilestone)
                        task.Finish = TaskScheduleService.CalculateFinishFromAssignments(task, task.Start);

                    story.Children.Add(task);
                    existingIds.Add(info.TfsId);
                    loaded++;
                }

                if (story.Children.Any(c => IsTaskType(c.TfsType)))
                {
                    story.IsSummary = true;
                    story.TasksSuppressed = false;
                    story.DevopsTaskCount = story.Children.Count(c => IsTaskType(c.TfsType));
                }
            }

            return loaded;
        }

        private static void AssignDevOpsTaskResource(
            Project project,
            Dictionary<string, Resource> resourcesByKey,
            ProjectTask story,
            ProjectTask task,
            DevOpsTaskInfo info,
            double hoursPerDay)
        {
            var resource = ResolveDevOpsTaskResource(project, resourcesByKey, info, hoursPerDay);
            if (resource == null)
                return;

            task.Resources.Add(new TaskResource
            {
                ResourceId = resource.Id,
                Resource = resource,
                AllocationPercent = ResolveDevOpsTaskAllocationPercent(info.AllocationPercent, story, resource),
                EstimatedHours = task.EstimatedHours
            });
        }

        private static Resource? ResolveDevOpsTaskResource(
            Project project,
            Dictionary<string, Resource> resourcesByKey,
            DevOpsTaskInfo info,
            double hoursPerDay)
        {
            var email = info.AssignedTo?.Trim();
            var display = info.AssignedToDisplay?.Trim();
            var key = !string.IsNullOrWhiteSpace(email) ? email : display;
            if (string.IsNullOrWhiteSpace(key))
                return null;

            if (resourcesByKey.TryGetValue(key!, out var existing))
                return existing;

            existing = project.Resources.FirstOrDefault(r =>
                string.Equals(r.Email, email, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Name, email, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Name, display, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                RegisterResourceKeys(resourcesByKey, existing);
                return existing;
            }

            var resource = new Resource
            {
                Id = project.Resources.Select(r => r.Id).DefaultIfEmpty(0).Max() + 1,
                Name = string.IsNullOrWhiteSpace(display) ? key! : display!,
                Email = string.IsNullOrWhiteSpace(email) ? null : email,
                MaxUnitsPerDay = hoursPerDay <= 0 ? ProjectCalendarService.WorkingHoursPerDay : hoursPerDay,
                IsImportedFromTfs = true
            };
            project.Resources.Add(resource);
            RegisterResourceKeys(resourcesByKey, resource);
            return resource;
        }

        private static void RegisterResourceKeys(Dictionary<string, Resource> resourcesByKey, Resource resource)
        {
            if (!string.IsNullOrWhiteSpace(resource.Email))
                resourcesByKey[resource.Email.Trim()] = resource;
            if (!string.IsNullOrWhiteSpace(resource.Name))
                resourcesByKey[resource.Name.Trim()] = resource;
        }

        private static double ResolveDevOpsTaskAllocationPercent(
            double? taskAllocationPercent,
            ProjectTask story,
            Resource resource)
        {
            if (taskAllocationPercent is > 0)
                return TaskScheduleService.NormalizeAllocationPercent(taskAllocationPercent.Value);

            var storyAssignment = story.Resources.FirstOrDefault(r =>
                r.ResourceId == resource.Id ||
                (r.Resource != null &&
                 (string.Equals(r.Resource.Email, resource.Email, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(r.Resource.Name, resource.Name, StringComparison.OrdinalIgnoreCase))));

            storyAssignment ??= story.Resources.FirstOrDefault();
            return storyAssignment != null
                ? TaskScheduleService.NormalizeAllocationPercent(storyAssignment.AllocationPercent)
                : 100;
        }

        private static bool TryGetTaskAllocationDifferentFromStory(ProjectTask task, out double taskAllocation)
        {
            taskAllocation = 0;
            if (!IsTaskType(task.TfsType) || task.Resources.Count == 0)
                return false;

            var taskAssignment = task.Resources[0];
            taskAllocation = TaskScheduleService.NormalizeAllocationPercent(taskAssignment.AllocationPercent);
            var story = task.Parent;
            if (story == null || story.Resources.Count == 0)
                return Math.Abs(taskAllocation - 100.0) > 0.005;

            var storyAssignment = story.Resources.FirstOrDefault(r =>
                r.ResourceId == taskAssignment.ResourceId ||
                (r.Resource != null && taskAssignment.Resource != null &&
                 (string.Equals(r.Resource.Email, taskAssignment.Resource.Email, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(r.Resource.Name, taskAssignment.Resource.Name, StringComparison.OrdinalIgnoreCase))));

            storyAssignment ??= story.Resources.FirstOrDefault();
            var storyAllocation = storyAssignment != null
                ? TaskScheduleService.NormalizeAllocationPercent(storyAssignment.AllocationPercent)
                : 100.0;

            return Math.Abs(taskAllocation - storyAllocation) > 0.005;
        }

        private static Resource? AddResourceIfAssigned(
            Project project,
            Dictionary<string, Resource> resourcesByKey,
            WorkItem item,
            double hoursPerDay)
        {
            var key = !string.IsNullOrWhiteSpace(item.AssigneeEmail)
                ? item.AssigneeEmail.Trim()
                : item.Assignee.Trim();
            if (string.IsNullOrWhiteSpace(key))
                return null;

            if (resourcesByKey.TryGetValue(key, out var existing))
                return existing;

            var resource = new Resource
            {
                Id = project.Resources.Select(r => r.Id).DefaultIfEmpty(0).Max() + 1,
                Name = string.IsNullOrWhiteSpace(item.AssigneeName) ? key : item.AssigneeName.Trim(),
                Email = string.IsNullOrWhiteSpace(item.AssigneeEmail) ? null : item.AssigneeEmail.Trim(),
                MaxUnitsPerDay = hoursPerDay <= 0 ? ProjectCalendarService.WorkingHoursPerDay : hoursPerDay,
                IsImportedFromTfs = true
            };
            project.Resources.Add(resource);
            resourcesByKey[key] = resource;
            return resource;
        }

        private static IEnumerable<int> OrderedChildren(
            Dictionary<int, List<int>> childrenByParent, int parentId, Dictionary<int, WorkItem> items)
        {
            if (!childrenByParent.TryGetValue(parentId, out var list))
                yield break;

            // Ordena irmãos pelo rank do backlog do DevOps. Alguns processos usam
            // StackRank; outros expõem a mesma ordem como BacklogPriority (GetBacklogRank).
            var ordered = OrderSiblingsByBacklogRank(
                list.Select(id => (Id: id, Rank: items.TryGetValue(id, out var w) ? w.StackRank : null)).ToList());

            foreach (var id in ordered)
                yield return id;
        }

        /// <summary>
        /// Preenche o StackRank que o DevOps não trouxe, mantendo a POSIÇÃO em que o item
        /// veio: rank = anterior + passo (ou anterior do primeiro ranqueado − passo, quando
        /// o item está antes de todos). Sem nenhum rank no grupo, cria a escala do zero.
        /// Devolve os nomes dos itens calculados — eles precisam de um Sincronizar para o
        /// valor subir ao TFS. Mesma escala do <see cref="ApplyDesiredStackRanks"/> (passo 1000).
        /// </summary>
        public static List<string> FillMissingBacklogRanks(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> siblings)
        {
            const double step = 1000.0;
            const double baseRank = 1000000000.0;
            var calculated = new List<string>();

            void Fill(System.Collections.ObjectModel.ObservableCollection<ProjectTask> group)
            {
                for (int i = 0; i < group.Count; i++)
                {
                    var item = group[i];
                    if (!item.TfsStackRank.HasValue)
                    {
                        // Anterior já ranqueado (inclusive um calculado agora) define a base.
                        double? prev = null;
                        for (int p = i - 1; p >= 0; p--)
                            if (group[p].TfsStackRank.HasValue) { prev = group[p].TfsStackRank; break; }

                        double? next = null;
                        for (int n = i + 1; n < group.Count; n++)
                            if (group[n].TfsStackRank.HasValue) { next = group[n].TfsStackRank; break; }

                        item.TfsStackRank = prev.HasValue && next.HasValue && next.Value - prev.Value > 0.0
                            ? prev.Value + (next.Value - prev.Value) / 2.0   // encaixa entre os vizinhos
                            : prev.HasValue ? prev.Value + step              // depois do anterior
                            : next.HasValue ? next.Value - step              // antes do primeiro ranqueado
                            : baseRank + i * step;                           // grupo inteiro sem rank
                        calculated.Add(item.Name ?? "");
                    }
                    Fill(item.Children);
                }
            }

            Fill(siblings);
            return calculated;
        }

        /// <summary>
        /// Ordem dos irmãos pelo rank do backlog, preservando a posição de quem NÃO tem
        /// rank: o item sem rank herda o rank do irmão ranqueado anterior (fica logo depois
        /// dele) em vez de ser jogado para o fim do grupo — antes, um único item sem rank
        /// no meio da lista descia para o final e a hierarquia saía fora da ordem do TFS.
        /// Público para teste: é a regra que garante "a ordem do cronograma = ordem do TFS".
        /// </summary>
        public static IReadOnlyList<int> OrderSiblingsByBacklogRank(IReadOnlyList<(int Id, double? Rank)> siblings)
        {
            var keys = new List<(int Id, double Key, int Index)>(siblings.Count);
            double? previousRank = null;
            for (int i = 0; i < siblings.Count; i++)
            {
                var rank = siblings[i].Rank;
                if (rank.HasValue) previousRank = rank.Value;
                // Sem nenhum ranqueado antes: fica no começo (onde a consulta o trouxe).
                keys.Add((siblings[i].Id, previousRank ?? double.MinValue, i));
            }

            return keys
                .OrderBy(x => x.Key)
                .ThenBy(x => x.Index) // estável: empate mantém a ordem da consulta
                .Select(x => x.Id)
                .ToList();
        }

        private static void NormalizeIds(System.Collections.ObjectModel.ObservableCollection<ProjectTask> roots)
        {
            int next = 1;
            void Walk(ProjectTask t)
            {
                t.Id = next++;
                foreach (var c in t.Children)
                    Walk(c);
            }
            foreach (var r in roots)
                Walk(r);
        }

        // ── Chamadas REST ────────────────────────────────────────────────────

        public static async Task<string> LoadWorkItemDescriptionAsync(
            TfsConnectionOptions options,
            int workItemId,
            CancellationToken cancellationToken = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var authHeader = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var fields = new List<string> { "System.Description" };
            var items = await LoadWorkItemsAsync(orgBase, authHeader, new[] { workItemId }, fields, cancellationToken, expandRelations: false);

            if (!items.TryGetValue(workItemId, out var item))
                return string.Empty;

            return ToPlainText(item.Description);
        }

        /// <summary>Retorna o HTML original da descrição, sem conversão para texto.</summary>
        public static async Task<string> LoadWorkItemDescriptionHtmlAsync(
            TfsConnectionOptions options,
            int workItemId,
            CancellationToken cancellationToken = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var authHeader = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var fields = new List<string> { "System.Description" };
            var items = await LoadWorkItemsAsync(orgBase, authHeader, new[] { workItemId }, fields, cancellationToken, expandRelations: false);

            if (!items.TryGetValue(workItemId, out var item))
                return string.Empty;

            return item.Description ?? string.Empty;
        }


        public static async Task<List<OnlineChildTaskInfo>> LoadOnlineChildTasksAsync(
            TfsConnectionOptions options,
            int parentWorkItemId,
            CancellationToken cancellationToken = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.OrganizationUrl) ||
                string.IsNullOrWhiteSpace(options.TeamProject) ||
                string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                throw new InvalidOperationException("Conexão TFS incompleta: configure organização, projeto, PAT e lembre o token.");
            if (parentWorkItemId <= 0)
                throw new ArgumentOutOfRangeException(nameof(parentWorkItemId));

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var authHeader = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var edges = await LoadDirectHierarchyEdgesAsync(
                orgBase,
                options.TeamProject,
                authHeader,
                parentWorkItemId,
                cancellationToken);

            var childIds = edges
                .Where(e => e.parent == parentWorkItemId)
                .Select(e => e.child)
                .Distinct()
                .ToList();

            if (childIds.Count == 0)
                return new List<OnlineChildTaskInfo>();

            var fields = new List<string>
            {
                "System.Id",
                "System.Title",
                "System.WorkItemType",
                "System.State",
                "System.AssignedTo",
                "System.IterationPath",
                "System.Tags",
                "System.Description",
                "Microsoft.VSTS.Scheduling.OriginalEstimate",
                "Microsoft.VSTS.Scheduling.CompletedWork",
                "Microsoft.VSTS.Common.StateChangeDate"
            };
            // Datas: os campos sao customizados (Data_Inicio/Data_Fim ou o que estiver configurado),
            // entao o reference name e resolvido no DevOps antes de pedir.
            var startRef = await ResolveStartFieldRefAsync(options, cancellationToken);
            var finishRef = await ResolveFinishFieldRefAsync(options, cancellationToken);
            if (!string.IsNullOrEmpty(startRef)) fields.Add(startRef);
            if (!string.IsNullOrEmpty(finishRef)) fields.Add(finishRef);
            // Data_Inicio/Data_Fim sao DATA, nao instante: o TFS guarda meia-noite UTC. Converter
            // para o fuso local jogava o valor para o dia anterior (14/09 00:00Z vira 13/09 21:00
            // em BRT). Fica a data em UTC mesmo, como fazem os leitores da importacao.
            // StateChangeDate e um INSTANTE (data + hora reais), ao contrario de Data_Inicio/Data_Fim:
            // aqui converter para o fuso local e o certo, e nao o erro que a leitura de data evita.
            static DateTime? ReadInstant(JsonElement f, string refName) =>
                f.ValueKind == JsonValueKind.Object
                && f.TryGetProperty(refName, out var v) && v.ValueKind == JsonValueKind.String
                && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                    ? dt.ToLocalTime() : (DateTime?)null;

            static DateTime? ReadDate(JsonElement f, string? refName) =>
                !string.IsNullOrEmpty(refName) && f.ValueKind == JsonValueKind.Object
                && f.TryGetProperty(refName, out var v) && v.ValueKind == JsonValueKind.String
                && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
                    ? dt.Date : (DateTime?)null;

            var items = await LoadWorkItemsAsync(
                orgBase,
                authHeader,
                childIds,
                fields,
                cancellationToken,
                expandRelations: false);

            var rows = new List<OnlineChildTaskInfo>();
            foreach (var id in childIds)
            {
                if (!items.TryGetValue(id, out var item))
                    continue;

                rows.Add(new OnlineChildTaskInfo(
                    item.Id,
                    item.Title,
                    item.WorkItemType,
                    item.State,
                    item.Tags,
                    ToPlainText(item.Description),
                    await LoadLatestHistoryAsync(orgBase, options.TeamProject, authHeader, item.Id, cancellationToken))
                {
                    AssignedTo = !string.IsNullOrWhiteSpace(item.AssigneeName) ? item.AssigneeName : item.Assignee,
                    EstimateHours = GetDoubleField(item.Fields, "Microsoft.VSTS.Scheduling.OriginalEstimate"),
                    CompletedHours = GetDoubleField(item.Fields, "Microsoft.VSTS.Scheduling.CompletedWork"),
                    StartDate = ReadDate(item.Fields, startRef),
                    FinishDate = ReadDate(item.Fields, finishRef),
                    StateChangeDate = ReadInstant(item.Fields, "Microsoft.VSTS.Common.StateChangeDate"),
                    IterationPath = item.IterationPath ?? ""
                });
            }

            return rows.OrderBy(r => r.Id).ToList();
        }

        private static async Task<List<(int parent, int child)>> LoadDirectHierarchyEdgesAsync(
            string orgBase, string project, AuthenticationHeaderValue auth, int parentId, CancellationToken ct)
        {
            var wiql =
                "SELECT [System.Id] FROM WorkItemLinks " +
                $"WHERE [Source].[System.Id] = {parentId} " +
                "AND [System.Links.LinkType] = 'System.LinkTypes.Hierarchy-Forward' " +
                "MODE(MayContain)";

            var url = $"{orgBase}/{Uri.EscapeDataString(project)}/_apis/wit/wiql?{ApiVersion}";
            var body = JsonSerializer.Serialize(new { query = wiql });

            using var doc = await PostJsonAsync(url, body, auth, ct);
            var edges = new List<(int, int)>();
            if (doc.RootElement.TryGetProperty("workItemRelations", out var rels))
            {
                foreach (var rel in rels.EnumerateArray())
                {
                    if (!rel.TryGetProperty("source", out var source) ||
                        source.ValueKind != JsonValueKind.Object ||
                        !source.TryGetProperty("id", out var sid))
                        continue;
                    if (!rel.TryGetProperty("target", out var target) ||
                        target.ValueKind != JsonValueKind.Object ||
                        !target.TryGetProperty("id", out var tid))
                        continue;

                    edges.Add((sid.GetInt32(), tid.GetInt32()));
                }
            }
            return edges;
        }

        private static async Task<string> LoadLatestHistoryAsync(
            string orgBase,
            string project,
            AuthenticationHeaderValue auth,
            int workItemId,
            CancellationToken ct)
        {
            var url = $"{orgBase}/{Uri.EscapeDataString(project)}/_apis/wit/workItems/{workItemId}/updates?{ApiVersion}";
            using var doc = await GetJsonAsync(url, auth, ct);
            if (!doc.RootElement.TryGetProperty("value", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return string.Empty;

            string fallback = string.Empty;
            foreach (var update in arr.EnumerateArray())
            {
                fallback = BuildUpdateSummary(update);
                if (update.TryGetProperty("fields", out var fields) &&
                    fields.ValueKind == JsonValueKind.Object &&
                    fields.TryGetProperty("System.History", out var history) &&
                    history.ValueKind == JsonValueKind.Object &&
                    history.TryGetProperty("newValue", out var newValue))
                {
                    var text = ToPlainText(newValue.GetString());
                    if (!string.IsNullOrWhiteSpace(text))
                        fallback = text;
                }
            }

            return fallback;
        }

        private static string BuildUpdateSummary(JsonElement update)
        {
            var changedBy = "";
            if (update.TryGetProperty("revisedBy", out var revisedBy) &&
                revisedBy.ValueKind == JsonValueKind.Object)
            {
                changedBy = revisedBy.TryGetProperty("displayName", out var dn)
                    ? dn.GetString() ?? ""
                    : "";
            }

            var changedAt = update.TryGetProperty("revisedDate", out var revisedDate)
                ? revisedDate.GetString() ?? ""
                : "";

            if (!string.IsNullOrWhiteSpace(changedBy) && !string.IsNullOrWhiteSpace(changedAt))
                return $"{changedBy} em {changedAt}";
            if (!string.IsNullOrWhiteSpace(changedBy))
                return changedBy;
            return changedAt;
        }

        // Cache por organização do mapa nome→referenceName dos campos (estável na sessão);
        // evita uma chamada extra de API por Story no fetch das Tasks filhas.
        private static readonly Dictionary<string, Dictionary<string, string>> FieldMapCache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Limpa os caches de metadados do DevOps (mapa e tipo de campos). Chamado quando a
        /// configuração muda — organização, projeto ou PAT novo não devem reaproveitar nada
        /// lido com a conexão anterior.
        /// </summary>
        public static void ResetMetadataCaches()
        {
            lock (FieldMapCache)  FieldMapCache.Clear();
            lock (FieldTypeCache) FieldTypeCache.Clear();
            // Tambem zera os reference names resolvidos, inclusive o cache em disco: sem isso
            // trocar o campo configurado continuaria valendo o valor antigo entre execucoes.
            lock (_startRefCache)  _startRefCache.Clear();
            lock (_finishRefCache) _finishRefCache.Clear();
            lock (_percRefCache)   _percRefCache.Clear();
            _fieldRefDisk = null;
            try { if (System.IO.File.Exists(FieldRefCachePath)) System.IO.File.Delete(FieldRefCachePath); }
            catch { /* limpar cache nunca pode derrubar a operacao */ }
        }

        private static async Task<Dictionary<string, string>> LoadFieldMapCachedAsync(
            string orgBase, AuthenticationHeaderValue auth, CancellationToken ct)
        {
            lock (FieldMapCache)
                if (FieldMapCache.TryGetValue(orgBase, out var cached))
                    return cached;
            var map = await LoadFieldMapAsync(orgBase, auth, ct);
            lock (FieldMapCache)
                FieldMapCache[orgBase] = map;
            return map;
        }

        private static async Task<Dictionary<string, string>> LoadFieldMapAsync(
            string orgBase, AuthenticationHeaderValue auth, CancellationToken ct)
        {
            var url = $"{orgBase}/_apis/wit/fields?{ApiVersion}";
            using var doc = await GetJsonAsync(url, auth, ct);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("value", out var arr))
            {
                foreach (var f in arr.EnumerateArray())
                {
                    var name = f.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var refName = f.TryGetProperty("referenceName", out var r) ? r.GetString() : null;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(refName)) continue;

                    map[Normalize(name)] = refName!;
                    // Tipo declarado no processo (boolean, string, integer...): usado para gravar
                    // o valor no formato certo mesmo quando o campo ainda está vazio no item.
                    if (f.TryGetProperty("type", out var t) && t.GetString() is { } tp)
                        types[refName!] = tp;
                }
            }
            lock (FieldTypeCache) FieldTypeCache[orgBase] = types;
            return map;
        }

        /// <summary>Tipo declarado de cada campo (por referenceName), por organização.</summary>
        private static readonly Dictionary<string, Dictionary<string, string>> FieldTypeCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static bool IsBooleanField(string orgBase, string? refName)
        {
            if (string.IsNullOrEmpty(refName)) return false;
            lock (FieldTypeCache)
                return FieldTypeCache.TryGetValue(orgBase, out var types)
                    && types.TryGetValue(refName!, out var t)
                    && string.Equals(t, "boolean", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Carrega a arvore de iterations (sprints) do team project. Cada sprint com
        /// startDate vira um <see cref="Sprint"/> com nome (folha), caminho completo
        /// (System.IterationPath, ex.: "Projeto\\Pasta\\Sprint"), inicio e fim. A
        /// numeracao sequencial (1..N) e atribuida depois, na ordem cronologica.
        /// </summary>
        /// <summary>Lê o processo do Team Project (Agile/Scrum/CMMI/Basic) a partir das opções
        /// de conexão. Devolve null se indisponível. Usado pelo Discovery do Portfólio.</summary>
        public static async Task<string?> GetProcessAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            if (options == null || string.IsNullOrWhiteSpace(options.OrganizationUrl)
                || string.IsNullOrWhiteSpace(options.TeamProject)
                || string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                return null;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            return await LoadProcessNameAsync(orgBase, options.TeamProject, auth, ct);
        }

        /// <summary>Lê o processo do Team Project (Agile, Scrum, CMMI, Basic) via API de
        /// projetos: capabilities.processTemplate.templateName. Devolve null se indisponível.</summary>
        private static async Task<string?> LoadProcessNameAsync(
            string orgBase, string project, AuthenticationHeaderValue auth, CancellationToken ct)
        {
            var url = $"{orgBase}/_apis/projects/{Uri.EscapeDataString(project)}?includeCapabilities=true&{ApiVersion}";
            try
            {
                using var doc = await GetJsonAsync(url, auth, ct);
                if (doc.RootElement.TryGetProperty("capabilities", out var caps)
                    && caps.TryGetProperty("processTemplate", out var pt)
                    && pt.TryGetProperty("templateName", out var name)
                    && name.ValueKind == JsonValueKind.String)
                {
                    var n = name.GetString();
                    return string.IsNullOrWhiteSpace(n) ? null : n!.Trim();
                }
            }
            catch { /* sem acesso a capabilities: segue sem o processo */ }
            return null;
        }

        private static async Task<List<Sprint>> LoadIterationsAsync(
            string orgBase, string project, AuthenticationHeaderValue auth, CancellationToken ct)
        {
            var list = new List<Sprint>();
            var url = $"{orgBase}/{Uri.EscapeDataString(project)}/_apis/wit/classificationnodes/iterations?$depth=10&{ApiVersion}";

            JsonDocument doc;
            try { doc = await GetJsonAsync(url, auth, ct); }
            catch { return list; } // sem datas de sprint, cai no inicio do projeto

            using (doc)
                Walk(doc.RootElement, null, list);

            return list;

            static void Walk(JsonElement node, string? prefix, List<Sprint> acc)
            {
                var name = node.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(name)) return;

                var path = string.IsNullOrEmpty(prefix) ? name : prefix + "\\" + name;

                if (node.TryGetProperty("attributes", out var attrs) &&
                    attrs.ValueKind == JsonValueKind.Object &&
                    attrs.TryGetProperty("startDate", out var sd) &&
                    sd.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(sd.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
                {
                    DateTime end = start.Date;
                    if (attrs.TryGetProperty("finishDate", out var fd) &&
                        fd.ValueKind == JsonValueKind.String &&
                        DateTime.TryParse(fd.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var finish))
                    {
                        // DevOps retorna finishDate como dia seguinte exclusivo; subtrai 1 para o último dia inclusivo.
                        var finishDay = finish.Date;
                        end = finishDay > start.Date ? finishDay.AddDays(-1) : finishDay;
                    }

                    acc.Add(new Sprint
                    {
                        DisplayName = name,
                        Path = path,
                        Start = start.Date,
                        End = end
                    });
                }

                if (node.TryGetProperty("children", out var children) &&
                    children.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in children.EnumerateArray())
                        Walk(child, path, acc);
                }
            }
        }

        /// <summary>
        /// Retorna as sprints que devem aparecer no projeto:
        /// (1) Todas efetivamente usadas pelos work items importados.
        /// (2) Sprints futuras cujo início está dentro de <paramref name="futureSprintDays"/>
        ///     dias a partir de hoje — permite ao usuário mover tarefas para sprints
        ///     que ainda não têm itens associados. 0 = só as usadas.
        /// </summary>
        private static List<Sprint> SelectUsedSprints(
            IEnumerable<WorkItem> items, List<Sprint> allSprints, int futureSprintDays = 90)
        {
            // Sprints referenciadas por Feature/Story
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in items)
                if (IsFeatureOrStoryType(it.WorkItemType) && !string.IsNullOrWhiteSpace(it.IterationPath))
                    used.Add(it.IterationPath.Trim());

            // Sprints futuras dentro da janela configurada
            IEnumerable<Sprint> candidates = allSprints.Where(s => s.Path != null && used.Contains(s.Path!));
            if (futureSprintDays > 0)
            {
                var horizon = DateTime.Today.AddDays(futureSprintDays);
                var future = allSprints.Where(s =>
                    s.Path != null &&
                    !used.Contains(s.Path!) &&
                    s.Start != default &&
                    s.Start.Date >= DateTime.Today &&
                    s.Start.Date <= horizon.Date);
                candidates = candidates.Concat(future);
            }

            return NumberSprints(candidates);
        }

        private static bool IsFeatureOrStoryType(string? type) =>
            string.Equals(type, "Feature", StringComparison.OrdinalIgnoreCase) ||
            IsStoryType(type);

        // Filho direto do work item raiz que vira ramo do cronograma. Sai do MAPA DE NIVEIS, e
        // nao de nomes literais: organizacao que batizou o tipo de "Epico" ou "Iniciativa" tinha
        // os ramos descartados aqui, em silencio — o mesmo vicio que o EPIC_GROUP expos no
        // BuildBranch.
        /// <summary>
        /// O campo devolvido pelo DevOps e o campo PROCURADO sao o mesmo?
        ///
        /// O DevOps devolve o reference name ("Custom.EPIC_TYPE"), e a configuracao guarda o nome
        /// amigavel ("EPIC_TYPE"). Comparar pelo sufixo resolve os dois casos sem precisar do mapa
        /// de campos, que nem sempre esta carregado onde a comparacao e feita.
        /// </summary>
        private static bool NomeDeCampoCasa(string? refName, string? procurado)
        {
            if (string.IsNullOrWhiteSpace(refName) || string.IsNullOrWhiteSpace(procurado)) return false;
            var r = refName!.Trim();
            var p = procurado!.Trim();
            return string.Equals(r, p, StringComparison.OrdinalIgnoreCase)
                || r.EndsWith("." + p, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsImportRootType(string? type) =>
            IsStoryType(type)
            || NxLevelMap.Current.LevelOf(type) is NxLevel.Epic or NxLevel.Feature;

        public static bool IsStoryTypePublic(string? type) => IsStoryType(type);

        // Nome do tipo no board: normaliza para comparar sem acento, sem caixa e sem espaços
        // (processos customizados usam "Épico", "Epico", "Projeto"...). Serve para decidir a
        // COLUNA do item na visão Projeto & Story.
        private static string NormalizeTypeName(string? type)
        {
            if (string.IsNullOrWhiteSpace(type)) return "";
            var form = type.Trim().ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
            var sb = new StringBuilder(form.Length);
            foreach (var ch in form)
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch)
                    != System.Globalization.UnicodeCategory.NonSpacingMark && !char.IsWhiteSpace(ch))
                    sb.Append(ch);
            return sb.ToString();
        }

        // Os tres reconhecimentos de nivel abaixo liam nome fixo no codigo. Agora perguntam ao
        // <see cref="NxLevelMap"/>, que e configuravel: quem batizou o tipo de "Iniciativa" ou
        // "Produto" deixa de precisar de recompilacao. Os nomes de fabrica do mapa sao os mesmos
        // que estavam aqui, entao quem nao configurar nada nao ve diferenca.

        /// <summary>Tipo de nível Feature para a coluna Feature do board.</summary>
        public static bool IsBoardFeatureType(string? type) =>
            NxLevelMap.Current.Is(type, NxLevel.Feature);

        /// <summary>Tipo de nível EPIC para a coluna EPIC do board.</summary>
        public static bool IsBoardEpicType(string? type) =>
            NxLevelMap.Current.Is(type, NxLevel.Epic);

        /// <summary>Tipo do work item "Project" (container do portfólio) para a coluna Projeto.</summary>
        public static bool IsBoardProjectType(string? type) =>
            NxLevelMap.Current.Is(type, NxLevel.Project);

        /// <summary>Tipo EPIC (o campo EPIC_TYPE só existe nesse nível).</summary>
        public static bool IsEpicType(string? type)
            => string.Equals(type?.Trim(), "Epic", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Limita a prioridade da Task à faixa em vigor: padrão do DevOps (1–4) ou a faixa
        /// personalizada da configuração TFS, quando habilitada. Valor acima do que o
        /// processo do DevOps aceita causa erro na gravação — o erro aparece no log do sync.
        /// </summary>
        public static int ClampTaskPriority(TfsConnectionOptions? options, int priority)
            => TaskPriorityRange.FromOptions(options).Clamp(priority);
        public static bool IsTaskTypePublic(string? type)  => IsTaskType(type);

        /// <summary>Busca no DevOps as Tasks de cada Story do projeto e grava/atualiza o resumo de
        /// alocação (dono + horas). Best-effort: falha de uma Story não interrompe. Pula Stories
        /// com DevopsTaskCount == 0 (sabidamente sem tasks) para evitar rede desnecessária.</summary>
        public static async Task UpdateTaskAllocationSummariesAsync(
            Project project, TfsConnectionOptions options,
            IProgress<string>? progress = null, CancellationToken ct = default)
        {
            var stories = FlattenTasks(project.Tasks)
                .Where(t => IsStoryType(t.TfsType) && t.TfsId is > 0 && t.DevopsTaskCount != 0)
                .ToList();
            for (int i = 0; i < stories.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var story = stories[i];
                progress?.Report($"Resumo de tasks {i + 1}/{stories.Count}...");
                try
                {
                    var tasks = await FetchChildTasksFromDevOpsAsync(options, story.TfsId!.Value, ct);
                    story.TaskAllocations = tasks != null && tasks.Count > 0
                        ? BuildTaskAllocationSummary(tasks)
                        : new List<TaskAllocationSummary>();
                }
                catch { /* uma Story falhar não interrompe */ }
            }
        }

        private static IEnumerable<ProjectTask> FlattenTasks(IEnumerable<ProjectTask> tasks)
        {
            foreach (var t in tasks)
            {
                yield return t;
                foreach (var c in FlattenTasks(t.Children)) yield return c;
            }
        }

        /// <summary>Monta o resumo de alocação (recurso → horas) a partir das Tasks do DevOps de
        /// uma Story. Horas por task: Closed → Completed (HH Atual); senão → Estimate. Agrupa por
        /// responsável (usa o displayName quando houver). Task sem responsável é ignorada.</summary>
        public static List<TaskAllocationSummary> BuildTaskAllocationSummary(IEnumerable<DevOpsTaskInfo> tasks)
        {
            // Agrupa por recurso + estado (para permitir filtrar por estado ao ler o resumo).
            var byKey = new Dictionary<(string Resource, string State), (double Hours, int Tasks)>();
            foreach (var t in tasks ?? Enumerable.Empty<DevOpsTaskInfo>())
            {
                // Com o campo de aprovação habilitado na configuração TFS, Task não aprovada
                // NÃO entra no resumo: ela só existe no planejamento (Task Plan) até ser
                // aprovada/sincronizada. Campo desligado ou ausente → Approved == null → conta.
                if (t.Approved != null && !IsApprovedValue(t.Approved)) continue;

                var resource = !string.IsNullOrWhiteSpace(t.AssignedToDisplay) ? t.AssignedToDisplay!.Trim()
                             : !string.IsNullOrWhiteSpace(t.AssignedTo) ? t.AssignedTo!.Trim()
                             : null;
                if (resource == null) continue;

                double hours = IsClosedState(t.State) ? t.CompletedHours : t.EstimatedHours;
                if (hours <= 0) continue;

                var key = (resource, State: NormalizeTaskState(t.State));
                byKey.TryGetValue(key, out var acc);
                byKey[key] = (acc.Hours + hours, acc.Tasks + 1);
            }
            return byKey
                .Select(kv => new TaskAllocationSummary
                {
                    Resource = kv.Key.Resource,
                    State    = kv.Key.State,
                    Hours    = kv.Value.Hours,
                    Tasks    = kv.Value.Tasks
                })
                .OrderByDescending(a => a.Hours)
                .ToList();
        }

        /// <summary>
        /// HH Restante (EstimatedHours) de um item no import principal (BuildStory).
        /// Item encerrado sem RemainingWork explícito NÃO tem restante (retorna null): o esforço
        /// já está no HH Atual (CompletedWork); usar o estimado como restante contaria as horas
        /// duas vezes (o AbsorbRemainingHoursWhenComplete somaria o estimado no HH Atual). Em
        /// andamento/nova, o restante é o valor planejado (RemainingWork ou esforço).
        /// </summary>
        public static double? ResolveImportRemainingHours(double? remainingWork, double? plannedHours, bool isClosed)
            => isClosed ? remainingWork : plannedHours;

        /// <summary>
        /// HH de uma Task do DevOps para o cronograma: (Atual, Restante).
        /// Fechada (% >= 100): Restante = 0 e o esforço vem do CompletedWork (ou do Original,
        /// se não houve apontamento). O HH Original NÃO pode virar "restante" numa task fechada:
        /// o AbsorbRemainingHoursWhenComplete somaria o Original em cima do Atual e dobraria as
        /// horas (ex.: Completed 30 + Original 30 => 60). Em andamento/nova, mantém Original como
        /// restante e Completed como atual.
        /// </summary>
        public static (double? Current, double? Estimated) ResolveTaskScheduleHours(
            double originalEstimate, double completedWork, double percentComplete)
        {
            bool closed = percentComplete >= 100;
            double? estimated = closed
                ? (double?)null
                : (originalEstimate > 0 ? originalEstimate : (double?)null);
            double? current = completedWork > 0
                ? completedWork
                : (closed && originalEstimate > 0 ? originalEstimate : (double?)null);
            return (current, estimated);
        }

        /// <summary>Converte a descrição HTML do work item em texto puro (para exibir em grade/planilha).
        /// O HTML original permanece no DevOps — este texto é só para leitura.</summary>
        public static string ToPlainTextPublic(string? html) => ToPlainText(html);

        /// <summary>Indica se a descrição HTML tem conteúdo que se perderia ao regravar como texto
        /// puro (imagem, tabela, lista, link ou anexo). Usado para bloquear a gravação vinda de
        /// telas em grade/planilha, que só conhecem o texto.</summary>
        public static bool HasRichDescriptionContent(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return false;
            return Regex.IsMatch(html, @"<\s*(img|table|tr|td|ul|ol|li|a|video|iframe|object|embed)\b",
                RegexOptions.IgnoreCase);
        }

        /// <summary>Converte texto puro em HTML simples (um &lt;div&gt; por linha), no formato que o
        /// DevOps usa no campo Description.</summary>
        public static string PlainTextToSimpleHtml(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            return string.Concat(lines.Select(l => $"<div>{System.Net.WebUtility.HtmlEncode(l)}</div>"));
        }

        /// <summary>
        /// Data de início na importação. O planejamento por fila (pessoa/sprint) só vale para o
        /// que ainda NÃO começou: item encerrado, em andamento ou com % de conclusão > 0 mantém
        /// o Data_Inicio real do DevOps — senão o cronograma empurraria para o futuro um
        /// trabalho já executado. A tag de data negociada fixa a data em qualquer estado.
        /// </summary>
        /// <summary>
        /// Normaliza o valor do campo EPIC_TYPE: só "BACKLOG" muda o comportamento; qualquer
        /// outro valor (inclusive vazio ou o campo desligado) é tratado como DELIVERY.
        /// </summary>
        public static string? NormalizeEpicType(string? raw)
        {
            var v = raw?.Trim();
            if (string.IsNullOrEmpty(v)) return null;
            // EPIC_GROUP e um valor POR DIREITO, nao um Delivery com outro nome. Sem esta linha
            // ele virava DELIVERY ao entrar no cronograma: o arrasto para dentro do grupo era
            // recusado (o alvo deixava de ser grupo) e, pior, o sync devolvia DELIVERY para o
            // campo EPIC_TYPE do DevOps, apagando a classificacao do item.
            if (EpicTypes.IsGroup(v)) return EpicTypes.Group;
            return EpicTypes.IsBacklog(v) ? EpicTypes.Backlog : EpicTypes.Delivery;
        }

        /// <summary>
        /// Puxa para o início do projeto o que ainda não começou e cairia antes dele. Atividade
        /// iniciada ou concluída passa direto: replanejar o passado seria reescrevê-lo.
        /// </summary>
        public static DateTime NaoAntesDoProjeto(
            DateTime inicio, DateTime inicioDoProjeto, string? state, double percentComplete)
        {
            if (ScheduleDates.IsMissing(inicioDoProjeto)) return inicio;
            bool jaComecou = IsClosedState(state) || IsActiveState(state) || percentComplete > 0;
            return jaComecou || inicio.Date >= inicioDoProjeto.Date ? inicio : inicioDoProjeto.Date;
        }

        public static DateTime ResolveImportStart(
            DateTime? explicitStart, DateTime queueStart, bool hasFixedStartTag,
            string? state, double percentComplete = 0)
        {
            if (explicitStart is not { } start) return queueStart;

            // Trabalho já iniciado ou encerrado tem data REAL: só muda se o usuário fixar outra
            // data (tag de data negociada). O planejamento por fila vale para o que não começou.
            bool alreadyStarted = IsClosedState(state) || IsActiveState(state) || percentComplete > 0;
            return hasFixedStartTag || alreadyStarted ? start : queueStart;
        }

        public static double PercentCompleteFromState(
            string? state,
            double completedHours = 0,
            double estimatedHours = 0)
        {
            if (IsClosedState(state) || string.Equals(state?.Trim(), "Removed", StringComparison.OrdinalIgnoreCase))
                return 100;

            if (IsNewState(state))
                return 0;

            if (completedHours > 0 && estimatedHours > 0)
                return Math.Min(100, completedHours / estimatedHours * 100);

            // Active sem horas: a Task inicia com 10% (marca "começou").
            return IsActiveState(state) ? 10 : 0;
        }

        public static bool ShouldBlockManualStoryCompletionWithoutDevOpsTasks(
            ProjectTask? task,
            double requestedPercentComplete,
            bool enforceStoryCompletionWithTasks = true)
        {
            if (!enforceStoryCompletionWithTasks || task == null || requestedPercentComplete < 100)
                return false;

            return task.TfsId is > 0
                   && IsStoryType(task.TfsType)
                   && (task.DevopsTaskCount ?? 0) <= 0;
        }

        public static DateTime? GetTfsFinishDateForTests(ProjectTask task) => GetTfsFinishDate(task);
        public static int ResolveDesiredParentForTests(ProjectTask task, int rootWorkItemId) =>
            ResolveDesiredParent(task, rootWorkItemId);

        public static List<object> BuildCreateOpsForTests(
            ProjectTask task,
            int parentId,
            Dictionary<int, ProjectTask> tasksById,
            bool syncPredecessorLinks = true) =>
            BuildCreateOps(task, parentId, "https://dev.azure.com/test", null, null, null, tasksById, syncPredecessorLinks);

        public static void RepositionMarcosAfterPredecessorsForTests(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> roots) =>
            RepositionMarcosAfterPredecessors(roots);

        public static List<int> ApplyTfsPredecessorsForTests(
            System.Collections.ObjectModel.ObservableCollection<ProjectTask> roots,
            List<(int predecessor, int successor)> depLinks) =>
            ApplyTfsPredecessors(roots, depLinks);

        /// <summary>
        /// Busca os HH das Tasks filhas usando o campo padrão Microsoft.VSTS.Scheduling.OriginalEstimate.
        /// </summary>
        public sealed class ChildTaskHoursResult
        {
            public double TotalHours { get; init; }
            public int TaskCount { get; init; }
            public List<string> TasksWithoutHours { get; init; } = [];
        }

        public sealed class DevOpsTaskInfo
        {
            public int TfsId { get; init; }
            public string Title { get; init; } = "";
            public double EstimatedHours { get; init; }
            public double CompletedHours { get; init; }
            public double? AllocationPercent { get; init; }
            public DateTime? StartDate { get; init; }
            public bool StartFixed { get; init; }
            public double PercentComplete { get; init; }
            public string? AssignedTo { get; init; }
            public string? AssignedToDisplay { get; init; }
            public int Priority { get; init; } = 5;
            public string? State { get; init; }
            public string? Description { get; init; }
            public string? Activity { get; init; }
            public string? Tags { get; init; }
            /// <summary>Sprint (System.IterationPath) da Task no DevOps.</summary>
            public string? IterationPath { get; init; }
            public double? BacklogRank { get; init; }
            /// <summary>Data de criação (System.CreatedDate) do work item no DevOps, se disponível.</summary>
            public DateTime? CreatedDate { get; init; }
            /// <summary>Quantidade de comentários (tramites) do work item — evita buscar o último quando é zero.</summary>
            public int CommentCount { get; init; }
            /// <summary>Valor do campo de aprovação configurado (opcional). Null = campo desligado
            /// na configuração TFS ou inexistente no processo do DevOps.</summary>
            public string? Approved { get; init; }
        }

        public sealed record CommentEntry(string Author, DateTime? Date, string Html);

        /// <summary>Histórico de trâmites (comentários/discussão) do work item, do mais novo ao mais
        /// antigo, com autor/data e o HTML (com imagens). Lista vazia se não houver.</summary>
        public static async Task<System.Collections.Generic.List<CommentEntry>> GetWorkItemCommentsAsync(
            TfsConnectionOptions options, int tfsId, CancellationToken ct = default)
        {
            var list = new System.Collections.Generic.List<CommentEntry>();
            if (tfsId <= 0) return list;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            var url = $"{orgBase}/{Uri.EscapeDataString(options.TeamProject)}/_apis/wit/workItems/{tfsId}/comments?api-version=7.1-preview.3";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("comments", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var c in arr.EnumerateArray())
            {
                var html = c.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                var author = c.TryGetProperty("createdBy", out var cb) && cb.ValueKind == JsonValueKind.Object
                    && cb.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";
                DateTime? date = c.TryGetProperty("createdDate", out var cd) && cd.ValueKind == JsonValueKind.String
                    && DateTime.TryParse(cd.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d)
                    ? d.ToLocalTime() : (DateTime?)null;
                list.Add(new CommentEntry(author, date, html));
            }
            list.Sort((a, b) => Nullable.Compare(b.Date, a.Date)); // mais novo primeiro
            return list;
        }

        /// <summary>Último comentário (discussão/tramite) do work item, em texto plano; null se não houver.</summary>
        public static async Task<string?> GetLastWorkItemCommentAsync(
            TfsConnectionOptions options, int tfsId, CancellationToken ct = default)
        {
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            // A API de comentários é por projeto e só existe na versão preview.
            var url = $"{orgBase}/{Uri.EscapeDataString(options.TeamProject)}/_apis/wit/workItems/{tfsId}/comments?api-version=7.1-preview.3";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("comments", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            string? lastText = null;
            DateTime lastDate = DateTime.MinValue;
            foreach (var c in arr.EnumerateArray())
            {
                var text = c.TryGetProperty("text", out var tp) ? tp.GetString() : null;
                var date = c.TryGetProperty("createdDate", out var dp)
                    && DateTime.TryParse(dp.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal, out var d) ? d : DateTime.MinValue;
                if (text != null && date >= lastDate) { lastDate = date; lastText = text; }
            }
            return lastText;
        }

        /// <summary>
        /// Registra <paramref name="text"/> como comentário (tramite) do work item, mas só
        /// quando difere do último comentário (comparação em texto plano, sem HTML).
        /// Retorna true se registrou.
        /// </summary>
        public static async Task<bool> AddWorkItemCommentIfChangedAsync(
            TfsConnectionOptions options, int tfsId, string text, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(text) || tfsId <= 0) return false;

            var last = await GetLastWorkItemCommentAsync(options, tfsId, ct);
            // Com imagem, comparar so o texto plano daria "igual" para dois prints diferentes
            // (ambos viram string vazia) e o segundo nunca seria postado.
            var sameAsLast = last != null && (
                ((last.Contains("<img", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("<img", StringComparison.OrdinalIgnoreCase))
                    ? string.Equals(last.Trim(), text.Trim(), StringComparison.Ordinal)
                    : string.Equals(NormalizeCommentText(last), NormalizeCommentText(text), StringComparison.OrdinalIgnoreCase)));
            if (sameAsLast)
                return false;

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            var url = $"{orgBase}/{Uri.EscapeDataString(options.TeamProject)}/_apis/wit/workItems/{tfsId}/comments?api-version=7.1-preview.3";
            var body = JsonSerializer.Serialize(new { text = text.Trim() });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }

        /// <summary>
        /// Um tramite tem conteudo quando sobra TEXTO ou quando ha IMAGEM. Olhar so o texto plano
        /// fazia o tramite que era so print ser tratado como vazio e descartado antes de sair do NX.
        /// </summary>
        public static bool HasCommentContent(string? html)
            => !string.IsNullOrWhiteSpace(NormalizeCommentText(html))
               || (html ?? "").Contains("<img", StringComparison.OrdinalIgnoreCase);

        /// <summary>Texto plano do comentário: remove tags HTML, decodifica entidades e colapsa espaços.</summary>
        public static string NormalizeCommentText(string? html)
        {
            var text = Regex.Replace(html ?? "", "<[^>]+>", " ");
            text = System.Net.WebUtility.HtmlDecode(text);
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        /// <summary>Registra a Observação da planilha (PlanObservation) como tramite assim que a
        /// Task ganha o ID do TFS. Falha de rede não interrompe o sync (fica registrada no log).</summary>
        private static async Task PostPlanObservationAsync(
            TfsConnectionOptions options, ProjectTask task, SyncReport report, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(task.PlanObservation) || task.TfsId is not > 0) return;
            try
            {
                if (await AddWorkItemCommentIfChangedAsync(options, task.TfsId.Value, task.PlanObservation!, ct))
                    report.LogSuccess($"Task - #{task.TfsId} ({task.Name}): observação registrada como tramite.");
            }
            catch (Exception ex)
            {
                report.LogError($"Task - #{task.TfsId} ({task.Name}): falha ao registrar a observação como tramite: {ex.Message}");
            }
        }

        /// <summary>
        /// Busca todas as Tasks filhas de um work item pai no DevOps.
        /// </summary>
        /// <summary>Títulos (System.Title) de work items por ID — usado pelo Refresh do Task Plan
        /// para atualizar os nomes de EPIC/Feature/Story a partir do TFS.</summary>
        public static async Task<Dictionary<int, string>> FetchWorkItemTitlesAsync(
            TfsConnectionOptions options, IEnumerable<int> ids, CancellationToken ct = default)
        {
            var result = new Dictionary<int, string>();
            var idList = (ids ?? Enumerable.Empty<int>()).Where(i => i > 0).Distinct().ToList();
            if (idList.Count == 0 || options == null
                || string.IsNullOrWhiteSpace(options.OrganizationUrl)
                || string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                return result;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            var items = await LoadWorkItemsAsync(orgBase, auth, idList,
                new List<string> { "System.Id", "System.Title" }, ct, expandRelations: false);
            foreach (var kv in items)
                if (!string.IsNullOrWhiteSpace(kv.Value.Title))
                    result[kv.Key] = kv.Value.Title;
            return result;
        }

        /// <summary>Responsável atual (nome de exibição e e-mail/uniqueName) de cada work item.</summary>
        public static async Task<Dictionary<int, (string Display, string Email)>> FetchWorkItemAssigneesAsync(
            TfsConnectionOptions options, IEnumerable<int> ids, CancellationToken ct = default)
        {
            var result = new Dictionary<int, (string, string)>();
            var idList = (ids ?? Enumerable.Empty<int>()).Where(i => i > 0).Distinct().ToList();
            if (idList.Count == 0 || options == null
                || string.IsNullOrWhiteSpace(options.OrganizationUrl)
                || string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                return result;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            var items = await LoadWorkItemsAsync(orgBase, auth, idList,
                new List<string> { "System.Id", "System.AssignedTo" }, ct, expandRelations: false);
            foreach (var kv in items)
                result[kv.Key] = (kv.Value.AssigneeName ?? "", kv.Value.AssigneeEmail ?? "");
            return result;
        }

        public static async Task<List<DevOpsTaskInfo>?> FetchChildTasksFromDevOpsAsync(
            TfsConnectionOptions options, int parentTfsId, CancellationToken ct = default)
        {
            if (options == null || parentTfsId <= 0) return null;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth    = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // 1. Busca o pai com relações
            var parentUrl = $"{orgBase}/_apis/wit/workitems/{parentTfsId}?$expand=relations&{ApiVersion}";
            using var parentReq = new HttpRequestMessage(HttpMethod.Get, parentUrl);
            parentReq.Headers.Authorization = auth;
            parentReq.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            using var parentResp = await Http.SendAsync(parentReq, ct);
            if (!parentResp.IsSuccessStatusCode) return null;

            var parentJson = await parentResp.Content.ReadAsStringAsync(ct);
            using var parentDoc = JsonDocument.Parse(parentJson);
            var childIds = new List<int>();
            if (parentDoc.RootElement.TryGetProperty("relations", out var rels))
            {
                foreach (var rel in rels.EnumerateArray())
                {
                    if (!rel.TryGetProperty("rel", out var relType)) continue;
                    if (!string.Equals(relType.GetString(), "System.LinkTypes.Hierarchy-Forward", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!rel.TryGetProperty("url", out var urlProp)) continue;
                    if (int.TryParse((urlProp.GetString() ?? "").Split('/').LastOrDefault(), out var cid))
                        childIds.Add(cid);
                }
            }
            if (childIds.Count == 0) return [];

            // 2. Busca os filhos em batch com os campos necessários
            const string OrigEstRef      = "Microsoft.VSTS.Scheduling.OriginalEstimate";
            const string CompletedRef    = "Microsoft.VSTS.Scheduling.CompletedWork";
            var ids = string.Join(",", childIds);
            const string ActivityRef = "Microsoft.VSTS.Common.Activity";

            // % conclusão (Perc_Conclusao): a Task também tem o campo custom no DevOps.
            string? percConcRef = null;
            string? percAlocRef = null;
            string? startRef = null;
            Dictionary<string, string>? fieldMap = null;
            try
            {
                fieldMap = await LoadFieldMapCachedAsync(orgBase, auth, ct);
                percConcRef = ResolveField(fieldMap, options.PercConclusaoFieldName, PercConclusaoFieldNames);
                percAlocRef = ResolveField(fieldMap, options.PercAlocFieldName, PercAlocFieldNames);
                startRef = ResolveField(fieldMap, options.StartFieldName, StartFieldNames);
            }
            catch { /* sem o campo, cai no cálculo por estado/horas */ }

            // Campo de aprovação da Task (opcional, configurável na tela TFS/DevOps).
            string? approvedRef = null;
            if (options.ApprovedFieldEnabled && !string.IsNullOrWhiteSpace(options.ApprovedFieldName))
            {
                try
                {
                    fieldMap ??= await LoadFieldMapCachedAsync(orgBase, auth, ct);
                    approvedRef = ResolveField(fieldMap, options.ApprovedFieldName, new[] { options.ApprovedFieldName, "Approved", "Aprovado" });
                }
                catch { /* campo inexistente no processo: segue sem ele */ }
            }

            var fields = $"System.Id,System.Title,System.WorkItemType,System.State,System.AssignedTo,System.IterationPath,System.Description,System.CreatedDate,System.CommentCount,System.Tags,{OrigEstRef},{CompletedRef},Microsoft.VSTS.Common.Priority,Microsoft.VSTS.Common.StackRank,Microsoft.VSTS.Common.BacklogPriority,{ActivityRef}";
            if (percConcRef != null) fields += $",{percConcRef}";
            if (percAlocRef != null && !string.Equals(percAlocRef, percConcRef, StringComparison.OrdinalIgnoreCase)) fields += $",{percAlocRef}";
            if (startRef != null) fields += $",{startRef}";
            if (approvedRef != null) fields += $",{approvedRef}";
            var batchUrl = $"{orgBase}/_apis/wit/workitems?ids={ids}&fields={fields}&{ApiVersion}";
            using var batchReq = new HttpRequestMessage(HttpMethod.Get, batchUrl);
            batchReq.Headers.Authorization = auth;
            batchReq.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            using var batchResp = await Http.SendAsync(batchReq, ct);
            if (!batchResp.IsSuccessStatusCode) return null;

            var batchJson = await batchResp.Content.ReadAsStringAsync(ct);
            using var batchDoc = JsonDocument.Parse(batchJson);

            var result = new List<DevOpsTaskInfo>();
            if (batchDoc.RootElement.TryGetProperty("value", out var values))
            {
                foreach (var item in values.EnumerateArray())
                {
                    if (!item.TryGetProperty("fields", out var f)) continue;
                    if (!f.TryGetProperty("System.WorkItemType", out var wt) || !IsTaskType(wt.GetString())) continue;

                    var tid       = f.TryGetProperty("System.Id",    out var ip) ? ip.GetInt32() : 0;
                    var title     = f.TryGetProperty("System.Title", out var tp) ? tp.GetString() ?? "" : "";
                    var state     = f.TryGetProperty("System.State", out var sp) ? sp.GetString() : null;

                    // Ignora atividades removidas
                    if (string.Equals(state, "Removed", StringComparison.OrdinalIgnoreCase)) continue;

                    var hours     = f.TryGetProperty(OrigEstRef,   out var hp) && hp.ValueKind == JsonValueKind.Number ? hp.GetDouble() : 0;
                    var completed = f.TryGetProperty(CompletedRef, out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetDouble() : 0;
                    var allocationPercent = percAlocRef != null && GetDoubleField(f, percAlocRef) is { } alocValue && alocValue > 0
                        ? alocValue
                        : (double?)null;
                    var prio      = f.TryGetProperty("Microsoft.VSTS.Common.Priority", out var pp) && pp.ValueKind == JsonValueKind.Number ? pp.GetInt32() : 5;
                    string? assignee = null;
                    string? assigneeDisplay = null;
                    if (f.TryGetProperty("System.AssignedTo", out var at))
                    {
                        if (at.ValueKind == JsonValueKind.Object)
                        {
                            assignee        = at.TryGetProperty("uniqueName",   out var un) ? un.GetString() : null;
                            assigneeDisplay = at.TryGetProperty("displayName",  out var dn) ? dn.GetString() : assignee;
                        }
                        else
                        {
                            assignee = assigneeDisplay = at.GetString();
                        }
                    }

                    // Perc_Conclusao explícito manda (exceto Closed → sempre 100%);
                    // sem o campo: Closed → 100%; Active → 10% sem CompletedWork calculável.
                    var pct = percConcRef != null && !IsClosedState(state)
                        && GetDoubleField(f, percConcRef) is { } cpc && cpc is >= 0 and <= 100
                        ? cpc
                        : PercentCompleteFromState(state, completed, hours);

                    var activity = f.TryGetProperty(ActivityRef, out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
                    var iterationPath = f.TryGetProperty("System.IterationPath", out var ipp) && ipp.ValueKind == JsonValueKind.String ? ipp.GetString() : null;
                    var description = f.TryGetProperty("System.Description", out var dp) && dp.ValueKind == JsonValueKind.String ? dp.GetString() : null;
                    var tags     = f.TryGetProperty("System.Tags", out var tgp) && tgp.ValueKind == JsonValueKind.String ? tgp.GetString() : null;
                    var startFixed = GetFixedStartTagAliases(options.FixedStartTagName)
                        .Any(tag => HasTag(tags, tag));
                    var startDate = startFixed ? ReadDate(f, startRef) : null;
                    DateTime? createdDate = f.TryGetProperty("System.CreatedDate", out var cdp)
                        && cdp.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(cdp.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal, out var cd)
                        ? cd.ToLocalTime()
                        : null;

                    result.Add(new DevOpsTaskInfo
                    {
                        TfsId = tid, Title = title, State = state,
                        EstimatedHours = hours, CompletedHours = completed,
                        AllocationPercent = allocationPercent,
                        StartDate = startDate,
                        StartFixed = startFixed,
                        PercentComplete = pct, AssignedTo = assignee, AssignedToDisplay = assigneeDisplay,
                        Priority = prio, Description = description, Activity = activity, Tags = tags,
                        IterationPath = iterationPath,
                        BacklogRank = GetBacklogRank(f),
                        CreatedDate = createdDate,
                        CommentCount = f.TryGetProperty("System.CommentCount", out var ccp) && ccp.ValueKind == JsonValueKind.Number
                            ? ccp.GetInt32() : 0,
                        Approved = approvedRef != null && f.TryGetProperty(approvedRef, out var apv)
                            ? apv.ValueKind switch
                            {
                                JsonValueKind.String => apv.GetString(),
                                JsonValueKind.True   => "Sim",
                                JsonValueKind.False  => "Não",
                                JsonValueKind.Number => apv.GetDouble().ToString(CultureInfo.InvariantCulture),
                                _ => null
                            }
                            : null
                    });
                }
            }
            return result
                .OrderBy(t => t.Priority > 0 ? t.Priority : 5)
                .ThenBy(t => t.BacklogRank ?? double.MaxValue)
                .ThenBy(t => t.TfsId)
                .ToList();
        }

        public static Task<ChildTaskHoursResult?> FetchChildTaskHoursAsync(
            TfsConnectionOptions options, int parentTfsId, CancellationToken ct = default)
            => FetchChildTaskHoursAsync(options, parentTfsId, "Microsoft.VSTS.Scheduling.OriginalEstimate", ct);

        /// <summary>
        /// Busca as Tasks filhas de um work item no DevOps e retorna a soma dos HH Estimados (campo hoursRef).
        /// Retorna null se não foi possível obter dados.
        /// </summary>
        public static async Task<ChildTaskHoursResult?> FetchChildTaskHoursAsync(
            TfsConnectionOptions options, int parentTfsId, string hoursRef,
            CancellationToken ct = default)
        {
            if (options == null || parentTfsId <= 0 || string.IsNullOrWhiteSpace(hoursRef))
                return null;

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth    = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // 1. Busca o work item pai com as relações para encontrar filhos Task
            var fieldsToRequest = $"System.Id,System.WorkItemType,{hoursRef}";
            var parentUrl = $"{orgBase}/_apis/wit/workitems/{parentTfsId}?$expand=relations&{ApiVersion}";
            using var parentReq = new HttpRequestMessage(HttpMethod.Get, parentUrl);
            parentReq.Headers.Authorization = auth;
            parentReq.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

            using var parentResp = await Http.SendAsync(parentReq, ct);
            if (!parentResp.IsSuccessStatusCode) return null;

            var parentJson = await parentResp.Content.ReadAsStringAsync(ct);
            using var parentDoc = JsonDocument.Parse(parentJson);

            // Coleta IDs dos filhos diretos (Hierarchy-Forward = filhos)
            var childIds = new List<int>();
            if (parentDoc.RootElement.TryGetProperty("relations", out var rels))
            {
                foreach (var rel in rels.EnumerateArray())
                {
                    if (!rel.TryGetProperty("rel", out var relType)) continue;
                    if (!string.Equals(relType.GetString(), "System.LinkTypes.Hierarchy-Forward", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!rel.TryGetProperty("url", out var urlProp)) continue;
                    var urlStr = urlProp.GetString() ?? "";
                    if (int.TryParse(urlStr.Split('/').LastOrDefault(), out var cid))
                        childIds.Add(cid);
                }
            }
            if (childIds.Count == 0)
                return new ChildTaskHoursResult { TotalHours = 0, TaskCount = 0 };

            // 2. Busca os work items filhos em batch
            var ids = string.Join(",", childIds);
            var batchUrl = $"{orgBase}/_apis/wit/workitems?ids={ids}&fields=System.Id,System.Title,System.WorkItemType,{hoursRef}&{ApiVersion}";
            using var batchReq = new HttpRequestMessage(HttpMethod.Get, batchUrl);
            batchReq.Headers.Authorization = auth;
            batchReq.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

            using var batchResp = await Http.SendAsync(batchReq, ct);
            if (!batchResp.IsSuccessStatusCode) return null;

            var batchJson = await batchResp.Content.ReadAsStringAsync(ct);
            using var batchDoc = JsonDocument.Parse(batchJson);

            double total = 0;
            int taskCount = 0;
            var tasksWithoutHours = new List<string>();

            if (batchDoc.RootElement.TryGetProperty("value", out var values))
            {
                foreach (var item in values.EnumerateArray())
                {
                    if (!item.TryGetProperty("fields", out var fields)) continue;
                    if (!fields.TryGetProperty("System.WorkItemType", out var wt)) continue;
                    if (!IsTaskType(wt.GetString())) continue;

                    taskCount++;
                    var title = fields.TryGetProperty("System.Title", out var tt) ? tt.GetString() ?? "" : "";
                    var itemId = fields.TryGetProperty("System.Id", out var idp) ? idp.GetInt32().ToString() : "?";

                    if (fields.TryGetProperty(hoursRef, out var hProp) && hProp.ValueKind == JsonValueKind.Number)
                    {
                        var h = hProp.GetDouble();
                        if (h > 0.0001)
                            total += h;
                        else
                            tasksWithoutHours.Add($"#{itemId} {title}");
                    }
                    else
                    {
                        tasksWithoutHours.Add($"#{itemId} {title}");
                    }
                }
            }
            return new ChildTaskHoursResult
            {
                TotalHours       = total,
                TaskCount        = taskCount,
                TasksWithoutHours = tasksWithoutHours
            };
        }

        /// <summary>
        /// Retorna o System.WorkItemType real do item no DevOps (null se não existir).
        /// Usado para validar que o ID vinculado é do tipo esperado antes de excluir/sincronizar.
        /// </summary>
        public static async Task<string?> GetWorkItemTypeAsync(
            TfsConnectionOptions options, int workItemId, CancellationToken ct = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (workItemId <= 0) return null;

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var url = $"{orgBase}/_apis/wit/workitems/{workItemId}?fields=System.WorkItemType&{ApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException($"Falha ao consultar #{workItemId}: {resp.StatusCode} — {body}");
            }

            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("fields", out var f) &&
                f.TryGetProperty("System.WorkItemType", out var wt))
                return wt.GetString();
            return null;
        }

        public static async Task DeleteWorkItemAsync(TfsConnectionOptions options, int workItemId, CancellationToken ct = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // DELETE /wit/workitems/{id}?destroy=true remove permanentemente (sem lixeira)
            var url = $"{orgBase}/_apis/wit/workitems/{workItemId}?destroy=true&{ApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException($"Falha ao excluir #{workItemId}: {resp.StatusCode} — {body}");
            }
        }

        public static async Task<int> CreateChildTaskAsync(
            TfsConnectionOptions options,
            int parentTfsId,
            string title,
            string? assignedTo = null,
            string? activity = null,
            string? iterationPath = null,
            CancellationToken ct = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (parentTfsId <= 0) throw new ArgumentOutOfRangeException(nameof(parentTfsId));

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var ops = new List<object>
            {
                PatchAdd("/fields/System.Title", string.IsNullOrWhiteSpace(title) ? "Nova Task" : title.Trim()),
                PatchAdd("/fields/Microsoft.VSTS.Common.Priority", 4),
                new
                {
                    op = "add",
                    path = "/relations/-",
                    value = new
                    {
                        rel = "System.LinkTypes.Hierarchy-Reverse",
                        url = $"{orgBase}/_apis/wit/workItems/{parentTfsId}"
                    }
                }
            };

            if (!string.IsNullOrWhiteSpace(assignedTo))
                ops.Add(PatchAdd("/fields/System.AssignedTo", assignedTo));
            if (!string.IsNullOrWhiteSpace(activity))
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Common.Activity", activity));
            if (!string.IsNullOrWhiteSpace(iterationPath))
                ops.Add(PatchAdd("/fields/System.IterationPath", iterationPath.Trim()));

            return await CreateWorkItemAsync(orgBase, auth, options.TeamProject, "Task", ops, ct);
        }

        /// <summary>
        /// Grava a aprovação de uma Task no DevOps quando ela difere do que está lá. Devolve
        /// true se chegou a gravar. Sem o campo habilitado/encontrado, não faz nada.
        /// </summary>
        public static async Task<bool> UpdateTaskApprovedAsync(
            TfsConnectionOptions options, int taskId, bool approved, CancellationToken ct = default)
        {
            if (options == null || taskId <= 0) return false;
            if (!options.ApprovedFieldEnabled || string.IsNullOrWhiteSpace(options.ApprovedFieldName)) return false;

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var fieldMap = await LoadFieldMapCachedAsync(orgBase, auth, ct);
            var approvedRef = ResolveField(fieldMap, options.ApprovedFieldName,
                new[] { options.ApprovedFieldName, "Approved", "Aprovado" });
            if (approvedRef == null) return false;

            var items = await LoadWorkItemsAsync(orgBase, auth, new[] { taskId },
                new List<string> { "System.Id", approvedRef }, ct, expandRelations: false);
            if (!items.TryGetValue(taskId, out var wi)) return false;

            if (IsApprovedValue(ReadFieldText(wi, approvedRef)) == approved) return false;

            var ops = new List<object>
            {
                PatchAdd($"/fields/{approvedRef}", ApprovedWriteValue(orgBase, wi, approvedRef, approved))
            };
            await PatchWorkItemAsync(orgBase, auth, taskId, ops, ct);
            return true;
        }

        /// <summary>
        /// Atualiza campos de uma Task individual diretamente no DevOps (usado pelo Tech Lead Review).
        /// </summary>
        public static async Task UpdateTaskFieldsAsync(
            TfsConnectionOptions options, int taskId,
            double estimatedHours = 0, double completedHours = 0,
            int priority = 5, string? assignedTo = null,
            string? state = null, string? title = null,
            string? activity = null, string? tags = null,
            string? descriptionHtml = null, string? iterationPath = null,
            CancellationToken ct = default)
        {
            if (options == null || taskId <= 0) return;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth    = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            var ops = new List<object>();
            if (!string.IsNullOrWhiteSpace(title))
                ops.Add(PatchAdd("/fields/System.Title", title));
            if (estimatedHours >= 0)
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Scheduling.OriginalEstimate", estimatedHours));
            if (completedHours >= 0)
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Scheduling.CompletedWork", completedHours));
            if (priority > 0)
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Common.Priority", priority));
            if (!string.IsNullOrWhiteSpace(assignedTo))
                ops.Add(PatchAdd("/fields/System.AssignedTo", assignedTo));
            if (!string.IsNullOrWhiteSpace(state))
                ops.Add(PatchAdd("/fields/System.State", state));
            if (!string.IsNullOrWhiteSpace(iterationPath))
                ops.Add(PatchAdd("/fields/System.IterationPath", iterationPath));
            if (!string.IsNullOrWhiteSpace(activity))
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Common.Activity", activity));
            if (tags != null)
                ops.Add(PatchAdd("/fields/System.Tags", tags));
            // Só grava a descrição quando explicitamente informada (null = não mexe no que
            // está no DevOps, preservando formatação/imagens).
            if (descriptionHtml != null)
                ops.Add(PatchAdd("/fields/System.Description", descriptionHtml));

            if (ops.Count == 0) return;

            var url     = $"{orgBase}/_apis/wit/workitems/{taskId}?{ApiVersion}";
            var body    = System.Text.Json.JsonSerializer.Serialize(ops);
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url);
            req.Headers.Authorization = auth;
            req.Content = new StringContent(body, Encoding.UTF8, "application/json-patch+json");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException($"DevOps rejeitou atualização da Task {taskId}: {resp.StatusCode} — {err}");
            }
        }

        /// <summary>
        /// Busca work items de nível raiz (sem pai) do Team Project para discovery do portfólio.
        /// Retorna lista de (Id, Title, Type).
        /// </summary>
        // Extrai o displayName de um campo de identidade do DevOps (AssignedTo/CreatedBy),
        // que pode vir como objeto {displayName,...} ou, em APIs antigas, como string simples.
        private static string ReadIdentityDisplayName(JsonElement fields, string fieldRef)
        {
            if (!fields.TryGetProperty(fieldRef, out var el)) return "";
            if (el.ValueKind == JsonValueKind.Object)
                return el.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";
            if (el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? "";
            return "";
        }

        public static async Task<List<(int Id, string Title, string Type, string Owner, string AdmGroup)>> FetchRootWorkItemsAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.OrganizationUrl) ||
                string.IsNullOrWhiteSpace(options.TeamProject) ||
                string.IsNullOrWhiteSpace(options.PersonalAccessToken))
            {
                throw new InvalidOperationException("Conexão DevOps incompleta para Discovery: informe URL, Team Project e PAT.");
            }

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth    = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // WIQL: work items sem pai no projeto
            var wiql = new { query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{options.TeamProject.Replace("'", "''")}' AND [System.WorkItemType] = 'Project' AND [System.State] <> 'Removed' AND [System.AreaPath] UNDER '{options.TeamProject.Replace("'", "''")}' ORDER BY [System.Id]" };
            var wiqlBody = System.Text.Json.JsonSerializer.Serialize(wiql);
            var wiqlUrl  = $"{orgBase}/{Uri.EscapeDataString(options.TeamProject)}/_apis/wit/wiql?{ApiVersion}";
            using var wiqlReq = new HttpRequestMessage(HttpMethod.Post, wiqlUrl);
            wiqlReq.Headers.Authorization = auth;
            wiqlReq.Content = new StringContent(wiqlBody, Encoding.UTF8, "application/json");
            using var wiqlResp = await Http.SendAsync(wiqlReq, ct);
            if (!wiqlResp.IsSuccessStatusCode)
            {
                var err = await wiqlResp.Content.ReadAsStringAsync(ct);
                if (wiqlResp.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                    wiqlResp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    throw new InvalidOperationException(BuildDiscoveryTokenPermissionError(
                        "Discovery de projetos DevOps",
                        (int)wiqlResp.StatusCode,
                        wiqlResp.ReasonPhrase,
                        err,
                        options.TeamProject,
                        wiqlUrl));
                }

                throw new InvalidOperationException(
                    $"Falha no Discovery DevOps.\nURL: {wiqlUrl}\nStatus: {(int)wiqlResp.StatusCode} {wiqlResp.ReasonPhrase}\nResposta: {err}");
            }

            var wiqlJson = await wiqlResp.Content.ReadAsStringAsync(ct);
            using var wiqlDoc = JsonDocument.Parse(wiqlJson);
            if (!wiqlDoc.RootElement.TryGetProperty("workItems", out var wiItems)) return [];

            var ids = wiItems.EnumerateArray()
                .Select(x => x.TryGetProperty("id", out var idp) ? idp.GetInt32() : 0)
                .Where(x => x > 0).ToList();
            if (ids.Count == 0) return [];

            var result = new List<(int, string, string, string, string)>();
            var projectIds = new List<int>();
            // Busca em lotes de 200 (projeção enxuta: garante a listagem)
            for (int i = 0; i < ids.Count; i += 200)
            {
                var batch = ids.Skip(i).Take(200).ToList();
                var batchIds = string.Join(",", batch);
                var batchUrl = $"{orgBase}/_apis/wit/workitems?ids={batchIds}&fields=System.Id,System.Title,System.WorkItemType,System.AssignedTo&{ApiVersion}";
                using var batchReq = new HttpRequestMessage(HttpMethod.Get, batchUrl);
                batchReq.Headers.Authorization = auth;
                using var batchResp = await Http.SendAsync(batchReq, ct);
                if (!batchResp.IsSuccessStatusCode)
                {
                    var err = await batchResp.Content.ReadAsStringAsync(ct);
                    if (batchResp.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                        batchResp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        throw new InvalidOperationException(BuildDiscoveryTokenPermissionError(
                            "Discovery de projetos DevOps",
                            (int)batchResp.StatusCode,
                            batchResp.ReasonPhrase,
                            err,
                            options.TeamProject,
                            batchUrl));
                    }

                    throw new InvalidOperationException(
                        $"Falha ao carregar detalhes dos itens do Discovery.\nURL: {batchUrl}\nStatus: {(int)batchResp.StatusCode} {batchResp.ReasonPhrase}\nResposta: {err}");
                }
                var batchJson = await batchResp.Content.ReadAsStringAsync(ct);
                using var batchDoc = JsonDocument.Parse(batchJson);
                if (!batchDoc.RootElement.TryGetProperty("value", out var values)) continue;
                foreach (var item in values.EnumerateArray())
                {
                    if (!item.TryGetProperty("fields", out var f)) continue;
                    var id    = f.TryGetProperty("System.Id",           out var ip) ? ip.GetInt32()    : 0;
                    var title = f.TryGetProperty("System.Title",        out var tp) ? tp.GetString() ?? "" : "";
                    var type  = f.TryGetProperty("System.WorkItemType", out var wt) ? wt.GetString() ?? "" : "";
                    // "Owner" = responsavel do work item (System.AssignedTo).
                    var owner = ReadIdentityDisplayName(f, "System.AssignedTo");
                    if (id > 0 && string.Equals(type, "Project", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add((id, title, type, owner, ""));
                        projectIds.Add(id);
                    }
                }
            }

            // Grupo administrador do NX (Adm_NX): campo de identidade → só vem expandido com
            // $expand=all (usa o mesmo loader do import). Lê por nome (casa o sufixo do reference
            // name, ex.: Custom.Adm_NX) tratando identidade (objeto) ou texto.
            var admFieldName = options.AdmGroupFieldEnabled ? options.AdmGroupFieldName?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(admFieldName) && projectIds.Count > 0)
            {
                try
                {
                    // Ref exato pelo mapa de campos (casa pelo DISPLAY name, que pode diferir do
                    // reference name), com o scan tolerante por nome como reserva.
                    string? admRef = null;
                    try
                    {
                        var fieldMap = await LoadFieldMapAsync(orgBase, auth, ct);
                        admRef = ResolveField(fieldMap, admFieldName, new[] { admFieldName!, "Adm_NX", "AdmNX" });
                    }
                    catch { admRef = null; }

                    var full = await LoadWorkItemsAsync(orgBase, auth, projectIds,
                        new List<string> { "System.Id" }, ct, expandRelations: true);
                    for (int i = 0; i < result.Count; i++)
                        if (full.TryGetValue(result[i].Item1, out var wi))
                        {
                            var g = (admRef != null ? ReadIdentityDisplayName(wi.Fields, admRef).Trim() : "");
                            if (string.IsNullOrWhiteSpace(g)) g = ReadIdentityOrTextByFieldName(wi.Fields, admFieldName!);
                            if (!string.IsNullOrWhiteSpace(g))
                                result[i] = (result[i].Item1, result[i].Item2, result[i].Item3, result[i].Item4, g);
                        }
                }
                catch { /* Discovery segue sem o grupo se a leitura falhar */ }
            }
            return result;
        }

        // Lê o campo de grupo (Adm_NX): devolve (displayName, id). Tenta o ref exato e cai no
        // scan tolerante por nome. Valor pode ser objeto de identidade {displayName,id,...} ou texto.
        private static (string Display, string Id) ReadGroupField(JsonElement fields, string? exactRef, string cfgName)
        {
            if (fields.ValueKind != JsonValueKind.Object) return ("", "");
            static (string, string) FromEl(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Object)
                {
                    var d = (el.TryGetProperty("displayName", out var dn) ? dn.GetString() : null)
                         ?? (el.TryGetProperty("uniqueName",  out var un) ? un.GetString() : null) ?? "";
                    var id = el.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                    return (d.Trim(), id.Trim());
                }
                if (el.ValueKind == JsonValueKind.String) return (el.GetString()?.Trim() ?? "", "");
                return ("", "");
            }
            if (exactRef != null && fields.TryGetProperty(exactRef, out var exEl))
            {
                var r = FromEl(exEl);
                if (!string.IsNullOrWhiteSpace(r.Item1)) return r;
            }
            static string Squash(string s) => new string(s.Where(c => c != '_' && c != ' ' && c != '-').ToArray()).ToLowerInvariant();
            var target = Squash(cfgName.Trim());
            foreach (var p in fields.EnumerateObject())
            {
                var leaf = p.Name.Contains('.') ? p.Name[(p.Name.LastIndexOf('.') + 1)..] : p.Name;
                if (Squash(leaf) == target) return FromEl(p.Value);
            }
            return ("", "");
        }

        // Resolve os membros do grupo do Adm_NX priorizando a API de Teams (funciona com PAT de
        // escopo de projeto; o grupo costuma ser um Team, cujo id vem no próprio campo). Cai no
        // Graph por nome quando não é um Team (grupo de segurança puro).
        private static async Task<List<string>> ResolveAdmGroupMemberKeysAsync(
            TfsConnectionOptions options, string orgBase, AuthenticationHeaderValue auth,
            string display, string teamId, CancellationToken ct)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 1) API de Teams (PersonSearchService) — funciona com PAT de escopo de projeto.
            try
            {
                var members = await PersonSearchService.GetGroupMembersAsync(options, display, teamId, ct);
                foreach (var m in members) { AddIdentityKey(keys, m.Email); AddIdentityKey(keys, m.DisplayName); }
            }
            catch { /* não é Team ou sem acesso → tenta Graph */ }
            // 2) Fallback: Graph por nome (exige escopo Graph/Identity no PAT).
            if (keys.Count == 0 && !string.IsNullOrWhiteSpace(display))
            {
                try { foreach (var k in await ResolveGroupMemberKeysAsync(orgBase, auth, display, ct)) keys.Add(k); }
                catch { /* Graph pode não estar disponível com o PAT */ }
            }
            return keys.ToList();
        }

        // Lê um campo pelo nome, comparando a "folha" do reference name (após o último ponto) de
        // forma tolerante: ignora maiúsc./minúsc., "_" e espaços (ex.: cfg "Adm_NX" casa
        // "Custom.Adm_NX", "Custom.AdmNX", "Custom.Adm NX"). Aceita identidade (objeto
        // {displayName/uniqueName}) ou texto simples.
        private static string ReadIdentityOrTextByFieldName(JsonElement fields, string cfgName)
        {
            if (fields.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(cfgName)) return "";
            static string Squash(string s) => new string(s.Where(c => c != '_' && c != ' ' && c != '-').ToArray()).ToLowerInvariant();
            var target = Squash(cfgName.Trim());
            foreach (var p in fields.EnumerateObject())
            {
                var leaf = p.Name.Contains('.') ? p.Name[(p.Name.LastIndexOf('.') + 1)..] : p.Name;
                if (Squash(leaf) != target) continue;
                var el = p.Value;
                if (el.ValueKind == JsonValueKind.Object)
                    return ((el.TryGetProperty("displayName", out var dn) ? dn.GetString() : null)
                         ?? (el.TryGetProperty("uniqueName",  out var un) ? un.GetString() : null) ?? "").Trim();
                if (el.ValueKind == JsonValueKind.String) return el.GetString()?.Trim() ?? "";
            }
            return "";
        }

        /// <summary>
        /// Busca pessoas via Identity Picker (o mesmo seletor de @mencao do DevOps).
        /// Retorna null se a API nao respondeu com sucesso (para cair no fallback).
        /// </summary>
        private static async Task<List<DevOpsUserInfo>?> TryIdentityPickerAsync(
            TfsAuthContext conn, string filter, CancellationToken ct, List<string> failures)
        {
            foreach (var orgBase in GetDevOpsApiBaseCandidates(conn.OrgBase))
            {
                var url = $"{orgBase.TrimEnd('/')}/_apis/IdentityPicker/Identities?api-version=5.2-preview.1";
                try
                {
                    var payload = new
                    {
                        query = filter,
                        identityTypes = new[] { "user" },
                        operationScopes = new[] { "ims", "source" },
                        properties = new[] { "DisplayName", "Account", "Mail", "SignInAddress", "SamAccountName" },
                        options = new { MinResults = 5, MaxResults = 50 }
                    };

                    using var req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                    };
                    req.Headers.Authorization = conn.Authorization;

                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync(ct);
                        failures.Add($"[IdentityPicker] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                     (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                        continue;
                    }

                    var text = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(text);
                    if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                        continue;

                    var found = new Dictionary<string, DevOpsUserInfo>(StringComparer.OrdinalIgnoreCase);
                    foreach (var result in results.EnumerateArray())
                    {
                        if (!result.TryGetProperty("identities", out var ids) || ids.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var id in ids.EnumerateArray())
                        {
                            var name = ReadPickerString(id, "displayName");
                            var email = ReadPickerString(id, "signInAddress")
                                        ?? ReadPickerString(id, "mail")
                                        ?? ReadPickerString(id, "samAccountName");
                            if (string.IsNullOrWhiteSpace(name))
                                name = email;
                            if (string.IsNullOrWhiteSpace(name))
                                continue;

                            var key = !string.IsNullOrWhiteSpace(email) ? email! : name!;
                            found.TryAdd(key, new DevOpsUserInfo(name!.Trim(), (email ?? string.Empty).Trim()));
                        }
                    }

                    if (found.Count > 0)
                        return found.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
                catch (Exception ex)
                {
                    failures.Add($"[IdentityPicker] URL: {url}\nExcecao: {ex.Message}");
                }
            }

            return null;
        }

        private static string? ReadPickerString(JsonElement el, string prop)
            => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        /// <summary>
        /// Lista usuarios da organizacao pela Graph API (vssps). Usada quando o
        /// filtro esta vazio. Retorna null se a API nao respondeu com sucesso.
        /// </summary>
        private static async Task<List<DevOpsUserInfo>?> TryGraphUsersAsync(
            TfsAuthContext conn, CancellationToken ct, List<string> failures)
        {
            foreach (var vsspsBase in GetDevOpsIdentityApiBaseCandidates(conn.OrgBase))
            {
                if (!vsspsBase.Contains("vssps", StringComparison.OrdinalIgnoreCase))
                    continue;

                var url = $"{vsspsBase.TrimEnd('/')}/_apis/graph/users?api-version=6.0-preview.1";
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = conn.Authorization;

                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync(ct);
                        failures.Add($"[Graph] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                     (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                        continue;
                    }

                    var text = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(text);
                    if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                        continue;

                    var found = new Dictionary<string, DevOpsUserInfo>(StringComparer.OrdinalIgnoreCase);
                    foreach (var u in value.EnumerateArray())
                    {
                        // Ignora identidades que nao sao de usuario real (grupos de servico etc.)
                        var subjectKind = ReadPickerString(u, "subjectKind");
                        if (!string.IsNullOrWhiteSpace(subjectKind) &&
                            !subjectKind.Equals("user", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var name = ReadPickerString(u, "displayName");
                        var email = ReadPickerString(u, "mailAddress") ?? ReadPickerString(u, "principalName");
                        if (string.IsNullOrWhiteSpace(name))
                            name = email;
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        var key = !string.IsNullOrWhiteSpace(email) ? email! : name!;
                        found.TryAdd(key, new DevOpsUserInfo(name!.Trim(), (email ?? string.Empty).Trim()));
                        if (found.Count >= 200)
                            break;
                    }

                    if (found.Count > 0)
                        return found.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
                catch (Exception ex)
                {
                    failures.Add($"[Graph] URL: {url}\nExcecao: {ex.Message}");
                }
            }

            return null;
        }

        /// <summary>
        /// Lista membros da organizacao pela Member Entitlement Management API (vsaex).
        /// Usada quando o filtro esta vazio, como alternativa a Graph API.
        /// </summary>
        private static async Task<List<DevOpsUserInfo>?> TryUserEntitlementsAsync(
            TfsAuthContext conn, CancellationToken ct, List<string> failures)
        {
            foreach (var vsaexBase in GetDevOpsVsaexBaseCandidates(conn.OrgBase))
            {
                var url = $"{vsaexBase.TrimEnd('/')}/_apis/userentitlements?top=200&api-version=6.0-preview.3";
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = conn.Authorization;

                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync(ct);
                        failures.Add($"[UserEntitlements] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                     (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                        continue;
                    }

                    var text = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(text);
                    // Resposta pode ter "members" (paginado) ou "value".
                    if (!doc.RootElement.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array)
                        if (!doc.RootElement.TryGetProperty("value", out members) || members.ValueKind != JsonValueKind.Array)
                            continue;

                    var found = new Dictionary<string, DevOpsUserInfo>(StringComparer.OrdinalIgnoreCase);
                    foreach (var m in members.EnumerateArray())
                    {
                        var user = m.TryGetProperty("user", out var uEl) ? uEl : m;
                        var name = ReadPickerString(user, "displayName");
                        var email = ReadPickerString(user, "mailAddress") ?? ReadPickerString(user, "principalName");
                        if (string.IsNullOrWhiteSpace(name))
                            name = email;
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        var key = !string.IsNullOrWhiteSpace(email) ? email! : name!;
                        found.TryAdd(key, new DevOpsUserInfo(name!.Trim(), (email ?? string.Empty).Trim()));
                    }

                    if (found.Count > 0)
                        return found.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
                catch (Exception ex)
                {
                    failures.Add($"[UserEntitlements] URL: {url}\nExcecao: {ex.Message}");
                }
            }

            return null;
        }

        private static IEnumerable<string> GetDevOpsVsaexBaseCandidates(string orgBase)
        {
            orgBase = orgBase.TrimEnd('/');
            if (Uri.TryCreate(orgBase, UriKind.Absolute, out var uri))
            {
                var host = uri.Host;
                if (host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
                {
                    var org = host[..^".visualstudio.com".Length];
                    if (!string.IsNullOrWhiteSpace(org))
                    {
                        yield return $"https://vsaex.dev.azure.com/{org}";
                        yield return $"https://{org}.vsaex.visualstudio.com";
                    }
                }
                else if (host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase))
                {
                    var org = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(org))
                        yield return $"https://vsaex.dev.azure.com/{org}";
                }
            }
        }

        /// <summary>
        /// Lista pessoas da organizacao paginando (User Entitlements + Graph) ate
        /// <paramref name="maxResults"/>. Usada pelo seletor de pessoas para "trazer
        /// tudo" ate um limite configuravel (a org pode ter centenas de milhares).
        /// </summary>
        public static async Task<List<DevOpsUserInfo>> FetchOrgUsersAsync(
            TfsConnectionOptions options, int maxResults = 1000, CancellationToken ct = default)
        {
            if (maxResults <= 0) maxResults = 1000;
            var conn = CreateTfsAuthContext(options, "Discovery", requireTeamProject: false);
            var failures = new List<string>();
            var users = new Dictionary<string, DevOpsUserInfo>(StringComparer.OrdinalIgnoreCase);

            void Absorb(JsonElement member)
            {
                var user = member.TryGetProperty("user", out var uEl) ? uEl : member;
                var name = ReadPickerString(user, "displayName");
                var email = ReadPickerString(user, "mailAddress") ?? ReadPickerString(user, "principalName");
                var subjectKind = ReadPickerString(user, "subjectKind");
                if (!string.IsNullOrWhiteSpace(subjectKind) && !subjectKind.Equals("user", StringComparison.OrdinalIgnoreCase))
                    return;
                if (string.IsNullOrWhiteSpace(name)) name = email;
                if (string.IsNullOrWhiteSpace(name)) return;
                var key = !string.IsNullOrWhiteSpace(email) ? email! : name!;
                users.TryAdd(key, new DevOpsUserInfo(name!.Trim(), (email ?? string.Empty).Trim()));
            }

            // 1) User Entitlements (vsaex), paginado por continuationToken.
            foreach (var vsaexBase in GetDevOpsVsaexBaseCandidates(conn.OrgBase))
            {
                if (users.Count >= maxResults) break;
                try
                {
                    string? continuation = null;
                    var safety = 0;
                    do
                    {
                        var url = $"{vsaexBase.TrimEnd('/')}/_apis/userentitlements?top=100&api-version=6.0-preview.3" +
                                  (string.IsNullOrEmpty(continuation) ? string.Empty : $"&continuationToken={Uri.EscapeDataString(continuation)}");
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Authorization = conn.Authorization;
                        using var resp = await Http.SendAsync(req, ct);
                        if (!resp.IsSuccessStatusCode)
                        {
                            var body = await resp.Content.ReadAsStringAsync(ct);
                            failures.Add($"[UserEntitlements] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                         (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                            break;
                        }

                        var text = await resp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(text);
                        JsonElement members = default;
                        var hasMembers = (doc.RootElement.TryGetProperty("members", out members) && members.ValueKind == JsonValueKind.Array)
                                         || (doc.RootElement.TryGetProperty("value", out members) && members.ValueKind == JsonValueKind.Array);
                        if (!hasMembers) break;

                        var before = users.Count;
                        foreach (var m in members.EnumerateArray())
                        {
                            Absorb(m);
                            if (users.Count >= maxResults) break;
                        }
                        if (users.Count >= maxResults) break;
                        if (users.Count == before && members.GetArrayLength() == 0) break;

                        continuation = doc.RootElement.TryGetProperty("continuationToken", out var ctk) && ctk.ValueKind == JsonValueKind.String
                            ? ctk.GetString() : null;
                        if (string.IsNullOrEmpty(continuation) && resp.Headers.TryGetValues("X-MS-ContinuationToken", out var hv))
                            continuation = hv.FirstOrDefault();
                    }
                    while (!string.IsNullOrEmpty(continuation) && users.Count < maxResults && ++safety < 100000);

                    if (users.Count > 0)
                        return users.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
                catch (Exception ex)
                {
                    failures.Add($"[UserEntitlements] Excecao: {ex.Message}");
                }
            }

            // 2) Graph (vssps), paginado por X-MS-ContinuationToken.
            foreach (var vsspsBase in GetDevOpsIdentityApiBaseCandidates(conn.OrgBase))
            {
                if (users.Count >= maxResults) break;
                if (!vsspsBase.Contains("vssps", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    string? continuation = null;
                    var safety = 0;
                    do
                    {
                        var url = $"{vsspsBase.TrimEnd('/')}/_apis/graph/users?api-version=6.0-preview.1" +
                                  (string.IsNullOrEmpty(continuation) ? string.Empty : $"&continuationToken={Uri.EscapeDataString(continuation)}");
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Authorization = conn.Authorization;
                        using var resp = await Http.SendAsync(req, ct);
                        if (!resp.IsSuccessStatusCode)
                        {
                            var body = await resp.Content.ReadAsStringAsync(ct);
                            failures.Add($"[Graph] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                         (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                            break;
                        }

                        var text = await resp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(text);
                        if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array) break;

                        foreach (var u in value.EnumerateArray())
                        {
                            Absorb(u);
                            if (users.Count >= maxResults) break;
                        }
                        if (users.Count >= maxResults) break;

                        continuation = resp.Headers.TryGetValues("X-MS-ContinuationToken", out var hv) ? hv.FirstOrDefault() : null;
                    }
                    while (!string.IsNullOrEmpty(continuation) && users.Count < maxResults && ++safety < 100000);

                    if (users.Count > 0)
                        return users.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
                catch (Exception ex)
                {
                    failures.Add($"[Graph] Excecao: {ex.Message}");
                }
            }

            if (users.Count > 0)
                return users.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            throw new InvalidOperationException(BuildDiscoveryUserError(
                0, "Org users listing failed", string.Join("\n\n---\n\n", failures), conn.TeamProject));
        }

        /// <summary>
        /// Lista as equipes (Teams) do Team Project configurado.
        /// </summary>
        public static async Task<List<DevOpsTeamInfo>> FetchTeamsAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            var conn = CreateTfsAuthContext(options, "Discovery Teams");
            var teams = new List<DevOpsTeamInfo>();
            var failures = new List<string>();

            var top = 200;
            var skip = 0;
            var safety = 0;
            while (++safety < 1000)
            {
                var url = $"{conn.OrgBase.TrimEnd('/')}/_apis/projects/{Uri.EscapeDataString(conn.TeamProject)}/teams" +
                          $"?$top={top}&$skip={skip}&api-version=6.0";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = conn.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    failures.Add($"[Teams] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                 (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                    break;
                }

                var text = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                    break;

                var count = 0;
                foreach (var t in value.EnumerateArray())
                {
                    var id = ReadPickerString(t, "id");
                    var name = ReadPickerString(t, "name");
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                        teams.Add(new DevOpsTeamInfo(id!, name!.Trim()));
                    count++;
                }
                if (count < top) break;
                skip += top;
            }

            if (teams.Count > 0)
                return teams.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            throw new InvalidOperationException(BuildDiscoveryUserError(
                0, "Teams listing failed", string.Join("\n\n---\n\n", failures), conn.TeamProject));
        }

        /// <summary>
        /// Lista os membros de uma equipe (Team) do Team Project configurado.
        /// </summary>
        public static async Task<List<DevOpsUserInfo>> FetchTeamMembersAsync(
            TfsConnectionOptions options, string teamId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(teamId))
                return new List<DevOpsUserInfo>();

            var conn = CreateTfsAuthContext(options, "Discovery Team Members");
            var users = new Dictionary<string, DevOpsUserInfo>(StringComparer.OrdinalIgnoreCase);
            var failures = new List<string>();

            var top = 200;
            var skip = 0;
            var safety = 0;
            while (++safety < 1000)
            {
                var url = $"{conn.OrgBase.TrimEnd('/')}/_apis/projects/{Uri.EscapeDataString(conn.TeamProject)}" +
                          $"/teams/{Uri.EscapeDataString(teamId)}/members?$top={top}&$skip={skip}&api-version=6.0";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = conn.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    failures.Add($"[TeamMembers] URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                                 (string.IsNullOrWhiteSpace(body) ? string.Empty : $"\nResposta: {TrimDiscoveryResponse(body)}"));
                    break;
                }

                var text = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                    break;

                var count = 0;
                foreach (var m in value.EnumerateArray())
                {
                    var identity = m.TryGetProperty("identity", out var idEl) ? idEl : m;
                    var name = ReadPickerString(identity, "displayName");
                    var email = ReadPickerString(identity, "mailAddress") ?? ReadPickerString(identity, "uniqueName");
                    if (email != null && !email.Contains('@')) email = null;
                    if (string.IsNullOrWhiteSpace(name)) name = email;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var key = !string.IsNullOrWhiteSpace(email) ? email! : name!;
                        users.TryAdd(key, new DevOpsUserInfo(name!.Trim(), (email ?? string.Empty).Trim()));
                    }
                    count++;
                }
                if (count < top) break;
                skip += top;
            }

            if (users.Count > 0 || failures.Count == 0)
                return users.Values.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            throw new InvalidOperationException(BuildDiscoveryUserError(
                0, "Team members listing failed", string.Join("\n\n---\n\n", failures), conn.TeamProject));
        }

        private static void AddIdentityKey(HashSet<string> set, string? v)
        {
            if (!string.IsNullOrWhiteSpace(v)) set.Add(v.Trim().ToLowerInvariant());
        }

        /// <summary>
        /// Chaves de identidade (e-mail, principalName e displayName, em minúsculas) do usuário
        /// autenticado no DevOps (dono do PAT/token), via _apis/connectionData. Lista vazia se
        /// não for possível determinar — nesse caso o chamador deve liberar (fail-open).
        /// </summary>
        public static async Task<List<string>> GetCurrentUserKeysAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (options == null || string.IsNullOrWhiteSpace(options.OrganizationUrl)
                || string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                return keys.ToList();
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            try
            {
                var url = $"{orgBase}/_apis/connectionData?api-version=6.0-preview";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = auth;
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var text = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("authenticatedUser", out var au))
                    {
                        AddIdentityKey(keys, ReadPickerString(au, "providerDisplayName"));
                        AddIdentityKey(keys, ReadPickerString(au, "customDisplayName"));
                        AddIdentityKey(keys, ReadPickerString(au, "subjectDescriptor"));
                        if (au.TryGetProperty("properties", out var props)
                            && props.TryGetProperty("Account", out var acct)
                            && acct.TryGetProperty("$value", out var av) && av.ValueKind == JsonValueKind.String)
                            AddIdentityKey(keys, av.GetString());
                    }
                }
            }
            catch { /* fail-open: chaves vazias */ }
            return keys.ToList();
        }

        /// <summary>Nome de exibição do usuário autenticado no DevOps (dono do PAT), via
        /// connectionData — usado para pré-selecionar a pessoa no taskboard. Null se indefinido.</summary>
        public static async Task<string?> GetCurrentUserDisplayNameAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            if (options == null || string.IsNullOrWhiteSpace(options.OrganizationUrl)
                || string.IsNullOrWhiteSpace(options.PersonalAccessToken))
                return null;
            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{orgBase}/_apis/connectionData?api-version=6.0-preview");
                req.Headers.Authorization = auth;
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("authenticatedUser", out var au))
                    return ReadPickerString(au, "providerDisplayName") ?? ReadPickerString(au, "customDisplayName");
            }
            catch { }
            return null;
        }

        /// <summary>Grava o novo estado (System.State) de um work item. Devolve (Ok, Mensagem):
        /// 403/401 = sem permissão de escrita (não é responsável, não está no grupo, ou o token
        /// não permite) — este é o teste real de permissão. Só leitura de resultado, não lança.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemStateAsync(
            TfsConnectionOptions options, int id, string newState, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "alterar estado", requireTeamProject: false);
            var ops = new List<object> { PatchAdd("/fields/System.State", newState) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try
                {
                    using var d = JsonDocument.Parse(body);
                    if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg;
                }
                catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Cria um work item (Story/Task) filho de <paramref name="parentId"/> na sprint.
        /// Devolve (Id, Mensagem): Id &gt; 0 = criado; 0 = falha (403 = sem permissão).</summary>
        public static async Task<(int Id, string Message)> CreateChildWorkItemAsync(
            TfsConnectionOptions options, string type, string title, int parentId, string? iterationPath,
            string? description = null, string? assignedTo = null, double? estimatedHours = null,
            DateTime? startDate = null, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "criar work item");
            var ops = new List<object> { PatchAdd("/fields/System.Title", title) };
            if (!string.IsNullOrWhiteSpace(iterationPath))
                ops.Add(PatchAdd("/fields/System.IterationPath", iterationPath));
            if (startDate.HasValue)
            {
                var startRef = await ResolveStartFieldRefAsync(options, ct);
                if (!string.IsNullOrEmpty(startRef))
                    ops.Add(PatchAdd($"/fields/{startRef}", startDate.Value.ToString("yyyy-MM-ddT00:00:00Z")));
            }
            if (!string.IsNullOrWhiteSpace(description))
                ops.Add(PatchAdd("/fields/System.Description", description));
            if (!string.IsNullOrWhiteSpace(assignedTo))
                ops.Add(PatchAdd("/fields/System.AssignedTo", assignedTo));
            if (estimatedHours is > 0)
                ops.Add(PatchAdd("/fields/Microsoft.VSTS.Scheduling.OriginalEstimate", estimatedHours.Value));

            // Campos OBRIGATORIOS do processo do cliente (ex.: Custom.Type na Feature). Sem eles
            // o DevOps recusa a criacao com TF401320 ("Rule Error for field ..."). A
            // sincronizacao ja preenchia; a criacao pelo TaskBoard nao, e a Feature nao nascia.
            // Valor: o proprio tipo, quando ele esta na lista de valores; senao, o primeiro.
            options.TypeFieldMappings.TryGetValue(type, out var cfgType);
            if (cfgType == null) options.TypeFieldMappings.TryGetValue("*", out cfgType);
            foreach (var fd in cfgType?.CustomDevopsFields ?? new List<ClassificationFieldDef>())
            {
                if (string.IsNullOrWhiteSpace(fd.Field)) continue;
                var allowed = (fd.Values ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var value = allowed.FirstOrDefault(v => string.Equals(v, type, StringComparison.OrdinalIgnoreCase))
                            ?? allowed.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(value)) ops.Add(PatchAdd($"/fields/{fd.Field}", value));
            }

            if (parentId > 0)
                ops.Add(new
                {
                    op = "add",
                    path = "/relations/-",
                    value = new { rel = "System.LinkTypes.Hierarchy-Reverse", url = $"{ctx.OrgBase}/_apis/wit/workItems/{parentId}" }
                });
            var typeName = MapWorkItemType(type);
            var url = $"{ctx.OrgBase}/{Uri.EscapeDataString(ctx.TeamProject)}/_apis/wit/workitems/{Uri.EscapeDataString("$" + typeName)}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var d = JsonDocument.Parse(body);
                    return (d.RootElement.GetProperty("id").GetInt32(), string.Empty);
                }
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (0, msg);
            }
            catch (Exception ex) { return (0, ex.Message); }
        }

        // Valida (sem gravar, validateOnly=true) se um valor de Priority é aceito pelo template.
        private static async Task<bool> IsPriorityValueValidAsync(
            TfsAuthContext ctx, int id, int value, CancellationToken ct)
        {
            var ops = new List<object> { PatchAdd("/fields/Microsoft.VSTS.Common.Priority", value) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?validateOnly=true&{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try { using var resp = await Http.SendAsync(req, ct); return resp.IsSuccessStatusCode; }
            catch { return false; }
        }

        /// <summary>Descobre o maior valor de Priority aceito pelo template (o campo é Integer com
        /// "limitedToValues", mas a API não lista os valores). Usa validateOnly em busca binária
        /// numa Task de amostra. Retorna 0 se não conseguir determinar.</summary>
        public static async Task<int> DiscoverTaskPriorityMaxAsync(
            TfsConnectionOptions options, int sampleTaskId, CancellationToken ct = default)
        {
            if (sampleTaskId <= 0) return 0;
            var ctx = CreateTfsAuthContext(options, "descobrir prioridade", requireTeamProject: false);
            if (!await IsPriorityValueValidAsync(ctx, sampleTaskId, 1, ct)) return 0; // 1 sempre deve valer
            int lo = 1, hi = 32, max = 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                if (await IsPriorityValueValidAsync(ctx, sampleTaskId, mid, ct)) { max = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return max;
        }

        // Ordem no backlog: StackRank (Agile/CMMI) com fallback BacklogPriority (Scrum). NaN se ausente.
        private static double ReadRank(JsonElement fields)
        {
            double R(string rn) => fields.TryGetProperty(rn, out var v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetDouble(out var d) ? d : double.NaN;
            var r = R("Microsoft.VSTS.Common.StackRank");
            return double.IsNaN(r) ? R("Microsoft.VSTS.Common.BacklogPriority") : r;
        }

        /// <summary>Grava a ordem do backlog (StackRank) de um work item — para reordenar Story/Task.
        /// (Ok, Mensagem); 403 = sem permissão.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemStackRankAsync(
            TfsConnectionOptions options, int id, double rank, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar rank", requireTeamProject: false);
            var ops = new List<object> { PatchAdd("/fields/Microsoft.VSTS.Common.StackRank", rank) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava a prioridade (Microsoft.VSTS.Common.Priority) de uma Task. (Ok, Mensagem);
        /// 403 = sem permissão.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemPriorityAsync(
            TfsConnectionOptions options, int id, int priority, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar prioridade", requireTeamProject: false);
            var ops = new List<object> { PatchAdd("/fields/Microsoft.VSTS.Common.Priority", priority) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava a descrição (System.Description, HTML) de um work item. (Ok, Mensagem);
        /// 403 = sem permissão de escrita.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemDescriptionAsync(
            TfsConnectionOptions options, int id, string html, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar descrição", requireTeamProject: false);
            var ops = new List<object> { PatchAdd("/fields/System.Description", html ?? string.Empty) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava o conjunto de tags (System.Tags, CSV "a; b") de um work item.
        /// (Ok, Mensagem); 403 = sem permissão de escrita.</summary>
        /// <param name="historyComment">Tramite (System.History) gravado NA MESMA revisao da tag.
        /// Alem de deixar o motivo visivel no DevOps, ele faz a alteracao ter uma segunda operacao —
        /// e um PATCH que so zera as tags o DevOps aceita sem aplicar.</param>
        public static async Task<(bool Ok, string Message)> SetWorkItemTagsAsync(
            TfsConnectionOptions options, int id, string tagsCsv, CancellationToken ct = default,
            string? historyComment = null)
        {
            var ctx = CreateTfsAuthContext(options, "gravar tags", requireTeamProject: false);
            var want = tagsCsv ?? string.Empty;

            async Task<(bool Ok, string Message)> SendAsync(string op)
            {
                var ops = new List<object> { new { op, path = "/fields/System.Tags", value = want } };
                if (!string.IsNullOrWhiteSpace(historyComment))
                    ops.Add(PatchAdd("/fields/System.History", historyComment));
                var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
                using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
                };
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }

            try
            {
                var (ok, msg) = await SendAsync("add");
                if (!ok) return (ok, msg);

                // O DevOps devolve 200 e NAO aplica quando o valor e vazio (tirar a ULTIMA tag):
                // o 200 sozinho nao prova nada, entao confere o que ficou gravado. Se nao bateu,
                // tenta "replace" e, persistindo, avisa em vez de dar sucesso falso.
                var after = await ReadWorkItemTagsAsync(ctx, id, ct);
                if (after is null) return (true, string.Empty);      // nao deu para conferir: nao inventa erro
                if (TagsMatch(after, want)) return (true, string.Empty);

                (ok, msg) = await SendAsync("replace");
                if (!ok) return (ok, msg);
                after = await ReadWorkItemTagsAsync(ctx, id, ct);
                if (after is null || TagsMatch(after, want)) return (true, string.Empty);

                return (false, $"o DevOps aceitou mas manteve as tags '{after}' (esperado '{want}')");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Tags gravadas no item agora. Null quando nao deu para ler (nao e erro de escrita).</summary>
        private static async Task<string?> ReadWorkItemTagsAsync(
            TfsAuthContext ctx, int id, CancellationToken ct)
        {
            try
            {
                var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields=System.Tags&{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("fields", out var f)) return null;
                return f.TryGetProperty("System.Tags", out var tg) ? tg.GetString() ?? "" : "";
            }
            catch { return null; }
        }

        /// <summary>Compara dois CSV de tags ignorando ordem, espacos e maiusculas.</summary>
        private static bool TagsMatch(string a, string b)
        {
            static string[] Norm(string t) => (t ?? "")
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            return Norm(a).SequenceEqual(Norm(b), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Grava um valor numerico num campo do DevOps identificado pelo NOME configurado (ou pelo
        /// reference name). Resolve o campo no catalogo da organizacao — configurar "HH Estimado"
        /// tem que funcionar igual a "Custom.HH_Estimado". Campo inexistente vira mensagem clara,
        /// nao excecao: e um recurso opcional.
        /// </summary>
        public static async Task<(bool Ok, string Message)> SetNumericFieldAsync(
            TfsConnectionOptions options, int id, string fieldName, double value,
            CancellationToken ct = default)
        {
            if (id <= 0 || string.IsNullOrWhiteSpace(fieldName)) return (true, string.Empty);
            var ctx = CreateTfsAuthContext(options, "gravar campo", requireTeamProject: false);
            try
            {
                var map = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
                var refName = ResolveField(map, fieldName, new[] { fieldName });
                if (string.IsNullOrEmpty(refName))
                    return (false, $"o campo '{fieldName}' nao existe nesta organizacao do DevOps");

                var ops = new List<object> { PatchAdd("/fields/" + refName, value) };
                var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
                using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8,
                        "application/json-patch+json")
                };
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);

                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try
                {
                    using var d = JsonDocument.Parse(body);
                    if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg;
                }
                catch { }
                // Tipo diferente do esperado (campo texto, por exemplo) cai aqui com a mensagem
                // do proprio DevOps — e o aviso que combinamos, em vez de validar tudo antes.
                InvalidateFieldRefOnFieldError(options, (int)resp.StatusCode, msg, refName);
                return (false, $"campo '{fieldName}': {msg}");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>
        /// Nomes ALTERNATIVOS que a importacao aceita para cada campo configuravel. A tela de
        /// configuracao usa esta mesma lista ao detectar, para nao acusar como inexistente um campo
        /// que o NX encontra perfeitamente por outro nome.
        /// </summary>
        /// <summary>
        /// Nomes que o NXProject aceita para um campo. Repassa o catalogo, que e a fonte unica —
        /// detector do app, resolucao do import e criacao no Setup respondem pela mesma lista.
        /// </summary>
        public static string[] FieldAliases(string kind) => NxDevOpsFieldCatalog.Names(kind);

        /// <summary>
        /// A organizacao tem o tipo de link de PREDECESSORA (System.LinkTypes.Dependency)? E o que
        /// a opcao "sincronizar predecessoras" precisa para funcionar — sem o tipo de link, gravar
        /// a dependencia so daria erro. Null quando nao deu para consultar.
        /// </summary>
        public static async Task<bool?> HasPredecessorLinkTypeAsync(
            TfsConnectionOptions options, CancellationToken ct = default)
        {
            try
            {
                var ctx = CreateTfsAuthContext(options, "detectar tipos de link", requireTeamProject: false);
                var url = $"{ctx.OrgBase}/_apis/wit/workitemrelationtypes?{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("value", out var arr)) return null;
                foreach (var r in arr.EnumerateArray())
                    if (r.TryGetProperty("referenceName", out var rn)
                        && (rn.GetString() ?? "").StartsWith("System.LinkTypes.Dependency",
                                                             StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
            catch { return null; }
        }

        /// <summary>Onde um campo configurado foi encontrado no DevOps.</summary>
        /// <param name="Configured">O nome como esta na configuracao do NX.</param>
        /// <param name="ReferenceName">Reference name resolvido, vazio quando nao existe.</param>
        /// <param name="FieldType">Tipo declarado no processo (integer, boolean, string...).</param>
        /// <param name="Types">Tipos de work item que TEM o campo (Task, User Story...).</param>
        public sealed record FieldProbe(
            string Configured, string ReferenceName, string FieldType,
            System.Collections.Generic.List<string> Types)
        {
            public bool Exists => !string.IsNullOrEmpty(ReferenceName);
            /// <summary>
            /// Nome que REALMENTE resolveu o campo. Diferente de Configured = o nome digitado nao
            /// existe e o NX achou o campo por um nome alternativo. Continua funcionando, mas quem
            /// configurou precisa saber — senao acha que validou um nome que o DevOps nem tem.
            /// </summary>
            public string MatchedBy { get; init; } = "";
            public bool MatchedByAlias =>
                Exists && !string.Equals(MatchedBy, Configured, StringComparison.OrdinalIgnoreCase);
            /// <summary>Tipos consultados nesta deteccao — o que nao esta em Types, falta.</summary>
            public System.Collections.Generic.List<string> Queried { get; init; } = new();
            /// <summary>Tipos em que o campo NAO esta.</summary>
            public System.Collections.Generic.List<string> MissingTypes =>
                Queried.Where(t => !Types.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>
        /// Confere, no DevOps, quais dos campos configurados existem e em QUAIS tipos de work item
        /// eles estao. O catalogo da organizacao (_apis/wit/fields) responde "existe e e de que
        /// tipo"; a lista por tipo (workitemtypes/{tipo}/fields) responde "esta na Task ou na
        /// Story". Sao poucas chamadas — uma por tipo — e so quando o usuario pede.
        ///
        /// Isto NAO substitui a gravacao: regra de processo e permissao so aparecem na hora de
        /// gravar, e ai o erro do proprio DevOps e a resposta.
        /// </summary>
        public static async Task<System.Collections.Generic.List<FieldProbe>> ProbeFieldsAsync(
            TfsConnectionOptions options,
            System.Collections.Generic.IEnumerable<(string Name, string[] Aliases)> fields,
            System.Collections.Generic.IEnumerable<string>? workItemTypes = null,
            CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "detectar campos");
            var map = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
            var types = (workItemTypes
                ?? new[] { "Task", "User Story", "Feature", "Epic", "Project" }).ToList();

            // refName -> tipos que tem o campo
            var byType = new Dictionary<string, System.Collections.Generic.List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in types)
            {
                try
                {
                    var url = $"{ctx.OrgBase}/{Uri.EscapeDataString(ctx.TeamProject)}"
                            + $"/_apis/wit/workitemtypes/{Uri.EscapeDataString(t)}/fields?{QueryApiVersion}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = ctx.Authorization;
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode) continue;   // tipo inexistente no processo
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (!doc.RootElement.TryGetProperty("value", out var arr)) continue;
                    foreach (var fld in arr.EnumerateArray())
                    {
                        var rn = fld.TryGetProperty("referenceName", out var r) ? r.GetString() : null;
                        if (string.IsNullOrEmpty(rn)) continue;
                        if (!byType.TryGetValue(rn!, out var list))
                            byType[rn!] = list = new System.Collections.Generic.List<string>();
                        list.Add(t);
                    }
                }
                catch { /* um tipo que falha nao derruba a deteccao dos outros */ }
            }

            // So os tipos que o DevOps respondeu entram como "consultados": tipo inexistente no
            // processo nao pode virar "o campo falta aqui".
            var probedTypes = types.Where(t => byType.Values.Any(v =>
                v.Contains(t, StringComparer.OrdinalIgnoreCase))).ToList();
            var result = new System.Collections.Generic.List<FieldProbe>();
            foreach (var (name, aliases) in fields.Where(f => !string.IsNullOrWhiteSpace(f.Name)))
            {
                // Mesma resolucao da importacao. Sem os alternativos a deteccao mente: "HH Estimado"
                // na tela e "Esforco Estimado" na API, e o campo apareceria como inexistente.
                // Aqui a busca e em duas etapas so para saber QUAL nome resolveu — o resultado
                // final e identico ao da importacao.
                var matched = "";
                var refName = ResolveField(map, name, System.Array.Empty<string>()) ?? "";
                if (!string.IsNullOrEmpty(refName)) matched = name.Trim();
                else
                    foreach (var alias in aliases ?? System.Array.Empty<string>())
                    {
                        refName = ResolveField(map, alias, System.Array.Empty<string>()) ?? "";
                        if (string.IsNullOrEmpty(refName)) continue;
                        matched = alias;
                        break;
                    }
                var fieldType = "";
                if (!string.IsNullOrEmpty(refName))
                    lock (FieldTypeCache)
                        if (FieldTypeCache.TryGetValue(ctx.OrgBase, out var tmap)
                            && tmap.TryGetValue(refName, out var tp)) fieldType = tp;
                result.Add(new FieldProbe(name.Trim(), refName, fieldType,
                    !string.IsNullOrEmpty(refName) && byType.TryGetValue(refName, out var l)
                        ? l : new System.Collections.Generic.List<string>())
                { Queried = probedTypes, MatchedBy = matched });
            }
            return result;
        }

        /// <summary>Adiciona/remove uma tag preservando as demais. Retorna o CSV resultante.</summary>
        public static string ToggleTag(string? currentTags, string tag, bool on)
        {
            var set = (currentTags ?? string.Empty)
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim()).Where(t => t.Length > 0)
                .Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (on) set.Add(tag);
            return string.Join("; ", set);
        }

        /// <summary>Troca o pai (Feature) de um work item: remove o vínculo de pai atual e adiciona o
        /// novo (System.LinkTypes.Hierarchy-Reverse). (Ok, Mensagem); 403 = sem permissão.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemParentAsync(
            TfsConnectionOptions options, int id, int newParentId, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "trocar Feature", requireTeamProject: false);
            try
            {
                // 1) Lê as relações atuais para achar o índice do pai existente.
                var getUrl = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?$expand=relations&{QueryApiVersion}";
                using var greq = new HttpRequestMessage(HttpMethod.Get, getUrl);
                greq.Headers.Authorization = ctx.Authorization;
                greq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var gresp = await Http.SendAsync(greq, ct);
                if (!gresp.IsSuccessStatusCode) return (false, $"HTTP {(int)gresp.StatusCode}");
                using var gdoc = JsonDocument.Parse(await gresp.Content.ReadAsStringAsync(ct));

                int parentIdx = -1;
                if (gdoc.RootElement.TryGetProperty("relations", out var rels) && rels.ValueKind == JsonValueKind.Array)
                {
                    int i = 0;
                    foreach (var r in rels.EnumerateArray())
                    {
                        if (r.TryGetProperty("rel", out var rl) && rl.GetString() == "System.LinkTypes.Hierarchy-Reverse")
                        { parentIdx = i; break; }
                        i++;
                    }
                }

                var ops = new List<object>();
                if (parentIdx >= 0)
                    ops.Add(new { op = "remove", path = $"/relations/{parentIdx}" });
                ops.Add(new
                {
                    op = "add",
                    path = "/relations/-",
                    value = new { rel = "System.LinkTypes.Hierarchy-Reverse", url = $"{ctx.OrgBase}/_apis/wit/workItems/{newParentId}" }
                });

                var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
                using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
                };
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        // Cache EM DISCO dos reference names ja resolvidos. O cache de memoria so vale dentro do
        // processo: a cada abertura do NX a lista de campos da organizacao era baixada de novo e
        // custava ~2s na primeira carga do TaskBoard. Limpo por ResetMetadataCaches().
        private static string FieldRefCachePath => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NXProject", "field-refs.json");

        /// <summary>Entrada do cache em disco: o reference name e QUANDO foi resolvido.</summary>
        private sealed class FieldRefEntry
        {
            public string Ref { get; set; } = "";
            public DateTimeOffset At { get; set; }
        }

        // Validade: vale so no DIA em que foi resolvido. A primeira abertura de cada dia refaz o
        // cache (paga ~2s uma vez) e o resto do dia sai de graca. O processo do DevOps muda (campo
        // novo, campo excluido/renomeado) e o cache nao pode congelar a resposta.
        private static bool IsFieldRefFresh(FieldRefEntry e) => e.At.ToLocalTime().Date == DateTime.Today;

        /// <summary>Opcao "Ler campos do TFS em cache" (TaskBoard). Desligada, cada resolucao vai
        /// ao DevOps: mais lento, porem sempre em dia com o processo.</summary>
        public static bool FieldRefCacheEnabled { get; set; } = true;

        private static Dictionary<string, FieldRefEntry>? _fieldRefDisk;

        private static Dictionary<string, FieldRefEntry> FieldRefDisk()
        {
            if (_fieldRefDisk != null) return _fieldRefDisk;
            try
            {
                var p = FieldRefCachePath;
                if (System.IO.File.Exists(p))
                    _fieldRefDisk = JsonSerializer.Deserialize<Dictionary<string, FieldRefEntry>>(
                        System.IO.File.ReadAllText(p));
            }
            catch { /* cache e conveniencia: qualquer falha volta a resolver online */ }
            return _fieldRefDisk ??= new Dictionary<string, FieldRefEntry>(StringComparer.OrdinalIgnoreCase);
        }

        private static string? ReadFieldRefDisk(string key)
        {
            if (!FieldRefCacheEnabled) return null;
            var all = FieldRefDisk();
            lock (all)
            {
                if (!all.TryGetValue(key, out var e) || e == null) return null;
                if (!IsFieldRefFresh(e)) { all.Remove(key); return null; }
                return e.Ref;
            }
        }

        /// <summary>Descarta o que foi guardado sobre os campos desta organizacao. Chamado quando o
        /// DevOps recusa o campo (excluido ou renomeado): sem isso o cache repetiria o erro ate
        /// vencer o prazo.</summary>
        public static void InvalidateFieldRefCache(TfsConnectionOptions options)
        {
            try
            {
                var ctx = CreateTfsAuthContext(options, "limpar cache de campos", requireTeamProject: false);
                lock (_startRefCache)  _startRefCache.Remove(ctx.OrgBase);
                lock (_finishRefCache) _finishRefCache.Remove(ctx.OrgBase);
                lock (_percRefCache)   _percRefCache.Remove(ctx.OrgBase);
                var all = FieldRefDisk();
                string json;
                lock (all)
                {
                    foreach (var k in all.Keys
                                 .Where(k => k.Contains("|" + ctx.OrgBase + "|", StringComparison.OrdinalIgnoreCase))
                                 .ToList())
                        all.Remove(k);
                    json = JsonSerializer.Serialize(all);
                }
                var p = FieldRefCachePath;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
                System.IO.File.WriteAllText(p, json);
            }
            catch { /* limpar cache nunca pode derrubar a operacao */ }
        }

        // 400 do DevOps costuma ser "campo inexistente"; a mensagem citando o proprio campo
        // confirma. So nesses casos o cache e descartado — um 403 de permissao, nao.
        private static void InvalidateFieldRefOnFieldError(
            TfsConnectionOptions options, int status, string message, string? fieldRef)
        {
            if (status == 400
                || (!string.IsNullOrEmpty(fieldRef)
                    && (message ?? "").Contains(fieldRef!, StringComparison.OrdinalIgnoreCase)))
                InvalidateFieldRefCache(options);
        }

        private static void WriteFieldRefDisk(string key, string value)
        {
            if (!FieldRefCacheEnabled) return;
            try
            {
                var all = FieldRefDisk();
                string json;
                lock (all)
                {
                    all[key] = new FieldRefEntry { Ref = value, At = DateTimeOffset.UtcNow };
                    json = JsonSerializer.Serialize(all);
                }
                var p = FieldRefCachePath;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
                System.IO.File.WriteAllText(p, json);
            }
            catch { /* nao gravar o cache nunca pode derrubar a carga */ }
        }

        // Cache do reference name do campo de Data de Início por organização (evita re-resolver).
        private static readonly Dictionary<string, string> _startRefCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Reference name do campo de Data de Início (config → candidatos conhecidos), ou null.</summary>
        public static async Task<string?> ResolveStartFieldRefAsync(TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "ler campos", requireTeamProject: false);
            if (FieldRefCacheEnabled && _startRefCache.TryGetValue(ctx.OrgBase, out var cached))
                return string.IsNullOrEmpty(cached) ? null : cached;
            var startKey ="start|" + ctx.OrgBase + "|" + (options.StartFieldName ?? "");
            if (ReadFieldRefDisk(startKey) is { } savedStart)
            {
                _startRefCache[ctx.OrgBase] = savedStart;
                return string.IsNullOrEmpty(savedStart) ? null : savedStart;
            }
            try
            {
                var map = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
                var r = ResolveField(map, options.StartFieldName, StartFieldNames);
                _startRefCache[ctx.OrgBase] = r ?? "";
                WriteFieldRefDisk(startKey, r ?? "");
                return string.IsNullOrEmpty(r) ? null : r;
            }
            catch { return null; }
        }

        // Cache do reference name do campo de percentual de conclusao por organizacao.
        private static readonly Dictionary<string, string> _percRefCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Reference name do campo de percentual de conclusao (padrao "Perc_Conclusao"), ou null
        /// quando o processo nao tem o campo. Opcional de propósito: sem ele o board nao oferece
        /// o percentual e o andamento continua vindo do estado.
        /// </summary>
        public static async Task<string?> ResolvePercentFieldRefAsync(TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "ler campos", requireTeamProject: false);
            if (FieldRefCacheEnabled && _percRefCache.TryGetValue(ctx.OrgBase, out var cached))
                return string.IsNullOrEmpty(cached) ? null : cached;
            var percKey = "perc|" + ctx.OrgBase + "|" + (options.PercConclusaoFieldName ?? "");
            if (ReadFieldRefDisk(percKey) is { } saved)
            {
                _percRefCache[ctx.OrgBase] = saved;
                return string.IsNullOrEmpty(saved) ? null : saved;
            }
            try
            {
                var map = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
                var r = ResolveField(map, options.PercConclusaoFieldName, PercConclusaoFieldNames);
                _percRefCache[ctx.OrgBase] = r ?? "";
                WriteFieldRefDisk(percKey, r ?? "");
                return string.IsNullOrEmpty(r) ? null : r;
            }
            catch { return null; }
        }

        // Cache do reference name do campo de Data de Fim (Data_Fim) por organizacao.
        private static readonly Dictionary<string, string> _finishRefCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Reference name do campo de data de fim configurado (padrao "Data_Fim"),
        /// ou null se o processo nao tem o campo.</summary>
        public static async Task<string?> ResolveFinishFieldRefAsync(TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "ler campos", requireTeamProject: false);
            if (FieldRefCacheEnabled && _finishRefCache.TryGetValue(ctx.OrgBase, out var cached))
                return string.IsNullOrEmpty(cached) ? null : cached;
            var finishKey ="finish|" + ctx.OrgBase + "|" + (options.FinishFieldName ?? "");
            if (ReadFieldRefDisk(finishKey) is { } savedFinish)
            {
                _finishRefCache[ctx.OrgBase] = savedFinish;
                return string.IsNullOrEmpty(savedFinish) ? null : savedFinish;
            }
            try
            {
                var map = await LoadFieldMapCachedAsync(ctx.OrgBase, ctx.Authorization, ct);
                var r = ResolveField(map, options.FinishFieldName, FinishFieldNames);
                _finishRefCache[ctx.OrgBase] = r ?? "";
                WriteFieldRefDisk(finishKey, r ?? "");
                return string.IsNullOrEmpty(r) ? null : r;
            }
            catch { return null; }
        }

        // Cache do reference name do campo de Criterios de Aceitacao por organizacao.
        private static readonly Dictionary<string, string> _acRefCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Reference name do campo "Critérios de Aceitação" (padrão do DevOps ou por
        /// nome de exibição, conforme o idioma do processo), ou null se o processo não tem o campo.</summary>
        public static async Task<string?> ResolveAcceptanceFieldRefAsync(TfsConnectionOptions options, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "ler campos", requireTeamProject: false);
            if (_acRefCache.TryGetValue(ctx.OrgBase, out var cached)) return string.IsNullOrEmpty(cached) ? null : cached;
            try
            {
                var map = await LoadFieldMapAsync(ctx.OrgBase, ctx.Authorization, ct);
                // 1) reference name padrao; 2) nomes de exibicao conhecidos (pt/en).
                var r = map.Values.Contains(AcceptanceCriteriaRef, StringComparer.OrdinalIgnoreCase)
                    ? AcceptanceCriteriaRef
                    : ResolveField(map, null, AcceptanceFieldNames);
                _acRefCache[ctx.OrgBase] = r ?? "";
                return string.IsNullOrEmpty(r) ? null : r;
            }
            catch { return null; }
        }

        /// <summary>Lê os Critérios de Aceitação (HTML) de um work item; vazio se não houver.</summary>
        public static async Task<string> GetWorkItemAcceptanceCriteriaAsync(
            TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            var acRef = await ResolveAcceptanceFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(acRef)) return string.Empty;
            var ctx = CreateTfsAuthContext(options, "ler Critérios de Aceitação", requireTeamProject: false);
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields={Uri.EscapeDataString(acRef)}&{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return string.Empty;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("fields", out var f) && f.TryGetProperty(acRef, out var v)
                && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? string.Empty;
            return string.Empty;
        }

        /// <summary>Grava os Critérios de Aceitação (HTML) de um work item.
        /// (Ok, Mensagem); 403 = sem permissão de escrita.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemAcceptanceCriteriaAsync(
            TfsConnectionOptions options, int id, string html, CancellationToken ct = default)
        {
            var acRef = await ResolveAcceptanceFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(acRef)) return (false, "campo de Critérios de Aceitação não encontrado no DevOps");
            var ctx = CreateTfsAuthContext(options, "gravar Critérios de Aceitação", requireTeamProject: false);
            var ops = new List<object> { PatchAdd($"/fields/{acRef}", html ?? string.Empty) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Lê a Data de Início (campo Data_Inicio) de um work item, ou null.</summary>
        public static async Task<DateTime?> GetWorkItemStartDateAsync(TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            var startRef = await ResolveStartFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(startRef)) return null;
            var ctx = CreateTfsAuthContext(options, "ler Data de Início", requireTeamProject: false);
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields={Uri.EscapeDataString(startRef)}&{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                InvalidateFieldRefOnFieldError(options, (int)resp.StatusCode, "", startRef);
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("fields", out var f) && f.TryGetProperty(startRef, out var v)
                && v.ValueKind == JsonValueKind.String && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt))
                return dt.Date;   // data-only: sem converter para o fuso local (veja ReadDate)
            return null;
        }

        /// <summary>Um trecho da linha do tempo do item: bloqueio (BLOCK) com inicio, fim e quem fez.
        /// Fim nulo = ainda bloqueado agora.</summary>
        public sealed record BlockPeriod(DateTime Start, DateTime? End, string BlockedBy, string UnblockedBy)
        {
            public bool Open => End is null;
        }

        /// <summary>Auditoria de bloqueio de um work item, montada do historico do DevOps.</summary>
        public sealed record BlockAudit(
            int Id, string Title, string Type, string State,
            DateTime? ActiveSince, DateTime? ClosedAt,
            System.Collections.Generic.List<BlockPeriod> Periods)
        {
            /// <summary>Fim da janela medida: encerramento do item ou agora.</summary>
            public DateTime WindowEnd => ClosedAt ?? DateTime.Now;
            public bool StillBlocked => Periods.Any(x => x.Open);
        }

        /// <summary>
        /// Le o HISTORICO do work item no DevOps e monta a auditoria de bloqueio: desde quando ele
        /// esta em andamento (primeira ida para Active), cada vez que a tag de bloqueio entrou e
        /// saiu, e ate agora se nunca saiu. Nao grava nada no NX — e sempre online, sob demanda.
        /// </summary>
        public static async Task<BlockAudit?> LoadBlockAuditAsync(
            TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            if (id <= 0) return null;
            var ctx = CreateTfsAuthContext(options, "auditar bloqueio", requireTeamProject: false);

            // O endpoint de updates pagina em no maximo 200 por chamada ($top acima disso volta
            // 400). Item com muita revisao precisa das paginas seguintes, senao o bloqueio some.
            const int Page = 200;
            var updates = new System.Collections.Generic.List<JsonElement>();
            var docs = new System.Collections.Generic.List<JsonDocument>();
            try
            {
                for (var skip = 0; ; skip += Page)
                {
                    var url = $"{ctx.OrgBase}/_apis/wit/workItems/{id}/updates"
                            + $"?$top={Page}&$skip={skip}&{QueryApiVersion}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = ctx.Authorization;
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException(
                            $"DevOps recusou o historico do #{id}: {(int)resp.StatusCode} {resp.ReasonPhrase}");

                    var docPage = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    docs.Add(docPage);
                    if (!docPage.RootElement.TryGetProperty("value", out var page)
                        || page.ValueKind != JsonValueKind.Array) break;
                    var n = 0;
                    foreach (var u in page.EnumerateArray()) { updates.Add(u); n++; }
                    if (n < Page) break;
                }
                return BuildBlockAudit(id, updates);
            }
            finally
            {
                foreach (var d in docs) d.Dispose();
            }
        }

        /// <summary>Monta a auditoria a partir das revisoes ja lidas (ordenadas da mais antiga).</summary>
        private static BlockAudit? BuildBlockAudit(int id, System.Collections.Generic.List<JsonElement> ups)
        {
            if (ups.Count == 0) return null;

            string title = $"#{id}", type = "", state = "";
            DateTime? activeSince = null, closedAt = null;
            var periods = new System.Collections.Generic.List<BlockPeriod>();
            DateTime? openStart = null; var openBy = "";
            var wasBlocked = false;

            // A data de CADA revisao vem em System.ChangedDate.newValue. O revisedDate do topo
            // volta 9999-01-01 na revisao corrente, entao ele nao serve como relogio.
            static string FieldNew(JsonElement fields, string name) =>
                fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var f)
                && f.TryGetProperty("newValue", out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? "" : "";
            static string FieldOld(JsonElement fields, string name) =>
                fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var f)
                && f.TryGetProperty("oldValue", out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? "" : "";

            foreach (var up in ups)
            {
                up.TryGetProperty("fields", out var fields);
                var whenText = FieldNew(fields, "System.ChangedDate");
                DateTime? when = DateTime.TryParse(whenText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var wdt)
                    ? wdt.ToLocalTime() : (DateTime?)null;

                var who = up.TryGetProperty("revisedBy", out var rb)
                          && rb.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";

                var t = FieldNew(fields, "System.Title"); if (!string.IsNullOrEmpty(t)) title = t;
                var ty = FieldNew(fields, "System.WorkItemType"); if (!string.IsNullOrEmpty(ty)) type = ty;

                var st = FieldNew(fields, "System.State");
                if (!string.IsNullOrEmpty(st))
                {
                    state = st;
                    if (string.Equals(st, "Active", StringComparison.OrdinalIgnoreCase) && activeSince is null)
                        activeSince = when;
                    closedAt = IsClosedState(st) ? when : null;   // reabrir zera o encerramento
                }

                // Tag de bloqueio: compara o conjunto antigo com o novo desta revisao.
                if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("System.Tags", out _))
                {
                    var nowBlocked = HasTagIn(FieldNew(fields, "System.Tags"), BlockTagName);
                    var beforeBlocked = HasTagIn(FieldOld(fields, "System.Tags"), BlockTagName);
                    if (nowBlocked && !beforeBlocked && when is DateTime s0)
                    {
                        openStart = s0; openBy = who; wasBlocked = true;
                    }
                    else if (!nowBlocked && beforeBlocked && wasBlocked && openStart is DateTime s1)
                    {
                        periods.Add(new BlockPeriod(s1, when, openBy, who));
                        openStart = null; openBy = ""; wasBlocked = false;
                    }
                }
            }
            if (openStart is DateTime sOpen) periods.Add(new BlockPeriod(sOpen, null, openBy, ""));

            return new BlockAudit(id, title, type, state, activeSince, closedAt, periods);
        }

        /// <summary>
        /// Quantos FILHOS o work item tem no DevOps (relacao Hierarchy-Forward). O board so conhece
        /// o que veio das sprints carregadas, entao "sem filho na tela" nao quer dizer "sem filho no
        /// DevOps" — quem vai excluir precisa perguntar para o servidor. -1 quando nao deu para ler.
        /// </summary>
        public static async Task<int> CountChildrenAsync(
            TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            if (id <= 0) return 0;
            try
            {
                var ctx = CreateTfsAuthContext(options, "conferir filhos", requireTeamProject: false);
                var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?$expand=relations&{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return -1;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("relations", out var rels)
                    || rels.ValueKind != JsonValueKind.Array) return 0;
                var n = 0;
                foreach (var r in rels.EnumerateArray())
                    if (r.TryGetProperty("rel", out var rt)
                        && rt.GetString() == "System.LinkTypes.Hierarchy-Forward") n++;
                return n;
            }
            catch { return -1; }
        }

        /// <summary>Um nivel da cadeia de pais de um work item.</summary>
        public sealed record ParentLink(int Id, string Type, string Title, string State);

        /// <summary>
        /// Sobe pelo System.Parent a partir do work item informado e devolve os pais, do mais
        /// proximo ao mais alto. Serve para mostrar a que a Task esta ligada de verdade no DevOps
        /// (pode ser uma Story, mas tambem uma Feature ou outro tipo). Limitado a 8 niveis para
        /// nao girar em hierarquia circular; erro de rede devolve o que ja foi lido.
        /// </summary>
        public static async Task<List<ParentLink>> GetParentChainAsync(
            TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            var chain = new List<ParentLink>();
            if (id <= 0) return chain;
            var ctx = CreateTfsAuthContext(options, "ler hierarquia", requireTeamProject: false);
            var seen = new HashSet<int> { id };
            try
            {
                // Uma consulta por nivel: cada GET ja traz o System.Parent do proprio item, entao o
                // pai do nivel seguinte sai da mesma resposta (antes eram 2 GETs por nivel).
                var parentId = (await ReadAsync(id)).Parent;
                for (var level = 0; level < 8 && parentId > 0 && seen.Add(parentId); level++)
                {
                    var item = await ReadAsync(parentId);
                    if (item.Title == null) break;
                    chain.Add(new ParentLink(parentId, item.Type, item.Title, item.State));
                    parentId = item.Parent;
                }
            }
            catch { /* devolve o que ja foi lido */ }
            return chain;

            async Task<(int Parent, string Type, string? Title, string State)> ReadAsync(int wid)
            {
                var url = $"{ctx.OrgBase}/_apis/wit/workitems/{wid}?fields=System.Parent,System.Title,System.WorkItemType,System.State&{QueryApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = ctx.Authorization;
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return (0, "", null, "");
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("fields", out var f)) return (0, "", null, "");
                var parent = f.TryGetProperty("System.Parent", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                return (parent, GetString(f, "System.WorkItemType") ?? "",
                    GetString(f, "System.Title") ?? $"#{wid}", GetString(f, "System.State") ?? "");
            }
        }

        /// <summary>Le a Data de Fim / data alvo (campo Data_Fim) de um work item, ou null.</summary>
        public static async Task<DateTime?> GetWorkItemFinishDateAsync(TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            var finishRef = await ResolveFinishFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(finishRef)) return null;
            var ctx = CreateTfsAuthContext(options, "ler Data de Fim", requireTeamProject: false);
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields={Uri.EscapeDataString(finishRef)}&{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                InvalidateFieldRefOnFieldError(options, (int)resp.StatusCode, "", finishRef);
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("fields", out var f) && f.TryGetProperty(finishRef, out var v)
                && v.ValueKind == JsonValueKind.String && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt))
                return dt.Date;   // data-only: sem converter para o fuso local (veja ReadDate)
            return null;
        }

        /// <summary>Grava a Data de Fim / data alvo (campo Data_Fim) de um work item. null remove.
        /// (Ok, Mensagem); 403 = sem permissao.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemFinishDateAsync(
            TfsConnectionOptions options, int id, DateTime? date, CancellationToken ct = default)
        {
            var finishRef = await ResolveFinishFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(finishRef))
            {
                // Pode ser cache de "nao existe" de um campo criado depois: descarta e tenta 1x.
                InvalidateFieldRefCache(options);
                finishRef = await ResolveFinishFieldRefAsync(options, ct);
            }
            if (string.IsNullOrEmpty(finishRef)) return (false, "campo de Data de Fim nao encontrado no DevOps");
            var ctx = CreateTfsAuthContext(options, "gravar Data de Fim", requireTeamProject: false);
            var ops = date.HasValue
                ? new List<object> { PatchAdd($"/fields/{finishRef}", date.Value.ToString("yyyy-MM-ddT00:00:00Z")) }
                : new List<object> { new { op = "remove", path = $"/fields/{finishRef}" } };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>
        /// Grava o percentual de conclusao (0 a 100) de um work item; null remove o valor.
        /// O campo e opcional no DevOps: sem ele a gravacao falha com uma mensagem que diz
        /// QUAL campo falta, em vez de um erro de API cru.
        /// </summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemPercentCompleteAsync(
            TfsConnectionOptions options, int id, double? percent, CancellationToken ct = default)
        {
            var percRef = await ResolvePercentFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(percRef))
            {
                // Pode ser cache de "nao existe" de um campo criado depois: descarta e tenta 1x.
                InvalidateFieldRefCache(options);
                percRef = await ResolvePercentFieldRefAsync(options, ct);
            }
            if (string.IsNullOrEmpty(percRef))
                return (false, NxText.T(
                    "o campo de percentual de conclusão ('" + (options.PercConclusaoFieldName ?? "Perc_Conclusao")
                        + "') não existe na Task do DevOps — crie-o em Configuração → Nomes dos campos.",
                    "the percent complete field ('" + (options.PercConclusaoFieldName ?? "Perc_Conclusao")
                        + "') does not exist on the DevOps Task — create it in Configuration → Field names."));
            var ctx = CreateTfsAuthContext(options, "gravar percentual de conclusão", requireTeamProject: false);
            // Inteiro 0..100: e assim que o import grava e como o campo nasce no catalogo.
            var ops = percent.HasValue
                ? new List<object> { PatchAdd($"/fields/{percRef}", (int)Math.Round(Math.Clamp(percent.Value, 0, 100))) }
                : new List<object> { new { op = "remove", path = $"/fields/{percRef}" } };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava a Data de Início (campo Data_Inicio) de um work item. null remove.
        /// (Ok, Mensagem); 403 = sem permissão.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemStartDateAsync(
            TfsConnectionOptions options, int id, DateTime? date, CancellationToken ct = default)
        {
            var startRef = await ResolveStartFieldRefAsync(options, ct);
            if (string.IsNullOrEmpty(startRef))
            {
                // Pode ser cache de "nao existe" de um campo criado depois: descarta e tenta 1x.
                InvalidateFieldRefCache(options);
                startRef = await ResolveStartFieldRefAsync(options, ct);
            }
            if (string.IsNullOrEmpty(startRef)) return (false, "campo de Data de Início não encontrado no DevOps");
            var ctx = CreateTfsAuthContext(options, "gravar Data de Início", requireTeamProject: false);
            var ops = date.HasValue
                ? new List<object> { PatchAdd($"/fields/{startRef}", date.Value.ToString("yyyy-MM-ddT00:00:00Z")) }
                : new List<object> { new { op = "remove", path = $"/fields/{startRef}" } };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava a iteração/sprint (System.IterationPath) de um work item. (Ok, Mensagem);
        /// 403 = sem permissão de escrita.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemIterationPathAsync(
            TfsConnectionOptions options, int id, string iterationPath, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar sprint", requireTeamProject: false);
            var ops = new List<object> { PatchAdd("/fields/System.IterationPath", (iterationPath ?? string.Empty).Trim()) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava o título (System.Title) de um work item. (Ok, Mensagem);
        /// 403 = sem permissão de escrita.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemTitleAsync(
            TfsConnectionOptions options, int id, string title, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar título", requireTeamProject: false);
            var ops = new List<object> { PatchAdd("/fields/System.Title", (title ?? string.Empty).Trim()) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Exclui (move para a lixeira) um work item. (Ok, Mensagem); 403 = sem permissão.</summary>
        public static async Task<(bool Ok, string Message)> TryDeleteWorkItemAsync(
            TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "excluir work item", requireTeamProject: false);
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Lê HH estimado (OriginalEstimate), HH realizado (CompletedWork) e estado de um work item.</summary>
        public static async Task<(double? Estimate, double? Completed, string State)> GetWorkItemHoursAsync(
            TfsConnectionOptions options, int id, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "ler HH", requireTeamProject: false);
            var fields = "System.State,Microsoft.VSTS.Scheduling.OriginalEstimate,Microsoft.VSTS.Scheduling.CompletedWork";
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields={fields}&{QueryApiVersion}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return (null, null, string.Empty);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("fields", out var f)) return (null, null, string.Empty);
            double? Num(string k) => f.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null;
            var state = f.TryGetProperty("System.State", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            return (Num("Microsoft.VSTS.Scheduling.OriginalEstimate"), Num("Microsoft.VSTS.Scheduling.CompletedWork"), state);
        }

        /// <summary>Grava HH estimado (OriginalEstimate) e/ou HH realizado (CompletedWork). null = não altera
        /// aquele campo. (Ok, Mensagem); 403 = sem permissão de escrita.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemHoursAsync(
            TfsConnectionOptions options, int id, double? estimate, double? completed, CancellationToken ct = default)
        {
            var ops = new List<object>();
            if (estimate.HasValue) ops.Add(PatchAdd("/fields/Microsoft.VSTS.Scheduling.OriginalEstimate", estimate.Value));
            if (completed.HasValue) ops.Add(PatchAdd("/fields/Microsoft.VSTS.Scheduling.CompletedWork", completed.Value));
            if (ops.Count == 0) return (true, string.Empty);
            var ctx = CreateTfsAuthContext(options, "gravar HH", requireTeamProject: false);
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Grava o responsável (System.AssignedTo) de um work item. Valor vazio remove a
        /// atribuição. (Ok, Mensagem); 403 = sem permissão de escrita.</summary>
        public static async Task<(bool Ok, string Message)> SetWorkItemAssignedToAsync(
            TfsConnectionOptions options, int id, string? assignedTo, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar responsável", requireTeamProject: false);
            var ops = string.IsNullOrWhiteSpace(assignedTo)
                ? new List<object> { new { op = "remove", path = "/fields/System.AssignedTo" } }
                : new List<object> { PatchAdd("/fields/System.AssignedTo", assignedTo.Trim()) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Funde a tag de andamento no conjunto atual: remove Doing e Done e adiciona
        /// <paramref name="targetTag"/> (null/vazio = só remove), preservando as demais tags.</summary>
        public static string MergeDoingTag(string? currentTags, string? targetTag)
        {
            var tags = (currentTags ?? string.Empty)
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0
                    && !string.Equals(t, "Doing", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(t, "Done", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!string.IsNullOrWhiteSpace(targetTag)) tags.Add(targetTag.Trim());
            return string.Join("; ", tags);
        }

        /// <summary>
        /// Estado em que um card NOVO nasce: a primeira coluna do board.
        ///
        /// Era "New" fixo, que é o estado inicial do Azure DevOps. No GitProject as colunas são
        /// as do Status do projeto (Todo / In Progress / Done) e não existe "New": o card novo
        /// ficava sem coluna e não era desenhado em lugar nenhum — a fila contava a pendência
        /// ("Salvar (1)") e a tela não mostrava nada.
        /// </summary>
        public static string FirstBoardState(System.Collections.Generic.IEnumerable<string>? states)
            => states?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "New";

        /// <summary>Ordena os estados (colunas do taskboard) na ordem canônica; desconhecidos ao fim.</summary>
        public static System.Collections.Generic.List<string> OrderTaskboardStates(System.Collections.Generic.IEnumerable<string> states)
            => states.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => { var i = Array.FindIndex(TaskboardStateOrder, x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase)); return i < 0 ? int.MaxValue : i; })
                .ThenBy(s => s, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        /// <summary>Ajusta a tag de andamento (Doing/Done) de um work item: remove Doing e Done
        /// e adiciona <paramref name="targetTag"/> (null = só remove). Preserva as demais tags.
        /// Devolve (Ok, Mensagem) — 403 = sem permissão de escrita.</summary>
        /// <summary>Liga/desliga UMA tag no work item preservando todas as outras. Lê as tags
        /// atuais do servidor antes de gravar (não confia em cache local), para não apagar tags
        /// que outra gravação da mesma sessão acabou de incluir. (Ok, Mensagem).</summary>
        public static async Task<(bool Ok, string Message)> SetSingleTagAsync(
            TfsConnectionOptions options, int id, string tag, bool on, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar tag", requireTeamProject: false);
            string current = "";
            try
            {
                var getUrl = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields=System.Tags&{QueryApiVersion}";
                using var greq = new HttpRequestMessage(HttpMethod.Get, getUrl);
                greq.Headers.Authorization = ctx.Authorization;
                using var gresp = await Http.SendAsync(greq, ct);
                if (gresp.IsSuccessStatusCode)
                {
                    using var gdoc = JsonDocument.Parse(await gresp.Content.ReadAsStringAsync(ct));
                    if (gdoc.RootElement.TryGetProperty("fields", out var gf)
                        && gf.TryGetProperty("System.Tags", out var tg) && tg.ValueKind == JsonValueKind.String)
                        current = tg.GetString() ?? "";
                }
            }
            catch { }

            if (HasTagIn(current, tag) == on) return (true, "");   // já está como queremos

            var ops = new List<object> { PatchAdd("/fields/System.Tags", ToggleTag(current, tag, on)) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode) return (true, "");
            return (false, $"HTTP {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
        }

        private static bool HasTagIn(string? tags, string tag) =>
            !string.IsNullOrEmpty(tags)
            && tags.Split(';').Any(x => x.Trim().Equals(tag, StringComparison.OrdinalIgnoreCase));

        public static async Task<(bool Ok, string Message)> SetDoingTagAsync(
            TfsConnectionOptions options, int id, string? targetTag, CancellationToken ct = default)
        {
            var ctx = CreateTfsAuthContext(options, "gravar tag", requireTeamProject: false);
            string current = "";
            try
            {
                var getUrl = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?fields=System.Tags&{QueryApiVersion}";
                using var greq = new HttpRequestMessage(HttpMethod.Get, getUrl);
                greq.Headers.Authorization = ctx.Authorization;
                using var gresp = await Http.SendAsync(greq, ct);
                if (gresp.IsSuccessStatusCode)
                {
                    using var gdoc = JsonDocument.Parse(await gresp.Content.ReadAsStringAsync(ct));
                    if (gdoc.RootElement.TryGetProperty("fields", out var gf)
                        && gf.TryGetProperty("System.Tags", out var tg) && tg.ValueKind == JsonValueKind.String)
                        current = tg.GetString() ?? "";
                }
            }
            catch { }

            var newTags = MergeDoingTag(current, targetTag);

            var ops = new List<object> { PatchAdd("/fields/System.Tags", newTags) };
            var url = $"{ctx.OrgBase}/_apis/wit/workitems/{id}?{QueryApiVersion}";
            using var req = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json")
            };
            req.Headers.Authorization = ctx.Authorization;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, string.Empty);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"HTTP {(int)resp.StatusCode}";
                try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg; } catch { }
                return (false, msg);
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>
        /// Verdadeiro se o usuário atual pode sincronizar: grupo administrador vazio (liberado para
        /// todos) OU o usuário autenticado no DevOps é membro do grupo. Fail-open (libera) quando
        /// não é possível identificar o usuário, para não travar por falha de rede/API.
        /// </summary>
        public static async Task<bool> CanCurrentUserSyncAsync(
            TfsConnectionOptions options, IEnumerable<string>? admMembers, CancellationToken ct = default)
        {
            var members = (admMembers ?? Enumerable.Empty<string>())
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim().ToLowerInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (members.Count == 0) return true;              // sem grupo → liberado
            var userKeys = await GetCurrentUserKeysAsync(options, ct);
            if (userKeys.Count == 0) return true;             // não identificou → fail-open
            return userKeys.Any(k => members.Contains(k));
        }

        /// <summary>
        /// Validação AO VIVO do grupo administrador (Adm_NX) no momento do Sincronizar: relê o campo
        /// direto do work item Project no DevOps (não usa o cache do .nxp nem o checkbox), resolve os
        /// membros e compara com o usuário autenticado. Regras: campo vazio/ausente → libera; membros
        /// não resolvíveis (rede/escopo) ou usuário não identificável → fail-open (libera, sem travar
        /// por falha técnica). Devolve (Allowed, GroupName) — GroupName para a mensagem de bloqueio.
        /// </summary>
        public static async Task<(bool Allowed, string GroupName)> CanCurrentUserSyncLiveAsync(
            TfsConnectionOptions options, int rootWorkItemId, string? fieldName, CancellationToken ct = default)
        {
            var field = string.IsNullOrWhiteSpace(fieldName) ? "Adm_NX" : fieldName.Trim();
            if (options == null || string.IsNullOrWhiteSpace(options.OrganizationUrl)
                || string.IsNullOrWhiteSpace(options.PersonalAccessToken) || rootWorkItemId <= 0)
                return (true, "");

            var orgBase = options.OrganizationUrl.TrimEnd('/');
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));

            // Relê o work item Project ao vivo, com todos os campos ($expand=all).
            var items = await LoadWorkItemsAsync(orgBase, auth, new[] { rootWorkItemId },
                new List<string> { "System.Id" }, ct, expandRelations: true);
            if (!items.TryGetValue(rootWorkItemId, out var root) || root.Fields.ValueKind != JsonValueKind.Object)
                return (true, "");

            var (display, id) = ReadGroupField(root.Fields, null, field);
            if (string.IsNullOrWhiteSpace(display)) return (true, "");   // vazio/ausente → libera

            var members = await ResolveAdmGroupMemberKeysAsync(options, orgBase, auth, display, id, ct);
            if (members.Count == 0) return (true, display);             // não resolveu → fail-open
            var userKeys = await GetCurrentUserKeysAsync(options, ct);
            if (userKeys.Count == 0) return (true, display);           // não identificou → fail-open
            var set = new HashSet<string>(members, StringComparer.OrdinalIgnoreCase);
            return (userKeys.Any(k => set.Contains(k)), display);
        }

        /// <summary>
        /// Adm_NX RESTRITO, para gravação automática (NxAgentApi / agentes do NXPilot): sobe do item
        /// até o topo da hierarquia (o Work Item Project), relê o campo do grupo ao vivo e só libera
        /// quem está no grupo. Diferente da tela, falha técnica NEGA: não ler o grupo, não
        /// identificar o dono do PAT ou não achar o item. Grupo vazio/regra desligada: libera (não
        /// há regra configurada). Devolve também o tipo, o título e a iteração do item, que quem
        /// cria filhos usa.
        /// </summary>
        public static async Task<(bool Allowed, string Group, string Reason, int RootId, string ItemType, string ItemTitle, string IterationPath)>
            CheckAdmRestrictedForItemAsync(TfsConnectionOptions options, int itemId, CancellationToken ct = default)
        {
            try
            {
                if (options == null || string.IsNullOrWhiteSpace(options.OrganizationUrl) || string.IsNullOrWhiteSpace(options.PersonalAccessToken) || itemId <= 0)
                    return (false, "", "conexão incompleta (organização/PAT) ou item inválido", 0, "", "", "");
                var orgBase = options.OrganizationUrl.TrimEnd('/');
                var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + options.PersonalAccessToken)));
                var fields = new List<string> { "System.Id", "System.Parent", "System.WorkItemType", "System.Title", "System.IterationPath" };

                string type = "", title = "", iteration = "";
                var current = itemId;
                var rootId = itemId;
                for (var depth = 0; depth < 15 && current > 0; depth++)
                {
                    var got = await LoadWorkItemsAsync(orgBase, auth, new[] { current }, fields, ct);
                    if (!got.TryGetValue(current, out var wi))
                        return (false, "", depth == 0 ? $"item #{itemId} não encontrado (ou sem acesso)" : $"pai #{current} não encontrado (ou sem acesso)", 0, "", "", "");
                    if (depth == 0) { type = wi.WorkItemType; title = wi.Title; iteration = wi.IterationPath; }
                    rootId = current;
                    current = wi.Fields.ValueKind == JsonValueKind.Object && wi.Fields.TryGetProperty("System.Parent", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                }

                if (!options.AdmGroupFieldEnabled)
                    return (true, "", "regra Adm_NX desligada no NXProject", rootId, type, title, iteration);
                var field = string.IsNullOrWhiteSpace(options.AdmGroupFieldName) ? "Adm_NX" : options.AdmGroupFieldName.Trim();
                var roots = await LoadWorkItemsAsync(orgBase, auth, new[] { rootId }, new List<string> { "System.Id" }, ct, expandRelations: true);
                if (!roots.TryGetValue(rootId, out var root) || root.Fields.ValueKind != JsonValueKind.Object)
                    return (false, "", $"não deu para ler o Work Item Project #{rootId}", rootId, type, title, iteration);

                var (display, id) = ReadGroupField(root.Fields, null, field);
                if (string.IsNullOrWhiteSpace(display))
                    return (true, "", $"sem grupo {field} no Work Item Project #{rootId}", rootId, type, title, iteration);

                var members = await ResolveAdmGroupMemberKeysAsync(options, orgBase, auth, display, id, ct);
                if (members.Count == 0) return (false, display, $"não deu para ler os membros do grupo {display}", rootId, type, title, iteration);
                var userKeys = await GetCurrentUserKeysAsync(options, ct);
                if (userKeys.Count == 0) return (false, display, "não deu para identificar o dono do PAT", rootId, type, title, iteration);
                var set = new HashSet<string>(members, StringComparer.OrdinalIgnoreCase);
                return userKeys.Any(k => set.Contains(k))
                    ? (true, display, $"no grupo {display}", rootId, type, title, iteration)
                    : (false, display, $"fora do grupo {display} ({field} do Work Item Project #{rootId})", rootId, type, title, iteration);
            }
            catch (Exception ex)
            {
                return (false, "", "falha ao conferir: " + ex.Message, 0, "", "", "");
            }
        }

        /// <summary>
        /// Resolve os membros de um grupo do DevOps pelo nome de exibição (Graph API, vssps),
        /// retornando chaves de identidade (e-mail/principalName/displayName, em minúsculas).
        /// Subgrupos são expandidos. Lista vazia se o grupo não for encontrado.
        /// </summary>
        private static async Task<List<string>> ResolveGroupMemberKeysAsync(
            string orgBase, AuthenticationHeaderValue auth, string groupName, CancellationToken ct)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // O valor do campo Adm_NX (string) pode vir como "[Escopo]\\Grupo"; compara também
            // pela folha (nome do grupo após o último "\\").
            var wantLeaf = groupName?.Split('\\').LastOrDefault()?.Trim();
            foreach (var vsspsBase in GetDevOpsIdentityApiBaseCandidates(orgBase))
            {
                if (!vsspsBase.Contains("vssps", StringComparison.OrdinalIgnoreCase)) continue;
                var baseUrl = vsspsBase.TrimEnd('/');

                // 1) Descriptor do grupo pelo displayName/principalName (paginado).
                string? groupDescriptor = null;
                string? continuation = null; var safety = 0;
                do
                {
                    var url = $"{baseUrl}/_apis/graph/groups?api-version=6.0-preview.1" +
                              (string.IsNullOrEmpty(continuation) ? "" : $"&continuationToken={Uri.EscapeDataString(continuation)}");
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = auth;
                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode) break;
                    var text = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var g in arr.EnumerateArray())
                        {
                            var dn = ReadPickerString(g, "displayName")?.Trim();
                            var pn = ReadPickerString(g, "principalName")?.Trim();
                            // principalName costuma ser "[Escopo]\\Nome" — compara pela parte final.
                            var pnLeaf = pn?.Split('\\').LastOrDefault()?.Trim();
                            if (string.Equals(dn, groupName, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(pn, groupName, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(pnLeaf, groupName, StringComparison.OrdinalIgnoreCase)
                                || (!string.IsNullOrEmpty(wantLeaf) &&
                                    (string.Equals(dn, wantLeaf, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(pnLeaf, wantLeaf, StringComparison.OrdinalIgnoreCase))))
                            { groupDescriptor = ReadPickerString(g, "descriptor"); break; }
                        }
                    if (groupDescriptor != null) break;
                    continuation = resp.Headers.TryGetValues("X-MS-ContinuationToken", out var hv) ? hv.FirstOrDefault() : null;
                }
                while (!string.IsNullOrEmpty(continuation) && ++safety < 10000);

                if (groupDescriptor == null) continue;

                await CollectGroupMemberKeysAsync(baseUrl, auth, groupDescriptor, keys,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, ct);
                if (keys.Count > 0) break;
            }
            return keys.ToList();
        }

        // Percorre os membros (direção "down") de um grupo, expandindo subgrupos até 5 níveis.
        private static async Task CollectGroupMemberKeysAsync(
            string baseUrl, AuthenticationHeaderValue auth, string descriptor,
            HashSet<string> keys, HashSet<string> visited, int depth, CancellationToken ct)
        {
            if (depth > 5 || !visited.Add(descriptor)) return;
            var url = $"{baseUrl}/_apis/graph/memberships/{Uri.EscapeDataString(descriptor)}" +
                      "?direction=down&api-version=6.0-preview.1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = auth;
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return;
            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

            var memberDescriptors = new List<string>();
            foreach (var m in arr.EnumerateArray())
            {
                var md = ReadPickerString(m, "memberDescriptor");
                if (!string.IsNullOrWhiteSpace(md)) memberDescriptors.Add(md!);
            }

            foreach (var md in memberDescriptors)
            {
                // Tenta como usuário; se não for, trata como subgrupo e expande.
                var userUrl = $"{baseUrl}/_apis/graph/users/{Uri.EscapeDataString(md)}?api-version=6.0-preview.1";
                using var ureq = new HttpRequestMessage(HttpMethod.Get, userUrl);
                ureq.Headers.Authorization = auth;
                using var uresp = await Http.SendAsync(ureq, ct);
                if (uresp.IsSuccessStatusCode)
                {
                    var ut = await uresp.Content.ReadAsStringAsync(ct);
                    using var udoc = JsonDocument.Parse(ut);
                    var u = udoc.RootElement;
                    AddIdentityKey(keys, ReadPickerString(u, "mailAddress"));
                    AddIdentityKey(keys, ReadPickerString(u, "principalName"));
                    AddIdentityKey(keys, ReadPickerString(u, "displayName"));
                }
                else
                {
                    await CollectGroupMemberKeysAsync(baseUrl, auth, md, keys, visited, depth + 1, ct);
                }
            }
        }

        public static async Task<List<DevOpsUserInfo>> FetchUsersByFilterAsync(
            TfsConnectionOptions options, string filter, CancellationToken ct = default)
        {
            const int maxResults = 50;

            var conn = CreateTfsAuthContext(options, "Discovery", requireTeamProject: false);
            filter = filter?.Trim() ?? string.Empty;
            if (filter.Length > 30)
                filter = filter[..30];

            // 1) Identity Picker — mesma API usada pelo seletor de @mencao do DevOps.
            //    Faz busca por substring de forma confiavel (inclusive orgs AAD).
            //    So funciona com um termo de busca; filtro vazio cai no endpoint de identidades.
            var failures = new List<string>();

            if (!string.IsNullOrWhiteSpace(filter))
            {
                var picked = await TryIdentityPickerAsync(conn, filter, ct, failures);
                if (picked is { Count: > 0 })
                    return picked;
            }
            else
            {
                // Filtro vazio: lista os usuarios da organizacao (Graph + User Entitlements).
                var all = await TryGraphUsersAsync(conn, ct, failures)
                          ?? await TryUserEntitlementsAsync(conn, ct, failures);
                if (all is { Count: > 0 })
                    return all;
            }

            var users = new Dictionary<string, DevOpsUserInfo>(StringComparer.OrdinalIgnoreCase);
            JsonDocument? doc = null;

            foreach (var identityBase in GetDevOpsIdentityApiBaseCandidates(conn.OrgBase))
            {
                var url =
                    $"{identityBase}/_apis/identities" +
                    $"?searchFilter=General" +
                    (string.IsNullOrWhiteSpace(filter) ? string.Empty : $"&filterValue={Uri.EscapeDataString(filter)}") +
                    $"&queryMembership=None" +
                    $"&{ApiVersion}";

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = conn.Authorization;
                using var resp = await Http.SendAsync(req, ct);
                var responseText = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    doc = JsonDocument.Parse(responseText);
                    break;
                }

                failures.Add(
                    $"URL: {url}\nStatus HTTP: {(int)resp.StatusCode} {resp.ReasonPhrase}" +
                    (string.IsNullOrWhiteSpace(responseText)
                        ? string.Empty
                        : $"\nResposta: {TrimDiscoveryResponse(responseText)}"));
            }

            if (doc == null)
                throw new InvalidOperationException(BuildDiscoveryUserError(
                    0,
                    "Identity endpoint failed",
                    string.Join("\n\n---\n\n", failures),
                    conn.TeamProject));

            using (doc)
            {
            if (!doc.RootElement.TryGetProperty("value", out var values) ||
                values.ValueKind != JsonValueKind.Array)
                return [];

            foreach (var identity in values.EnumerateArray())
            {
                var name =
                    ReadIdentitySearchProperty(identity, "displayName") ??
                    ReadIdentitySearchProperty(identity, "providerDisplayName") ??
                    ReadIdentitySearchProperty(identity, "customDisplayName") ??
                    string.Empty;
                var email =
                    ReadIdentitySearchProperty(identity, "uniqueName") ??
                    ReadIdentitySearchProperty(identity, "mail") ??
                    ReadIdentitySearchProperty(identity, "Mail") ??
                    ReadIdentitySearchProperty(identity, "Account") ??
                    ReadIdentitySearchProperty(identity, "signInAddress") ??
                    string.Empty;

                if (string.IsNullOrWhiteSpace(name))
                    name = email;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                if (!string.IsNullOrWhiteSpace(filter) && !MatchesUserFilter(name, email, filter))
                    continue;

                var key = !string.IsNullOrWhiteSpace(email) ? email : name;
                users.TryAdd(key, new DevOpsUserInfo(name.Trim(), (email ?? string.Empty).Trim()));
                if (users.Count >= maxResults)
                    break;
            }
            }

            return users.Values
                .OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        private static IEnumerable<string> GetDevOpsApiBaseCandidates(string orgBase)
        {
            orgBase = orgBase.TrimEnd('/');
            yield return orgBase;

            if (orgBase.Contains(".visualstudio.com", StringComparison.OrdinalIgnoreCase) &&
                !orgBase.EndsWith("/DefaultCollection", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"{orgBase}/DefaultCollection";
            }
        }

        private static IEnumerable<string> GetDevOpsIdentityApiBaseCandidates(string orgBase)
        {
            orgBase = orgBase.TrimEnd('/');
            yield return orgBase;

            if (Uri.TryCreate(orgBase, UriKind.Absolute, out var uri))
            {
                var host = uri.Host;
                if (host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
                {
                    var org = host[..^".visualstudio.com".Length];
                    if (!string.IsNullOrWhiteSpace(org))
                    {
                        yield return $"https://vssps.dev.azure.com/{org}";
                        yield return $"https://{org}.vssps.visualstudio.com";
                    }
                }
                else if (host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase))
                {
                    var org = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(org))
                        yield return $"https://vssps.dev.azure.com/{org}";
                }
            }

            if (orgBase.Contains(".visualstudio.com", StringComparison.OrdinalIgnoreCase) &&
                !orgBase.EndsWith("/DefaultCollection", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"{orgBase}/DefaultCollection";
            }
        }

        private static bool MatchesUserFilter(string? name, string? email, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return false;

            return (!string.IsNullOrWhiteSpace(name) &&
                    name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (!string.IsNullOrWhiteSpace(email) &&
                    email.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string? ReadIdentitySearchProperty(JsonElement identity, string name)
        {
            if (identity.TryGetProperty(name, out var direct))
                return ReadIdentitySearchValue(direct);

            if (identity.TryGetProperty("properties", out var props) &&
                props.ValueKind == JsonValueKind.Object &&
                props.TryGetProperty(name, out var prop))
            {
                return ReadIdentitySearchValue(prop);
            }

            return null;
        }

        private static string? ReadIdentitySearchValue(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
                return value.GetString();

            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty("$value", out var typedValue) &&
                    typedValue.ValueKind == JsonValueKind.String)
                    return typedValue.GetString();
                if (value.TryGetProperty("value", out var plainValue) &&
                    plainValue.ValueKind == JsonValueKind.String)
                    return plainValue.GetString();
            }

            return null;
        }

        private static string TrimDiscoveryResponse(string response)
        {
            if (string.IsNullOrWhiteSpace(response))
                return string.Empty;

            var compact = Regex.Replace(response, "<.*?>", " ");
            compact = Regex.Replace(compact, @"\s+", " ").Trim();
            if (string.IsNullOrWhiteSpace(compact))
                compact = response.Trim();

            const int max = 700;
            return compact.Length <= max ? compact : compact[..max] + "...";
        }

        private static string BuildDiscoveryUserError(int statusCode, string? reason, string response, string project, string? url = null)
        {
            var scope = string.IsNullOrWhiteSpace(project)
                ? "Escopo: organização"
                : $"Projeto configurado: {project}";
            var urlText = string.IsNullOrWhiteSpace(url)
                ? string.Empty
                : $"URL: {url}\n\n";

            if (statusCode == 401)
            {
                return BuildDiscoveryTokenPermissionError(
                    "Discovery de pessoas DevOps/TFS",
                    statusCode,
                    reason,
                    response,
                    project,
                    url);
            }

            if (statusCode == 403)
            {
                if (!string.IsNullOrWhiteSpace(url) &&
                    url.Contains("/_apis/identities", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildDiscoveryTokenPermissionError(
                        "Discovery de pessoas DevOps/TFS",
                        statusCode,
                        reason,
                        response,
                        project,
                        url);
                }

                return
                    "O Azure DevOps/TFS autenticou o token, mas bloqueou o acesso aos work items deste projeto.\n\n" +
                    urlText +
                    $"Status HTTP: {statusCode} {reason}\n\n" +
                    "Verifique se o usuário dono do PAT tem acesso ao Team Project e permissão para ler Work Items.\n\n" +
                    scope +
                    (string.IsNullOrWhiteSpace(response) ? string.Empty : $"\n\nResposta: {response}");
            }

            return
                $"Falha no Discovery de usuários DevOps.\n\n" +
                urlText +
                $"Status: {statusCode} {reason}\n" +
                (string.IsNullOrWhiteSpace(response) ? string.Empty : $"Resposta: {response}");
        }

        private static string BuildDiscoveryTokenPermissionError(
            string action,
            int statusCode,
            string? reason,
            string response,
            string project,
            string? url = null)
        {
            var scope = string.IsNullOrWhiteSpace(project)
                ? "Projeto configurado: (não informado)"
                : $"Projeto configurado: {project}";
            var technical = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(url))
                technical.AppendLine($"URL: {url}");
            if (statusCode > 0)
                technical.AppendLine($"Detalhe técnico: HTTP {statusCode} {reason}");
            if (!string.IsNullOrWhiteSpace(response))
            {
                technical.AppendLine("Resposta técnica:");
                technical.AppendLine(response);
            }

            return
                $"Não foi possível autenticar no Azure DevOps/TFS para executar: {action}.\n\n" +
                "Atualize o Personal Access Token (PAT) desta organização e salve novamente no NXProject com a opção de lembrar token.\n\n" +
                "No Azure DevOps, habilite no PAT:\n" +
                "- Identity: Read (necessário para Discovery de pessoas)\n" +
                "- Work Items: Read ou Work Items: Read & Write (necessário para cronograma, importação, sync e Discovery de projetos)\n\n" +
                "Se o token já foi alterado no portal, cole o novo valor na configuração TFS/DevOps do NXProject e salve.\n\n" +
                scope +
                (technical.Length == 0 ? string.Empty : $"\n\n{technical.ToString().TrimEnd()}");
        }

        // Mesma mudanca dos tipos de board: o nivel Story sai do mapa configuravel. Os nomes de
        // fabrica cobrem os processos Agile, Scrum e CMMI, como a lista fixa cobria.
        private static bool IsStoryType(string? type) =>
            NxLevelMap.Current.Is(type, NxLevel.Story);

        /// <summary>
        /// Ordena as sprints por inicio, atribui numeros sequenciais (1..N) e,
        /// quando uma sprint nao traz finishDate, fecha a janela no inicio da
        /// proxima (sprints contiguas). Devolve a lista numerada.
        /// </summary>
        private static List<Sprint> NumberSprints(IEnumerable<Sprint> sprints)
        {
            var ordered = sprints
                .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(s => s.Start)
                .ToList();

            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].Number = i + 1;
                // Sem fim explicito (ou fim antes do inicio): usa o inicio da proxima.
                if (ordered[i].End <= ordered[i].Start && i + 1 < ordered.Count)
                    ordered[i].End = ordered[i + 1].Start;
            }

            return ordered;
        }

        /// <summary>
        /// A partir dos work items importados e do mapa de datas das sprints,
        /// calcula como ancorar a numeração sequencial das sprints (começando da 1):
        ///  - <c>anchor</c>: data de início da PRIMEIRA sprint efetivamente usada
        ///    pelos work items (a que vira "Sprint 1"); null se nenhum item tem sprint.
        ///  - <c>durationDays</c>: cadência real das sprints (dias corridos) — a
        ///    diferença mais frequente entre inícios de sprints consecutivas, usando
        ///    TODAS as iterations (não só as usadas) para não inflar com sprints
        ///    puladas; null se não há dados suficientes (mantém o padrão do projeto).
        /// </summary>
        private static (DateTime? anchor, int? durationDays) ComputeSprintAnchor(
            IEnumerable<WorkItem> items, Dictionary<string, DateTime> sprintStarts)
        {
            // Início da 1a sprint usada por uma Feature/Story (Project/Epic não contam).
            DateTime? anchor = null;
            foreach (var it in items)
            {
                if (!IsFeatureOrStoryType(it.WorkItemType)) continue;
                if (string.IsNullOrWhiteSpace(it.IterationPath)) continue;
                if (!sprintStarts.TryGetValue(it.IterationPath.Trim(), out var s)) continue;
                if (anchor == null || s.Date < anchor.Value)
                    anchor = s.Date;
            }

            // Cadência: diferença mais comum (em dias corridos) entre inícios de
            // sprints consecutivas, considerando todas as iterations conhecidas.
            int? duration = null;
            var allStarts = sprintStarts.Values
                .Select(d => d.Date).Distinct().OrderBy(d => d).ToList();
            if (allStarts.Count >= 2)
            {
                var gapCounts = new Dictionary<int, int>();
                for (int i = 1; i < allStarts.Count; i++)
                {
                    int gap = (int)Math.Round((allStarts[i] - allStarts[i - 1]).TotalDays);
                    if (gap > 0)
                        gapCounts[gap] = gapCounts.TryGetValue(gap, out var c) ? c + 1 : 1;
                }
                if (gapCounts.Count > 0)
                    duration = gapCounts
                        .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
                        .First().Key;
            }

            return (anchor, duration);
        }

        private static async Task<List<(int parent, int child)>> LoadHierarchyEdgesAsync(
            string orgBase, string project, AuthenticationHeaderValue auth, int rootId, CancellationToken ct)
        {
            var wiql =
                "SELECT [System.Id] FROM WorkItemLinks " +
                $"WHERE [Source].[System.Id] = {rootId} " +
                "AND [System.Links.LinkType] = 'System.LinkTypes.Hierarchy-Forward' " +
                "MODE(Recursive)";

            var url = $"{orgBase}/{Uri.EscapeDataString(project)}/_apis/wit/wiql?{ApiVersion}";
            var body = JsonSerializer.Serialize(new { query = wiql });

            using var doc = await PostJsonAsync(url, body, auth, ct);
            var edges = new List<(int, int)>();
            if (doc.RootElement.TryGetProperty("workItemRelations", out var rels))
            {
                foreach (var rel in rels.EnumerateArray())
                {
                    if (!rel.TryGetProperty("target", out var target) ||
                        target.ValueKind != JsonValueKind.Object)
                        continue;

                    int childId = target.GetProperty("id").GetInt32();

                    if (rel.TryGetProperty("source", out var source) &&
                        source.ValueKind == JsonValueKind.Object &&
                        source.TryGetProperty("id", out var sid))
                    {
                        edges.Add((sid.GetInt32(), childId));
                    }
                }
            }
            return edges;
        }

        // Retorna pares (predecessorTfsId, successorTfsId) para todos os links
        // Dependency-Reverse dentro do escopo de IDs fornecido.
        private static async Task<List<(int predecessor, int successor)>> LoadDependencyLinksAsync(
            string orgBase, string project, AuthenticationHeaderValue auth,
            IEnumerable<int> scopeIds, CancellationToken ct)
        {
            var idSet = scopeIds.ToHashSet();
            if (idSet.Count == 0)
                return new List<(int, int)>();

            // WIQL: todos os links de dependência cujo SOURCE está no escopo.
            // "Dependency-Reverse" visto do successor = "A predecessor of B":
            //   source = successor (B), target = predecessor (A).
            var idList = string.Join(",", idSet);
            var wiql =
                "SELECT [System.Id] FROM WorkItemLinks " +
                $"WHERE [Source].[System.Id] IN ({idList}) " +
                "AND [System.Links.LinkType] = 'System.LinkTypes.Dependency-Reverse' " +
                "MODE(MayContain)";

            var url = $"{orgBase}/{Uri.EscapeDataString(project)}/_apis/wit/wiql?{ApiVersion}";
            var body = JsonSerializer.Serialize(new { query = wiql });

            using var doc = await PostJsonAsync(url, body, auth, ct);
            var links = new List<(int, int)>();
            if (!doc.RootElement.TryGetProperty("workItemRelations", out var rels))
                return links;

            foreach (var rel in rels.EnumerateArray())
            {
                if (!rel.TryGetProperty("source", out var src) || src.ValueKind != JsonValueKind.Object)
                    continue;
                if (!rel.TryGetProperty("target", out var tgt) || tgt.ValueKind != JsonValueKind.Object)
                    continue;

                int successor   = src.GetProperty("id").GetInt32();
                int predecessor = tgt.GetProperty("id").GetInt32();
                links.Add((predecessor, successor));
            }
            return links;
        }

        private static async Task<Dictionary<int, WorkItem>> LoadWorkItemsAsync(
            string orgBase, AuthenticationHeaderValue auth, IEnumerable<int> ids,
            List<string> fields, CancellationToken ct, bool expandRelations = false)
        {
            var result = new Dictionary<int, WorkItem>();
            var idList = ids.Distinct().ToList();
            const int batchSize = 200;

            for (int i = 0; i < idList.Count; i += batchSize)
            {
                var chunk = idList.Skip(i).Take(batchSize).ToArray();
                var url = $"{orgBase}/_apis/wit/workitemsbatch?{ApiVersion}";
                // workitemsbatch nao aceita "fields" junto com "$expand": com relations,
                // pedimos "all" (traz todos os campos + relations).
                var body = expandRelations
                    ? JsonSerializer.Serialize(new Dictionary<string, object> { ["ids"] = chunk, ["$expand"] = "all" })
                    : JsonSerializer.Serialize(new { ids = chunk, fields });

                using var doc = await PostJsonAsync(url, body, auth, ct);
                if (!doc.RootElement.TryGetProperty("value", out var arr))
                    continue;

                foreach (var wi in arr.EnumerateArray())
                {
                    int id = wi.GetProperty("id").GetInt32();
                    var f = wi.GetProperty("fields");
                    result[id] = new WorkItem
                    {
                        Id = id,
                        Title = GetString(f, "System.Title") ?? $"#{id}",
                        WorkItemType = GetString(f, "System.WorkItemType") ?? string.Empty,
                        State = GetString(f, "System.State") ?? string.Empty,
                        Assignee = GetIdentityName(f, "System.AssignedTo"),
                        AssigneeName = GetIdentityDisplayName(f, "System.AssignedTo"),
                        AssigneeEmail = GetIdentityUniqueName(f, "System.AssignedTo"),
                        IterationPath = GetString(f, "System.IterationPath") ?? string.Empty,
                        Description = GetString(f, "System.Description") ?? string.Empty,
                        Tags = GetString(f, "System.Tags") ?? string.Empty,
                        StackRank = GetBacklogRank(f),
                        Fields = f.Clone(),
                        Relations = wi.TryGetProperty("relations", out var relEl) &&
                                    relEl.ValueKind == JsonValueKind.Array
                            ? relEl.Clone()
                            : (JsonElement?)null
                    };
                }
            }
            return result;
        }

        /// <summary>
        /// Acha o link de pai (System.LinkTypes.Hierarchy-Reverse) nas relations de
        /// um work item: devolve o id do pai e o índice da relação (para remoção).
        /// </summary>
        private static (int? parentId, int relIndex) FindParentRelation(WorkItem wi)
        {
            if (wi.Relations is not { ValueKind: JsonValueKind.Array } rels)
                return (null, -1);

            int index = 0;
            foreach (var rel in rels.EnumerateArray())
            {
                var relType = rel.TryGetProperty("rel", out var rt) ? rt.GetString() : null;
                if (string.Equals(relType, "System.LinkTypes.Hierarchy-Reverse", StringComparison.OrdinalIgnoreCase))
                {
                    var url = rel.TryGetProperty("url", out var u) ? u.GetString() : null;
                    var pid = ParseIdFromUrl(url);
                    return (pid, index);
                }
                index++;
            }
            return (null, -1);
        }

        private static List<(int id, int index)> FindPredecessorRelations(WorkItem wi)
        {
            var result = new List<(int id, int index)>();
            if (wi.Relations is not { ValueKind: JsonValueKind.Array } rels)
                return result;

            int index = 0;
            foreach (var rel in rels.EnumerateArray())
            {
                var relType = rel.TryGetProperty("rel", out var rt) ? rt.GetString() : null;
                if (string.Equals(relType, "System.LinkTypes.Dependency-Reverse", StringComparison.OrdinalIgnoreCase))
                {
                    var url = rel.TryGetProperty("url", out var u) ? u.GetString() : null;
                    var predecessorId = ParseIdFromUrl(url);
                    if (predecessorId.HasValue)
                        result.Add((predecessorId.Value, index));
                }
                index++;
            }

            return result;
        }

        private static int? ParseIdFromUrl(string? url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var slash = url.LastIndexOf('/');
            return slash >= 0 && int.TryParse(url[(slash + 1)..], out var id) ? id : null;
        }

        private static string ToPlainText(string? html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return string.Empty;

            var text = Regex.Replace(html, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, "</p\\s*>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, "<.*?>", string.Empty);
            text = System.Net.WebUtility.HtmlDecode(text);
            return Regex.Replace(text, "[ \\t\\r\\f\\v]+", " ").Trim();
        }

        private static async Task<JsonDocument> GetJsonAsync(
            string url, AuthenticationHeaderValue auth, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return await SendAsync(req, ct);
        }

        private static async Task<JsonDocument> PostJsonAsync(
            string url, string body, AuthenticationHeaderValue auth, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = auth;
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return await SendAsync(req, ct);
        }

        private static string ParseTfsError(int statusCode, string content)
        {
            if (statusCode == 400)
            {
                try
                {
                    using var doc = JsonDocument.Parse(content);
                    var root = doc.RootElement;

                    // Tenta extrair erros de validação de campo obrigatório
                    if (root.TryGetProperty("customProperties", out var cp) &&
                        cp.TryGetProperty("RuleValidationErrors", out var errs) &&
                        errs.ValueKind == JsonValueKind.Array)
                    {
                        var missingFields = new List<string>();
                        foreach (var err in errs.EnumerateArray())
                        {
                            if (err.TryGetProperty("fieldReferenceName", out var fieldRef) &&
                                err.TryGetProperty("fieldStatusFlags", out var flags))
                            {
                                var flagStr = flags.GetString() ?? "";
                                if (flagStr.Contains("required") || flagStr.Contains("invalidEmpty"))
                                    missingFields.Add(fieldRef.GetString() ?? "");
                            }
                        }

                        if (missingFields.Count > 0)
                        {
                            var fields = string.Join(", ", missingFields.Where(f => !string.IsNullOrEmpty(f)));
                            return $"O DevOps rejeitou a criação porque o(s) campo(s) obrigatório(s) não foram preenchidos: {fields}.\n\n" +
                                   $"Para corrigir: vá em Arquivo → Configurar Integração Azure DevOps → expanda \"⚙ Campos avançados\" → seção \"Campos obrigatórios na criação\", " +
                                   $"e adicione uma entrada para cada campo com o valor padrão que o DevOps exige.\n\n" +
                                   $"Exemplo: campo \"{missingFields[0]}\" com o valor que o processo do seu DevOps aceita (ex.: \"Atividade\", \"Development\", etc.).";
                        }
                    }
                }
                catch { /* JSON inválido: cai no fallback abaixo */ }
            }

            return $"Erro do TFS ({statusCode}): {Truncate(content, 500)}";
        }

        private static async Task<JsonDocument> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            using var resp = await Http.SendAsync(req, ct);
            var content = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                // Uma resposta HTML de login indica PAT invalido/expirado.
                if (content.TrimStart().StartsWith("<", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Falha de autenticação ({(int)resp.StatusCode}). Verifique o PAT e a URL da organização.");

                throw new InvalidOperationException(ParseTfsError((int)resp.StatusCode, content));
            }

            if (content.TrimStart().StartsWith("<", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "O TFS respondeu com uma página HTML (provável sessão/login). Verifique o PAT e a URL.");

            return JsonDocument.Parse(content);
        }

        // ── Helpers de campo ─────────────────────────────────────────────────

        private sealed class WorkItem
        {
            public int Id;
            public string Title = string.Empty;
            public string WorkItemType = string.Empty;
            public string State = string.Empty;
            public string Assignee = string.Empty;
            public string AssigneeName = string.Empty;
            public string AssigneeEmail = string.Empty;
            public string IterationPath = string.Empty;
            public string Description = string.Empty;
            public string Tags = string.Empty;
            public double? StackRank;
            public JsonElement Fields;
            public JsonElement? Relations;
        }

        /// <summary>Nome da tag de bloqueio configurada em "Configurar DevOps" (padrão "BLOCK").
        /// Fica estático porque o cronograma consulta o bloqueio em pontos sem acesso às opções
        /// (ViewModels); é preenchido quando a configuração é carregada.</summary>
        public static string BlockTagName { get; set; } = "BLOCK";

        private static bool HasBlockTag(string? tags) => HasTag(tags, BlockTagName);

        private static bool HasTag(string? tags, string tag) =>
            !string.IsNullOrWhiteSpace(tags) &&
            tags.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));

        private static string[] GetFixedStartTagAliases(string? configuredTag)
        {
            var primary = string.IsNullOrWhiteSpace(configuredTag)
                ? "DT-INI-NEG"
                : configuredTag.Trim();

            return new[] { primary, "DT-INI-NEG", "DT_INI_NEG" }
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        // Extrai o texto do bloco "Justificativa: <texto>." da descrição do DevOps.
        internal static string? ParseJustificativa(string? description)
        {
            if (string.IsNullOrWhiteSpace(description))
                return null;
            const string marker = "Justificativa:";
            var idx = description.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return null;
            var start = idx + marker.Length;
            var end = description.IndexOf('.', start);
            var text = end >= 0 ? description[start..end] : description[start..];
            return text.Trim() is { Length: > 0 } t ? t : null;
        }

        // Substitui/insere o bloco "Justificativa: <texto>." na descrição.
        internal static string MergeJustificativa(string? description, string? justificativa)
        {
            var baseDesc = description ?? string.Empty;
            // Remove bloco existente
            const string marker = "Justificativa:";
            var idx = baseDesc.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var end = baseDesc.IndexOf('.', idx + marker.Length);
                baseDesc = end >= 0
                    ? (baseDesc[..idx] + baseDesc[(end + 1)..]).Trim()
                    : baseDesc[..idx].Trim();
            }
            if (!string.IsNullOrWhiteSpace(justificativa))
            {
                var sep = string.IsNullOrWhiteSpace(baseDesc) ? string.Empty : "\n";
                baseDesc = baseDesc + sep + $"Justificativa: {justificativa.Trim()}.";
            }
            return baseDesc;
        }

        private static bool IsType(WorkItem item, string type) =>
            string.Equals(item.WorkItemType, type, StringComparison.OrdinalIgnoreCase);

        private static bool IsCompletedState(string? state) =>
            state != null && (
                string.Equals(state, "Closed",    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Resolved",  StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Done",      StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Completed", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Os estados de aberto/encerrado, expostos para teste: eles são a tradução do
        /// vocabulário dos TRÊS processos do DevOps (Agile, Scrum e CMMI) para a única pergunta
        /// que o NXProject faz — "ainda tem trabalho aqui?".
        /// </summary>
        public static bool IsOpenStatePublic(string? state) => IsOpenState(state);
        public static bool IsCompletedStatePublic(string? state) => IsCompletedState(state);

        // Os estados de ABERTO cobrem os tres processos do DevOps, e nao so o Agile: "Approved"
        // e do Scrum, "Proposed" do CMMI. Sem eles, uma Task nesses estados nao contaria como
        // aberta — e a Story encerrada com trabalho pendente passaria batida.
        private static bool IsOpenState(string? state) =>
            state != null && (
                string.Equals(state, "Active",      StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "New",         StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "In Progress", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "To Do",       StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Approved",    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Proposed",    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Committed",   StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Resolve o reference name de um campo. Tenta, em ordem: o nome configurado
        /// (por display name exato; ou direto, se ja for um reference name como
        /// "Custom.xxx"); depois os candidatos de fallback por display name.
        /// </summary>
        private static string? ResolveField(
            Dictionary<string, string> fieldMap, string? configuredName, string[] fallbackCandidates)
        {
            if (!string.IsNullOrWhiteSpace(configuredName))
            {
                var name = configuredName.Trim();
                if (fieldMap.TryGetValue(Normalize(name), out var byDisplay))
                    return byDisplay;
                // Pode ja ser um reference name (ex.: Custom.Data_Inicio, System.X).
                if (name.Contains('.') && fieldMap.Values.Contains(name, StringComparer.OrdinalIgnoreCase))
                    return name;
            }

            foreach (var c in fallbackCandidates)
                if (fieldMap.TryGetValue(Normalize(c), out var refName))
                    return refName;

            return null;
        }

        // ── Campo de aprovação da Task ───────────────────────────────────────────
        /// <summary>Valor gravado quando a sincronização oficializa a aprovação de uma Task.</summary>
        private const string ApprovedTrueValue  = "Sim";
        private const string ApprovedFalseValue = "Não";

        /// <summary>Lê o campo de aprovação como texto (bool, número ou string no DevOps).</summary>
        private static string? ReadFieldText(WorkItem item, string? refName)
        {
            if (refName == null || item.Fields.ValueKind != JsonValueKind.Object) return null;
            if (!item.Fields.TryGetProperty(refName, out var el)) return null;

            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.True   => "true",
                JsonValueKind.False  => "false",
                JsonValueKind.Number => el.GetDouble().ToString(CultureInfo.InvariantCulture),
                _ => null
            };
        }

        /// <summary>Interpreta o valor do campo de aprovação: aprovado ou não.</summary>
        public static bool IsApprovedValue(string? value)
        {
            var v = value?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(v)) return false;
            return v is "sim" or "yes" or "true" or "1" or "aprovado" or "aprovada" or "approved";
        }

        /// <summary>
        /// Valor a gravar respeitando o tipo do campo no processo: boolean recebe true,
        /// os demais recebem o texto padrão.
        /// </summary>
        private static object ApprovedWriteValue(string orgBase, WorkItem item, string refName, bool approved = true)
        {
            // Campo booleano (caso do "Approved" tipo Boolean) recebe true/false; texto, Sim/Não.
            if (IsBooleanField(orgBase, refName)) return approved;

            if (item.Fields.ValueKind == JsonValueKind.Object &&
                item.Fields.TryGetProperty(refName, out var el) &&
                el.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return approved;

            return approved ? ApprovedTrueValue : ApprovedFalseValue;
        }

        private static double? ReadDouble(WorkItem item, string? refName)
        {
            if (refName == null) return null;
            if (item.Fields.ValueKind != JsonValueKind.Object) return null;
            if (!item.Fields.TryGetProperty(refName, out var el)) return null;

            switch (el.ValueKind)
            {
                case JsonValueKind.Number:
                    return el.GetDouble();
                case JsonValueKind.String:
                    return double.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v)
                        || double.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.GetCultureInfo("pt-BR"), out v)
                        ? v
                        : null;
                default:
                    return null;
            }
        }

        // Lê Tipo_Centro_Custo do TFS. Se campo ausente/nulo, retorna null (= DEFINIDO_NO_PROJETO).
        private static string? ReadTipoCentroCusto(WorkItem item, string? refName)
        {
            var raw = ReadString(item, refName)?.Trim().ToUpperInvariant();
            if (raw == "CAPEX" || raw == "OPEX") return raw;
            return null;
        }

        private static string? ReadString(WorkItem item, string? refName)
        {
            if (refName == null) return null;
            if (item.Fields.ValueKind != JsonValueKind.Object) return null;
            if (!item.Fields.TryGetProperty(refName, out var el)) return null;
            return el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
        }

        private static string? ReadSyncUserName(WorkItem item, string? refName)
        {
            if (refName == null) return null;
            if (item.Fields.ValueKind != JsonValueKind.Object) return null;
            if (!item.Fields.TryGetProperty(refName, out var el)) return null;

            if (el.ValueKind == JsonValueKind.String)
                return el.GetString();
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("displayName", out var displayName) &&
                    displayName.ValueKind == JsonValueKind.String)
                    return displayName.GetString();
                if (el.TryGetProperty("uniqueName", out var uniqueName) &&
                    uniqueName.ValueKind == JsonValueKind.String)
                    return uniqueName.GetString();
            }

            return el.ToString();
        }

        private static bool IsCurrentSyncUser(string? userName)
        {
            if (string.IsNullOrWhiteSpace(userName))
                return false;

            var current = Environment.UserName.Trim();
            var normalized = userName.Trim();
            if (string.Equals(normalized, current, StringComparison.OrdinalIgnoreCase))
                return true;

            return normalized.Contains($"\"displayName\":\"{current}\"", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Contains($"\"uniqueName\":\"{current}\"", StringComparison.OrdinalIgnoreCase);
        }

        private static DateTime? ReadDate(WorkItem item, string? refName)
        {
            if (refName == null) return null;
            if (item.Fields.ValueKind != JsonValueKind.Object) return null;
            if (!item.Fields.TryGetProperty(refName, out var el)) return null;
            if (el.ValueKind != JsonValueKind.String) return null;

            var s = el.GetString();
            if (string.IsNullOrWhiteSpace(s)) return null;
            // O TFS devolve ISO 8601 em UTC (ex.: 2026-05-04T03:00:00Z = 04/05 00:00 BRT).
            // Convertemos para UTC e usamos a data, de forma independente do fuso da maquina.
            return DateTime.TryParse(s, CultureInfo.InvariantCulture,
                       DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                ? dt.Date
                : (DateTime.TryParse(s, out var dt2) ? dt2.Date : null);
        }

        private static DateTime? ReadDate(JsonElement fields, string? refName)
        {
            if (refName == null || fields.ValueKind != JsonValueKind.Object) return null;
            if (!fields.TryGetProperty(refName, out var el) || el.ValueKind != JsonValueKind.String) return null;

            var s = el.GetString();
            if (string.IsNullOrWhiteSpace(s)) return null;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture,
                       DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                ? dt.Date
                : (DateTime.TryParse(s, out var dt2) ? dt2.Date : null);
        }

        private static string? GetString(JsonElement fields, string refName) =>
            fields.TryGetProperty(refName, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;

        private static double? GetDoubleField(JsonElement fields, string refName)
        {
            if (!fields.TryGetProperty(refName, out var el)) return null;
            return el.ValueKind switch
            {
                JsonValueKind.Number => el.GetDouble(),
                JsonValueKind.String => double.TryParse(el.GetString(),
                    NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : null,
                _ => null
            };
        }

        private const string StackRankField = "Microsoft.VSTS.Common.StackRank";
        private const string BacklogPriorityField = "Microsoft.VSTS.Common.BacklogPriority";

        private static double? GetBacklogRank(JsonElement fields) =>
            GetDoubleField(fields, StackRankField)
            ?? GetDoubleField(fields, BacklogPriorityField);

        /// <summary>
        /// Campos de ordem do backlog a gravar: Agile/CMMI ordenam por StackRank; Scrum, por
        /// BacklogPriority. Grava nos campos que o work item REALMENTE tem (gravar campo
        /// inexistente no processo faz o PATCH falhar); sem nenhum dos dois — ou na criação,
        /// quando ainda não há campos —, usa StackRank.
        /// </summary>
        public static IReadOnlyList<string> BacklogRankFieldsToWrite(JsonElement? fields, string? process = null)
        {
            // Fallback quando o work item não traz NENHUM dos dois campos (item sem rank ainda):
            // Scrum ordena por BacklogPriority; Agile/CMMI/Basic, por StackRank.
            var fallback = IsScrumProcess(process)
                ? new[] { BacklogPriorityField }
                : new[] { StackRankField };

            if (fields is not { } f || f.ValueKind != JsonValueKind.Object)
                return fallback;

            var campos = new List<string>(2);
            if (f.TryGetProperty(StackRankField, out _)) campos.Add(StackRankField);
            if (f.TryGetProperty(BacklogPriorityField, out _)) campos.Add(BacklogPriorityField);
            return campos.Count > 0 ? campos : fallback;
        }

        /// <summary>Processo Scrum? (ordena o backlog por BacklogPriority, não StackRank.)</summary>
        public static bool IsScrumProcess(string? process)
            => !string.IsNullOrWhiteSpace(process)
               && process.Trim().IndexOf("scrum", StringComparison.OrdinalIgnoreCase) >= 0;

        private static string GetIdentityName(JsonElement fields, string refName)
        {
            var displayName = GetIdentityDisplayName(fields, refName);
            return string.IsNullOrWhiteSpace(displayName)
                ? GetIdentityUniqueName(fields, refName)
                : displayName;
        }

        private static string GetIdentityDisplayName(JsonElement fields, string refName)
        {
            if (!fields.TryGetProperty(refName, out var el) || el.ValueKind != JsonValueKind.Object)
                return string.Empty;
            if (el.TryGetProperty("displayName", out var d) && d.ValueKind == JsonValueKind.String)
                return d.GetString() ?? string.Empty;
            return string.Empty;
        }

        private static string GetIdentityUniqueName(JsonElement fields, string refName)
        {
            if (!fields.TryGetProperty(refName, out var el) || el.ValueKind != JsonValueKind.Object)
                return string.Empty;
            if (el.TryGetProperty("uniqueName", out var u) && u.ValueKind == JsonValueKind.String)
                return u.GetString() ?? string.Empty;
            return string.Empty;
        }

        private static double StateToPercent(string state) =>
            PercentCompleteFromState(state);

        /// <summary>Avanca <paramref name="days"/> dias uteis (seg-sex) a partir de <paramref name="start"/>.</summary>
        private static DateTime AddWorkingDays(DateTime start, int days)
            => ProjectCalendarService.AddWorkingDays(start, days);

        // Normaliza apenas com trim + minusculas, preservando espacos e underscores
        // para nao colapsar campos distintos (ex.: "Data_Inicio" vs "Data Inicio").
        private static string Normalize(string value) =>
            value.Trim().ToLowerInvariant();

        private static string Truncate(string s, int max) =>
            s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
