// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NXProject.Models;

namespace NXProject.Services
{
    /// <summary>
    /// De quais raízes a tela BackLogs lê, num destino só (o do TaskBoard).
    ///
    /// Regra que não muda: o backlog é dos projetos que o NX conhece — os do Portfólio daquele
    /// destino, os da lista de projetos e o cronograma aberto —, nunca o servidor inteiro. Um DevOps de empresa tem
    /// milhares de itens de outros times, e trazê-los é lento e não ajuda a achar nada.
    /// </summary>
    public static class NxBacklogScope
    {
        public static async Task<List<int>> ResolveRootsAsync(
            TfsConnectionOptions options, INxBoardSource source, Project? openProject, int openRootId)
        {
            var kind = NxProjectBackend.Normalize(source.Kind);
            var roots = new List<int>();
            void Soma(IEnumerable<int> ids)
            {
                foreach (var i in ids)
                    if (i > 0 && !roots.Contains(i)) roots.Add(i);
            }

            // 1) Cronograma aberto, quando é deste destino: é o que a pessoa está olhando.
            if (openProject != null && NxProjectBackend.Of(openProject, options) == kind)
                Soma(new[] { openRootId > 0 ? openRootId : openProject.DevOpsRootWorkItemId });

            // 2) Projetos do Portfólio deste destino. A raiz cadastrada na lista de projetos é a
            //    certa; sem ela, o título do projeto é procurado no servidor.
            var lista = string.IsNullOrWhiteSpace(options.DevOpsProjectListPath)
                ? new List<DevOpsProject>() : DevOpsProjectListService.Load(options.DevOpsProjectListPath);
            var semRaiz = new List<string>();
            foreach (var cfg in options.PortfolioProjectConfigs ?? new())
            {
                if (string.IsNullOrWhiteSpace(cfg.ProjectName)) continue;
                if (NxProjectBackend.Normalize(cfg.BackendKind) != kind) continue;
                var dp = lista.FirstOrDefault(d => string.Equals(d.Name, cfg.ProjectName, StringComparison.OrdinalIgnoreCase));
                if (dp?.RootWorkItemId > 0) Soma(new[] { dp.RootWorkItemId });
                else semRaiz.Add(cfg.ProjectName);
            }
            if (semRaiz.Count > 0)
            {
                try { Soma(await source.ResolveRootsAsync(semRaiz)); }
                catch { /* sem a busca por título, ficam as raízes já conhecidas */ }
            }

            // 3) Lista de projetos: é dela que sai o botão Projeto do TaskBoard. Numa máquina nova
            //    ela já vem completa, com o Portfólio local ainda vazio, e as duas telas divergiam.
            //    A lista não diz o destino: quem não tem cadastro que diga outro é do DevOps.
            if (kind == NxBackendKind.AzureDevOps)
            {
                var cadastrados = new HashSet<string>(
                    (options.PortfolioProjectConfigs ?? new()).Select(c => c.ProjectName ?? ""),
                    StringComparer.OrdinalIgnoreCase);
                Soma(lista.Where(d => !cadastrados.Contains(d.Name ?? "")).Select(d => d.RootWorkItemId));
            }

            // 4) Nada cadastrado: o ID raiz da conexão do DevOps (só vale lá).
            if (roots.Count == 0 && kind == NxBackendKind.AzureDevOps) Soma(new[] { options.RootWorkItemId });
            return roots;
        }
    }
}
