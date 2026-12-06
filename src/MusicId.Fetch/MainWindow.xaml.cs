using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Strongthium.MusicId.Fetch.App;

/// <summary>The two pages, down the side. Closing the window while it downloads stops the download first, keeping
/// what it has, and then closes.</summary>
public partial class MainWindow : Window
{
    private readonly DownloadPage download = new();
    private AboutPage? about;
    private bool closing;

    public MainWindow()
    {
        InitializeComponent();
        var image = new BitmapImage(new Uri("pack://application:,,,/Assets/music-id.png"));
        Logo.Source = image;
        Icon = image;
        Page.Content = download;
        if (Program.StartView == "about") AboutNav.IsChecked = true;
        if (Program.ShotFile is { } file) Loaded += async (_, _) => await PictureAsync(file);
    }

    /// <summary>Saves a picture of the window, once everything is laid out and drawn, and closes it.</summary>
    private async Task PictureAsync(string file)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(800);
        var source = PresentationSource.FromVisual(this);
        var scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        var size = new Size(Root.ActualWidth, Root.ActualHeight);
        var bitmap = new RenderTargetBitmap((int)(size.Width * scale), (int)(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var background = (Brush?)TryFindResource("SolidBackgroundFillColorBaseBrush") ?? Brushes.White;
            context.DrawRectangle(background, null, new Rect(size));
            context.DrawRectangle(new VisualBrush(Root), null, new Rect(size));
        }
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var stream = File.Create(file)) encoder.Save(stream);
        Close();
    }

    private void Download_Checked(object sender, RoutedEventArgs e)
    {
        if (Page is not null) Page.Content = download;
    }

    private void About_Checked(object sender, RoutedEventArgs e) => Page.Content = about ??= new AboutPage();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closing || !download.Running) return;
        e.Cancel = true;
        closing = true;
        Title = "music-id-fetch: stopping…";
        download.StopThen(Close);
    }
}
