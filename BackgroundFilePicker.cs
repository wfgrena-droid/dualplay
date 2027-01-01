using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DualPlay;

internal static class BackgroundFilePicker
{
    internal static Task<string?> Pick()
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Explorer's dialog can wait for shell extensions or a slow drive. Keep the main UI responsive.
        var picker = new Thread(() =>
        {
            try
            {
                var dialog = new OpenFileDialog
                {
                    Title = Locale.Text("Choose a background image", "Изображение для заставки"),
                    Filter = Locale.Text("Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tiff", "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tiff"),
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    CheckFileExists = true
                };
                if (dialog.ShowDialog() != true)
                {
                    result.SetResult(null);
                    return;
                }
                using var file = File.OpenRead(dialog.FileName);
                try
                {
                    _ = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0].PixelWidth;
                }
                catch (Exception ex) when (ex is FileFormatException or NotSupportedException)
                {
                    throw new IOException(Locale.Text("This file is not a supported image.", "Файл не является поддерживаемым изображением."), ex);
                }
                result.SetResult(dialog.FileName);
            }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true, Name = "DualPlay image picker" };
        picker.SetApartmentState(ApartmentState.STA);
        picker.Start();
        return result.Task;
    }
}
