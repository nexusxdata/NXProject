// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace NXProject.Services
{
    /// <summary>
    /// Grava a descrição de um work item no Azure DevOps — o passo a passo inteiro, num lugar só.
    ///
    /// Morava dentro do Salvar do TaskBoard. Saiu daqui quando o Postite passou a editar a
    /// descrição sem abrir o board: duas cópias deste roteiro fatalmente divergiriam, e o detalhe
    /// que some primeiro é justamente o que não aparece — a imagem colada que o DevOps descarta.
    /// </summary>
    public static class DevOpsDescriptionWriter
    {
        /// <summary>Resultado: gravou? os avisos (gravou com ressalva ou falhou) e os anexos apagados.</summary>
        public sealed record Result(bool Ok, IReadOnlyList<string> Problems, IReadOnlyList<string> RemovedAttachmentUrls);

        public static async Task<Result> SaveAsync(TfsConnectionOptions options, int id, string html)
        {
            var problems = new List<string>();
            var removed = new List<string>();

            // Descrição que estava lá antes: serve para achar imagem que o usuário TIROU do texto e
            // cujo anexo ficaria órfão no item.
            var oldHtml = "";
            try { oldHtml = await TfsImportService.LoadWorkItemDescriptionHtmlAsync(options, id); }
            catch { /* sem a anterior, só não dá para limpar órfão */ }

            // Imagem colada vai embutida como "data:" e o DevOps DESCARTA esse src ao gravar.
            // Sobe cada uma como anexo e deixa a tag apontando para a URL, igual à tela dele.
            try
            {
                html = await TfsAttachmentService.InlineImagesToAttachmentsAsync(
                    options, id, html, TfsAttachmentService.InlineImageDescriptionPrefix);
            }
            catch (Exception ex) { problems.Add($"#{id} (imagem da descricao): {ex.Message}"); }

            var (success, msg) = await TfsImportService.SetWorkItemDescriptionAsync(options, id, html);
            if (!success)
            {
                problems.Add($"#{id} (descr): {msg}");
                return new Result(false, problems, removed);
            }

            // Gravou. Confere o que chegou do outro lado: se o DevOps comeu a imagem, quem gravou
            // fica sabendo agora em vez de descobrir depois.
            if (await VerifyAsync(options, id, html) is { } warn) problems.Add(warn);

            // Imagem tirada da descrição: apaga o anexo que ficou sem uso (e só ele).
            try
            {
                var used = (await TfsImportService.GetWorkItemCommentsAsync(options, id)).Select(c => c.Html);
                var gone = await TfsAttachmentService.CleanupUnusedDescriptionImagesAsync(options, id, oldHtml, html, used);
                removed.AddRange(gone.Select(g => g.Url));
            }
            catch { /* limpeza de órfão é conveniência: nunca derruba a gravação */ }

            return new Result(true, problems, removed);
        }

        /// <summary>Texto (espaços normalizados) e quantidade de imagens: o que importa comparar.</summary>
        public static (string Text, int Images) HtmlSignal(string? html)
        {
            var text = TfsImportService.ToPlainTextPublic(html ?? "");
            var imgs = Regex.Matches(html ?? "", "<img", RegexOptions.IgnoreCase).Count;
            return (Regex.Replace(text, @"\s+", " ").Trim(), imgs);
        }

        /// <summary>
        /// Lê a descrição de volta depois de gravar. O DevOps higieniza o HTML e pode DESCARTAR a
        /// imagem colada (data:) devolvendo sucesso assim mesmo — sem conferir, sumia calada.
        /// Null quando está tudo lá.
        /// </summary>
        private static async Task<string?> VerifyAsync(TfsConnectionOptions options, int id, string sentHtml)
        {
            try
            {
                var saved = await TfsImportService.LoadWorkItemDescriptionHtmlAsync(options, id);
                var sent = HtmlSignal(sentHtml);
                var got = HtmlSignal(saved);
                if (got.Images < sent.Images)
                    return $"#{id} (descr): o texto foi gravado, mas o DevOps descartou "
                         + $"{sent.Images - got.Images} imagem(ns). Imagem colada na descricao precisa ir como anexo.";
                if (!string.Equals(sent.Text, got.Text, StringComparison.Ordinal))
                    return $"#{id} (descr): o que ficou gravado no DevOps ficou diferente do enviado.";
                return null;
            }
            catch (Exception ex)
            {
                return $"#{id} (descr): gravou, mas nao deu para conferir depois: {ex.Message}";
            }
        }
    }
}
