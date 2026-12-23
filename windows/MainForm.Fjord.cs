using Microsoft.Win32;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;

namespace RapierProxy;

internal sealed partial class MainForm
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string LoginCommand => $"\"{Application.ExecutablePath}\" --startup";
    private string PhotoPath => Path.Combine(dataDirectory, "background.jpg");
    private bool savingBackground;

    private static bool LoginStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return string.Equals(key?.GetValue("RapierProxy") as string, LoginCommand, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private static void SetLoginStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("RapierProxy", LoginCommand);
        else if (LoginStart()) key.DeleteValue("RapierProxy", false);
    }

    private void SendBackground()
    {
        if (IsDisposed || Disposing || view.IsDisposed) return;
        var background = File.Exists(PhotoPath) ? Convert.ToBase64String(File.ReadAllBytes(PhotoPath)) : "";
        view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { background }));
    }

    private async void PickBackground()
    {
        if (savingBackground) return;
        savingBackground = true;
        try
        {
            using var picker = new OpenFileDialog {
                Title = "Выбрать фон", Filter = "Фотографии (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp",
                CheckFileExists = true, RestoreDirectory = true
            };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            var input = picker.FileName;
            await Task.Run(() => SavePhoto(input, PhotoPath));
            SendBackground();
        }
        catch (Exception) { Send("Не удалось открыть фото. Выбери JPG, PNG или BMP до 32 МБ и 64 мегапикселей."); }
        finally { savingBackground = false; }
    }

    internal static void SavePhoto(string source, string destination)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.OpenRead(source))
            {
                if (stream.Length > 32L * 1024 * 1024) throw new InvalidDataException();
                using var image = Image.FromStream(stream);
                if ((long)image.Width * image.Height > 64000000) throw new InvalidDataException();
                if (image.PropertyIdList.Contains(0x112) && image.GetPropertyItem(0x112)?.Value is [var first, ..])
                {
                    image.RotateFlip(first switch {
                        2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone,
                        4 => RotateFlipType.RotateNoneFlipY, 5 => RotateFlipType.Rotate90FlipX,
                        6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX,
                        8 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone
                    });
                }
                var scale = Math.Min(1, 2200d / Math.Max(image.Width, image.Height));
                using var bitmap = new Bitmap(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.FromArgb(4, 29, 33));
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(image, 0, 0, bitmap.Width, bitmap.Height);
                }
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
                bitmap.Save(temporary, ImageCodecInfo.GetImageEncoders().First(x => x.FormatID == ImageFormat.Jpeg.Guid), parameters);
            }
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
    }
}
