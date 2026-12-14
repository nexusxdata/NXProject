// Copyright (c) Nexus XData Tecnologia Ltda — Todos os direitos reservados.
// NXProject — licenciado sob a NXProject License 2.0 (Open Core / licenciamento dual).
// Licença: LICENSE.txt (oficial, em português) | LICENSE.en.txt (English version).
// Distribuição comercial somente mediante contrato: comercial.nexus.xdata@gmail.com

using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace NXProject.Community.Services
{
    /// <summary>
    /// Ícone na área de notificação (perto do relógio, onde ficam bateria e volume).
    ///
    /// Direto na API do Windows, e não pelo NotifyIcon do WinForms: ligar o WinForms no projeto
    /// só por isto traria de volta a ambiguidade de MessageBox, Button, Application... em
    /// centenas de telas WPF. A API é pequena e estável desde o Windows 2000.
    /// </summary>
    internal sealed class NxTrayIcon : IDisposable
    {
        private const int WM_APP_TRAY = 0x8000 + 41;
        private const int WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205;
        private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
        private const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4;

        private readonly HwndSource _window;
        private readonly IntPtr _icon;
        private readonly bool _ownsIcon;
        private readonly int _taskbarCreated;
        private string _tip;
        private bool _added;

        /// <summary>Clique (ou duplo clique) com o botão esquerdo.</summary>
        public event Action? Click;
        /// <summary>Botão direito: quem usa abre o menu.</summary>
        public event Action? RightClick;

        public NxTrayIcon(string tip)
        {
            _tip = tip;
            // Janela só de mensagens (HWND_MESSAGE): recebe os cliques do ícone, nunca aparece.
            _window = new HwndSource(new HwndSourceParameters("NXProjectTray")
            {
                Width = 0, Height = 0, WindowStyle = 0, ParentWindow = new IntPtr(-3)
            });
            _window.AddHook(WndProc);
            // O Explorer reiniciado apaga os ícones; ele avisa com esta mensagem para recolocar.
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");

            var small = new IntPtr[1];
            if (Environment.ProcessPath is { } exe && ExtractIconEx(exe, 0, null, small, 1) > 0 && small[0] != IntPtr.Zero)
            { _icon = small[0]; _ownsIcon = true; }
            else
                _icon = LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
            Add();
        }

        /// <summary>O Windows aceitou o ícone. Sem isto, esconder o app o deixaria sem caminho de volta.</summary>
        public bool IsShown => _added;

        public void SetTip(string tip)
        {
            _tip = tip;
            if (_added) Notify(NIM_MODIFY);
        }

        private void Add() => _added = Notify(NIM_ADD);

        private bool Notify(int message) { var d = Data(); return Shell_NotifyIcon(message, ref d); }

        private NOTIFYICONDATA Data() => new()
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _window.Handle, uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY, hIcon = _icon,
            szTip = _tip.Length > 127 ? _tip[..127] : _tip
        };

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_APP_TRAY)
            {
                switch ((int)(lParam.ToInt64() & 0xFFFF))
                {
                    case WM_LBUTTONUP:
                    case WM_LBUTTONDBLCLK: Click?.Invoke(); break;
                    case WM_RBUTTONUP: RightClick?.Invoke(); break;
                }
                handled = true;
            }
            else if (msg == _taskbarCreated && _taskbarCreated != 0)
                Add();
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_added) Notify(NIM_DELETE);
            _added = false;
            _window.RemoveHook(WndProc);
            _window.Dispose();
            if (_ownsIcon) DestroyIcon(_icon);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public int uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[] small, int count);

        [DllImport("user32.dll")]
        private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);

        [DllImport("user32.dll")]
        internal static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
