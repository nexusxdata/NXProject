// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace NXProject.Services
{
    /// <summary>
    /// O que a nota mostra do card: um RETRATO, não o item vivo. A nota é só leitura — mudar
    /// estado, prioridade ou data continua passando pela fila do Salvar TFS do TaskBoard, que é
    /// o único caminho de escrita. Uma nota que gravasse direto seria um segundo caminho brigando
    /// com as pendências do board.
    /// </summary>
    public sealed record PostTaskContent(
        int Id, string IterationPath, string Title, string State, string AssignedTo, int Priority,
        double? EstimateHours, double? CompletedHours, DateTime? FinishDate, string StoryTitle,
        // No fim e com padrão: notas gravadas antes destes campos continuam abrindo.
        string FeatureTitle = "", string EpicTitle = "");

    /// <summary>Uma nota fixada: o retrato do card e onde ela mora na tela.</summary>
    public sealed class PostTask
    {
        /// <summary>Destino de onde o card veio (nome do <see cref="NxBackendKind"/>).</summary>
        public string Backend { get; set; } = nameof(NxBackendKind.AzureDevOps);
        public PostTaskContent Content { get; set; } = new(0, "", "", "", "", 0, null, null, null, "");
        /// <summary>Quando o retrato foi tirado — a nota diz "atualizado em" para não fingir que é ao vivo.</summary>
        public DateTime SnapshotAt { get; set; }
        public double? Left { get; set; }
        public double? Top { get; set; }
        public double Width { get; set; } = 270;
        public double Height { get; set; } = 180;
        public string Color { get; set; } = "Yellow";
        /// <summary>
        /// A pessoa escolheu a cor no 🎨. Sem escolha, a cor segue o estado da Task (New, Active,
        /// Closed) e muda sozinha quando ela anda. Nota antiga sem o campo cai no automático.
        /// </summary>
        public bool ColorChosen { get; set; }
        public bool Topmost { get; set; }

        public string Key => PostTaskStore.KeyOf(Backend, Content.Id);

        public NxBackendKind Kind =>
            Enum.TryParse<NxBackendKind>(Backend, ignoreCase: true, out var k) ? k : NxBackendKind.AzureDevOps;
    }

    /// <summary>
    /// Notas fixadas na área de trabalho, guardadas em LocalAppData e CIFRADAS (DPAPI): o retrato
    /// tem o nome do responsável, e dado de pessoa no NXProject fica local e cifrado (mesma regra
    /// do cadastro de recursos).
    /// </summary>
    public static class PostTaskStore
    {
        public static string DefaultPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            // Nome de antes da troca para PostTask, mantido: renomear o arquivo faria sumir os
            // Postites já fixados de quem atualizar.
            "NXProject.Community", "desk-notes.dat");

        /// <summary>
        /// Preferências dos Postites (sem dado de pessoa, por isso em claro): NXProject na bandeja
        /// e Postites ocultos. Ocultar sobrevive ao reinício — quem escondeu as notas para
        /// apresentar a tela não quer vê-las voltando sozinhas na próxima abertura.
        /// </summary>
        public sealed class Settings
        {
            public bool TrayMode { get; set; }
            public bool Hidden { get; set; }
        }

        public static string DefaultSettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NXProject.Community", "posttask-settings.json");

        public static Settings LoadSettings(string? path = null)
        {
            try
            {
                path ??= DefaultSettingsPath;
                return File.Exists(path)
                    ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new Settings()
                    : new Settings();
            }
            catch { return new Settings(); }
        }

        public static void SaveSettings(Settings settings, string? path = null)
        {
            path ??= DefaultSettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(settings));
        }

        /// <summary>
        /// Um item é uma nota só. O destino entra na chave porque o #12 do DevOps e a issue #12
        /// do GitHub são coisas diferentes.
        /// </summary>
        public static string KeyOf(string backend, int id) => $"{backend}:{id}".ToLowerInvariant();

        public static List<PostTask> Load(string? path = null)
        {
            path ??= DefaultPath;
            try
            {
                if (!File.Exists(path)) return new List<PostTask>();
                // Arquivo que não decifra (outro usuário do Windows, arquivo corrompido) vira
                // "sem notas" — nunca erro na abertura do NXProject por causa de um Postite.
                var json = WindowsDataProtection.Decrypt(File.ReadAllText(path));
                if (string.IsNullOrWhiteSpace(json)) return new List<PostTask>();
                var list = JsonSerializer.Deserialize<List<PostTask>>(json) ?? new List<PostTask>();
                // Repetida por qualquer motivo: fica a última, que é a mais recente.
                return list.Where(n => n.Content.Id != 0)
                           .GroupBy(n => n.Key).Select(g => g.Last()).ToList();
            }
            catch { return new List<PostTask>(); }
        }

        public static void Save(IEnumerable<PostTask> notes, string? path = null)
        {
            path ??= DefaultPath;
            var list = notes.ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (list.Count == 0) { if (File.Exists(path)) File.Delete(path); return; }
            // Escreve ao lado e troca: o app fechando no meio da gravação não pode levar as notas.
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, WindowsDataProtection.Encrypt(JsonSerializer.Serialize(list)));
            File.Move(tmp, path, overwrite: true);
        }

        /// <summary>
        /// Os primeiros nomes de um título, para a linha "Feature → Story" caber numa linha só
        /// da nota. O nome inteiro fica no hint; aqui é só para reconhecer de relance.
        /// </summary>
        public static string ShortTitle(string? title, int maxWords = 3, int maxChars = 26)
        {
            var words = (title ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return "";
            var shortText = string.Join(" ", words.Take(maxWords));
            if (shortText.Length > maxChars) shortText = shortText[..maxChars].TrimEnd();
            return shortText.Length < string.Join(" ", words).Length ? shortText + "…" : shortText;
        }

        /// <summary>
        /// Posição em que a nota pode reabrir. Se o canto dela não cai em nenhuma área visível
        /// (monitor desconectado, resolução trocada), ela volta para o canto superior direito da
        /// primeira área — reabrir fora da tela seria uma nota que existe e ninguém vê.
        /// Sem posição gravada (null), também vai para lá.
        /// </summary>
        public static (double Left, double Top) FitInto(
            double? left, double? top, double width, double height,
            IReadOnlyList<(double Left, double Top, double Width, double Height)> areas)
        {
            if (areas.Count == 0) return (left ?? 0, top ?? 0);
            if (left is double l && top is double t)
            {
                // Basta a barra de título estar à vista para dar para arrastar a nota de volta.
                var gripX = l + Math.Min(40, width / 2);
                var gripY = t + 10;
                foreach (var a in areas)
                    if (gripX >= a.Left && gripX < a.Left + a.Width && gripY >= a.Top && gripY < a.Top + a.Height)
                        return (l, t);
            }
            var p = areas[0];
            return (Math.Max(p.Left, p.Left + p.Width - width - 24), p.Top + 24);
        }
    }
}
