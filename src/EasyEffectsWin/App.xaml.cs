using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace EasyEffectsWin;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string? explicitPath = null;
        string? screenshotPath = null;
        var screenshotAutoStart = false;
        var screenshotMixer = false;

        for (var i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i])
            {
                case "--config":
                case "-c":
                    if (i + 1 < e.Args.Length)
                    {
                        explicitPath = e.Args[++i];
                    }

                    break;
                case "--screenshot":
                    if (i + 1 < e.Args.Length)
                    {
                        screenshotPath = e.Args[++i];
                    }

                    break;
                case "--screenshot-running":
                    screenshotAutoStart = true;
                    break;
                case "--screenshot-mixer":
                    screenshotMixer = true;
                    break;
            }
        }

        var configPath = AppConfig.ResolveConfigPath(explicitPath);
        AppConfig config;

        try
        {
            config = AppConfig.Load(configPath);
        }
        catch (Exception ex)
        {
            try
            {
                File.Copy(configPath, configPath + ".invalid.bak", overwrite: true);
            }
            catch
            {
                // Backing up the invalid file is best-effort.
            }

            config = AppConfig.CreateDefault();
            try
            {
                config.Save(configPath);
            }
            catch
            {
                // Saving defaults is best-effort; the app can still run.
            }

            MessageBox.Show(
                $"The configuration file could not be read; a default configuration was restored.\n\n{ex.Message}",
                "Easy Audio",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        var window = new MainWindow(config, configPath);
        MainWindow = window;

        if (screenshotPath != null)
        {
            // Development aid: render the UI off-screen to a PNG without disturbing the desktop.
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -6000;
            window.Top = -6000;
            window.Show();

            if (screenshotAutoStart)
            {
                window.StartForScreenshot();
            }

            if (screenshotMixer)
            {
                window.ShowMixerForScreenshot();
            }

            // The App Mixer now fills asynchronously; allow a little extra time for its progressive scan.
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(screenshotMixer ? 2600 : 1300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    CaptureWindow(window, screenshotPath);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(screenshotPath + ".error.txt", ex.ToString());
                }
                finally
                {
                    window.Close();
                    Shutdown();
                }
            };
            timer.Start();
            return;
        }

        window.Show();
    }

    private static void CaptureWindow(Window window, string path)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(window);

        var width = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);

        var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
