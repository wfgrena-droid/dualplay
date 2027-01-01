using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DualPlay;

internal static class VisualTest
{
    internal static async Task Run(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var report = new Dictionary<string, object>();
        MainWindow? window = null;
        int exitCode = 0;
        try
        {
            window = new MainWindow(new Settings { CloseToTray = false, AutoDisplay = false }, visualTest: true)
            {
                Width = 1000, Height = 760, ShowActivated = false
            };
            window.Show();
            await Layout(window);
            var tabs = Find<TabControl>(window, "Tabs");
            var shell = Find<Grid>(window, "Shell");
            var scroll = Find<ScrollViewer>(window, "HomeScroll");
            var pages = new List<string>();
            report["pages"] = pages;
            var dropdowns = new List<object>();
            report["dropdowns"] = dropdowns;

            foreach (var (index, name, menuNames) in new (int, string, string[])[]
            {
                (0, "01-home", ["Sources", "FpsPicker"]),
                (1, "02-audio", ["UserAudio", "ViewerAudio", "AudioMode", "AudioSessions"]),
                (2, "03-control", []),
                (3, "04-settings", ["MonitorPicker", "TvPicker", "BackgroundPicker"])
            })
            {
                tabs.SelectedIndex = index;
                await Layout(window);
                Save(shell, folder, name, 1, padding: 18);
                pages.Add(name);

                foreach (string menuName in menuNames)
                {
                    var combo = Find<ComboBox>(window, menuName);
                    combo.BringIntoView();
                    combo.ApplyTemplate();
                    combo.IsDropDownOpen = true;
                    await Layout(window);
                    var popup = combo.Template.FindName("PART_Popup", combo) as Popup;
                    if (popup is not { IsOpen: true, Child: Border menu } || menu.ActualWidth <= 0 ||
                        menu.ActualHeight <= 0 || !Near(menu.Background, "#1C202B"))
                        throw new InvalidOperationException($"Dropdown {menuName} did not open with the dark background.");
                    var items = Enumerable.Range(0, combo.Items.Count).Select(i => combo.ItemContainerGenerator.ContainerFromIndex(i))
                        .OfType<ComboBoxItem>().ToArray();
                    if (combo.Items.Count > 0 && items.Length == 0)
                        throw new InvalidOperationException($"Dropdown {menuName} has no rendered items.");
                    foreach (var item in items)
                    {
                        if (!Near(item.Foreground, item.IsEnabled ? "#F1F2F6" : "#969BAB"))
                            throw new InvalidOperationException($"Dropdown {menuName} uses unexpected text colors.");
                    }
                    Save(menu, folder, $"dropdown-{menuName}", 1);
                    dropdowns.Add(new { menuName, count = combo.Items.Count, renderedItems = items.Length });
                    combo.IsDropDownOpen = false;
                    await Layout(window);
                }
            }

            var dialog = window.CreateHotkeyDialog();
            dialog.ShowActivated = false;
            dialog.Show();
            await Layout(dialog);
            Save((FrameworkElement)dialog.Content, folder, "05-hotkey-dialog", 1, padding: 12);
            dialog.Close();

            tabs.SelectedIndex = 0;
            var scales = new List<object>();
            report["layout"] = scales;
            foreach (int percent in new[] {100, 125, 150, 200})
            {
                double scale = percent / 100.0;
                // Simulate the available DIP viewport of the 1440p monitor, allowing
                // physical room for the taskbar, and rasterize it at the tested DPI.
                window.Width = Math.Min(1000, Math.Floor(2560 / scale));
                window.Height = Math.Min(760, Math.Floor(1380 / scale));
                await Layout(window);
                double extra = scroll.ScrollableHeight;
                scales.Add(new { percent, window.ActualWidth, window.ActualHeight, extra });
                if (extra > 1)
                    throw new InvalidOperationException($"Home has {extra:F1} DIP of vertical overflow at {percent}%.");
                Save(shell, folder, $"layout-{percent}", scale, padding: 18);
            }
            window.Width = 600;
            window.Height = 520;
            await Layout(window);
            scroll.ScrollToEnd();
            await Layout(window);
            if (scroll.ScrollableHeight <= 0 || scroll.VerticalOffset <= 0)
                throw new InvalidOperationException("The compact home window cannot reach its bottom cards.");
            Save(shell, folder, "layout-compact", 1, padding: 12);

            await VerifyThemeGallery(window, folder);
            report["liveWindowDpi"] = VisualTreeHelper.GetDpi(window).PixelsPerInchX;
        }
        catch (Exception error)
        {
            report["failure"] = error.ToString();
            exitCode = 1;
        }
        finally
        {
            window?.Close();
            File.WriteAllText(Path.Combine(folder, "visual-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(exitCode);
        }
    }

    private static async Task VerifyThemeGallery(Window owner, string folder)
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        var controls = new FrameworkElement[]
        {
            new Button { Content = Locale.Text("Standard button", "Обычная кнопка") },
            new Button { Content = Locale.Text("Unavailable button", "Недоступная кнопка"), IsEnabled = false },
            new TextBox { Text = Locale.Text("Field with selected text", "Поле с выделенным текстом"), IsInactiveSelectionHighlightEnabled = true },
            new CheckBox { Content = Locale.Text("Checked box", "Установленный флажок"), IsChecked = true },
            new CheckBox { Content = Locale.Text("Unavailable checkbox", "Недоступный флажок"), IsEnabled = false },
            new RadioButton { Content = Locale.Text("Selected option", "Выбранный вариант"), IsChecked = true },
            new Slider { Minimum = 0, Maximum = 3, Value = 2 },
            new ListBox { ItemsSource = new[] { Locale.Text("Selected row", "Выбранная строка"), Locale.Text("Another row", "Другая строка") }, SelectedIndex = 0, MinHeight = 61 },
            new ListView { ItemsSource = new[] { Locale.Text("List row", "Строка списка"), Locale.Text("Another item", "Другой элемент") }, SelectedIndex = 1, MinHeight = 61 },
            new GroupBox { Header = Locale.Text("Group", "Группа"), Content = new TextBlock { Text = Locale.Text("Secondary text", "Второстепенный текст"), Style = (Style)owner.FindResource("Secondary") } }
        };
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(control);
        }
        var gallery = DesktopTheme.Dialog(Locale.Text("DualPlay · Theme test", "DualPlay · проверка темы"), owner);
        gallery.ShowActivated = false;
        gallery.Content = panel;
        gallery.Show();
        await Layout(gallery);
        var textbox = (TextBox)controls[2];
        textbox.Select(8, 10);
        Save(panel, folder, "theme-controls", 1);
        var menu = new ContextMenu { PlacementTarget = controls[0], Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = Locale.Text("Available action", "Доступное действие") });
        menu.Items.Add(new MenuItem { Header = Locale.Text("Unavailable action", "Недоступное действие"), IsEnabled = false });
        menu.IsOpen = true;
        await Layout(gallery);
        Save(menu, folder, "theme-context-menu", 1);
        menu.IsOpen = false;
        var tip = new ToolTip { Content = Locale.Text("Button tooltip", "Подсказка к кнопке"), PlacementTarget = controls[0], IsOpen = true };
        await Layout(gallery);
        Save(tip, folder, "theme-tooltip", 1);
        tip.IsOpen = false;
        gallery.Close();
    }

    private static T Find<T>(MainWindow window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidOperationException($"No {name} control.");

    private static bool Near(Brush brush, string color) => brush is SolidColorBrush solid &&
        solid.Color == (Color)ColorConverter.ConvertFromString(color);

    private static async Task Layout(FrameworkElement element)
    {
        await element.Dispatcher.InvokeAsync(element.UpdateLayout, DispatcherPriority.ApplicationIdle);
        await Task.Delay(80);
        await element.Dispatcher.InvokeAsync(element.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void Save(FrameworkElement element, string folder, string name, double scale, int padding = 0)
    {
        double width = element.ActualWidth + 2 * padding;
        double height = element.ActualHeight + 2 * padding;
        if (width <= 0 || height <= 0) throw new InvalidOperationException($"{name} has no drawable area.");
        double nativeScale = VisualTreeHelper.GetDpi(element).DpiScaleX;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle((Brush)Application.Current.FindResource("Background"), null, new Rect(0, 0, width, height));
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.Fill }, null,
                new Rect(padding, padding, element.ActualWidth, element.ActualHeight));
        }
        var native = new RenderTargetBitmap((int)Math.Ceiling(width * nativeScale), (int)Math.Ceiling(height * nativeScale),
            96 * nativeScale, 96 * nativeScale, PixelFormats.Pbgra32);
        native.Render(visual);
        var scaled = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(scaled, BitmapScalingMode.HighQuality);
        using (var context = scaled.RenderOpen())
            context.DrawImage(native, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(scaled);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(output);
    }
}
