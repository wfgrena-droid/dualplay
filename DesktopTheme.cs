using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace DualPlay;

internal static class DesktopTheme
{
    private const int ImmersiveDarkMode = 20;
    private const int CaptionColor = 35;
    private const int CaptionTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    internal static void ApplyFrame(nint handle)
    {
        int dark = 1;
        int background = 0x191210;
        int foreground = 0xF6F2F1;
        DwmSetWindowAttribute(handle, ImmersiveDarkMode, ref dark, sizeof(int));
        DwmSetWindowAttribute(handle, CaptionColor, ref background, sizeof(int));
        DwmSetWindowAttribute(handle, CaptionTextColor, ref foreground, sizeof(int));
    }

    internal static Window Dialog(string title, Window? owner)
    {
        var dialog = new Window
        {
            Title = title, Style = (Style)Application.Current.FindResource(typeof(Window)),
            SizeToContent = SizeToContent.Height, Width = 470,
            MaxHeight = SystemParameters.WorkArea.Height, ShowInTaskbar = owner is null,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        if (owner?.IsLoaded == true && owner.IsVisible) dialog.Owner = owner;
        dialog.SourceInitialized += (_, _) => ApplyFrame(new WindowInteropHelper(dialog).Handle);
        return dialog;
    }

    internal static void ShowMessage(string text)
    {
        var dialog = Dialog("DualPlay", Application.Current.MainWindow);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
        var close = new Button { Content = Locale.Text("Close", "Закрыть"), IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        panel.Children.Add(close);
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    internal static Forms.ContextMenuStrip CreateTrayMenu() => new()
    {
        Renderer = new Forms.ToolStripProfessionalRenderer(new TrayColors()) { RoundedEdges = false },
        BackColor = Drawing.Color.FromArgb(28, 32, 43),
        ForeColor = Drawing.Color.FromArgb(241, 242, 246)
    };

    private sealed class TrayColors : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Panel = Drawing.Color.FromArgb(28, 32, 43);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(45, 50, 64);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(48, 54, 72);
        private static readonly Drawing.Color Accent = Drawing.Color.FromArgb(169, 154, 251);

        public override Drawing.Color ToolStripDropDownBackground => Panel;
        public override Drawing.Color ImageMarginGradientBegin => Panel;
        public override Drawing.Color ImageMarginGradientMiddle => Panel;
        public override Drawing.Color ImageMarginGradientEnd => Panel;
        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Border;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemBorder => Accent;
    }
}