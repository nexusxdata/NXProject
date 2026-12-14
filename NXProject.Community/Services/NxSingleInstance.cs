// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using NXProject.Services;

namespace NXProject.Community.Services
{
    /// <summary>
    /// NXProject já aberto (inclusive escondido na bandeja): abrir de novo pergunta se é para
    /// mostrar o que está aberto ou abrir outro, para trabalhar em outro projeto. Sem isto, o
    /// clique no atalho com o NXProject na bandeja abria um segundo sem aviso.
    ///
    /// A conversa entre os dois é um evento nomeado da sessão do Windows: o primeiro cria e fica
    /// ouvindo; o segundo, se a pessoa pedir "mostrar", só dispara o evento e sai.
    /// </summary>
    internal static class NxSingleInstance
    {
        private static readonly string EventName =
            @"Local\NXProject.Community.ShowApp." + Environment.UserName;

        private static EventWaitHandle? _primary;

        /// <summary>Este processo é uma segunda cópia aberta de propósito ("abrir outro").</summary>
        public static bool IsSecondary { get; private set; }

        public enum Choice { Primary, OpenAnother, ShowExisting }

        /// <summary>
        /// Decide na abertura. Primary = primeiro aberto (passa a ouvir); OpenAnother = segunda
        /// cópia consentida; ShowExisting = este processo só traz o aberto para a frente e sai.
        /// </summary>
        public static Choice Check(Action bringToFront)
        {
            EventWaitHandle ev;
            bool createdNew;
            try { ev = new EventWaitHandle(false, EventResetMode.AutoReset, EventName, out createdNew); }
            catch { return Choice.Primary; } // sem como conversar: abre como sempre abriu

            if (createdNew)
            {
                _primary = ev; // segura o nome enquanto este processo viver
                var t = new Thread(() =>
                {
                    while (true)
                    {
                        try { ev.WaitOne(); } catch { return; }
                        Application.Current?.Dispatcher.BeginInvoke(bringToFront);
                    }
                }) { IsBackground = true, Name = "NXProject.ShowApp" };
                t.Start();
                return Choice.Primary;
            }

            var choice = Ask();
            if (choice == Choice.ShowExisting)
            {
                // Quem foi clicado tem o direito de trazer janela para a frente; repassa ao outro.
                AllowSetForegroundWindow(-1);
                try { ev.Set(); } catch { }
            }
            // A segunda cópia não fica com o nome: se a primeira fechar, a próxima abertura
            // vira a principal em vez de chamar quem não ouve.
            ev.Dispose();
            if (choice == Choice.OpenAnother) IsSecondary = true;
            return choice;
        }

        private static Choice Ask()
        {
            // Fechar pelo X = mostrar o aberto: são só duas saídas (mostrar ou abrir outro).
            var result = Choice.ShowExisting;
            var w = new Window
            {
                Title = "NXProject",
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Topmost = true,
                ShowInTaskbar = true
            };
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock
            {
                Text = AppStrings.Get("Inst_Message"), TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420, Margin = new Thickness(0, 0, 0, 14)
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button B(string key, Choice c, bool isDefault = false)
            {
                var b = new Button
                {
                    Content = AppStrings.Get(key), Padding = new Thickness(12, 4, 12, 4),
                    Margin = new Thickness(6, 0, 0, 0), IsDefault = isDefault
                };
                b.Click += (_, _) => { result = c; w.Close(); };
                buttons.Children.Add(b);
                return b;
            }
            B("Inst_Show", Choice.ShowExisting, isDefault: true);
            B("Inst_OpenAnother", Choice.OpenAnother);
            panel.Children.Add(buttons);
            w.Content = panel;
            w.ShowDialog();
            return result;
        }

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
