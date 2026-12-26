using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Nothing;

// The artwork behind an empty chat. White keeps its original colors; other accents recolor it.
public sealed class Afterlight : Grid
{
    private static readonly Dictionary<(bool Light, Color Accent), BitmapSource> Cache = [];
    private Palette? _palette;

    public Afterlight()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) => Watch(TryFindResource("Palette") as Palette);
        Unloaded += (_, _) => Watch(null);
    }

    internal ImageSource? Source => Children.OfType<Image>().LastOrDefault()?.Source;

    private void Watch(Palette? palette)
    {
        if (_palette is not null) _palette.PropertyChanged -= PaletteChanged;
        _palette = palette;
        if (_palette is null) return;
        _palette.PropertyChanged += PaletteChanged;
        Refresh();
    }

    private void PaletteChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_palette is not { } palette) return;
        BitmapSource next = Artwork(palette.Light, palette.OriginalArtwork ? null : palette["Accent"]);
        if (ReferenceEquals(Source, next)) return;

        var image = new Image { Source = next, Stretch = Stretch.UniformToFill };
        bool fade = Children.Count > 0 && IsVisible && SystemParameters.ClientAreaAnimation;
        if (!fade) Children.Clear();
        Children.Add(image);
        if (!fade) return;
        var appear = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase() };
        appear.Completed += (_, _) =>
        {
            int index = Children.IndexOf(image);
            if (index > 0) Children.RemoveRange(0, index);
        };
        image.BeginAnimation(OpacityProperty, appear);
    }

    internal static BitmapSource Artwork(bool light, Color? accent)
    {
        var key = (light, accent ?? Colors.Transparent);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        BitmapSource art = Load(light && accent is null ? "CurrentLight.jpg" : "Current.jpg");
        if (accent is { } color)
        {
            var source = new FormatConvertedBitmap(art, PixelFormats.Bgr32, null, 0);
            int stride = source.PixelWidth * 4;
            byte[] pixels = new byte[stride * source.PixelHeight];
            source.CopyPixels(pixels, stride, 0);
            Tint(pixels, color, light);
            art = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
            art.Freeze();
        }
        return Cache[key] = art;
    }

    // Keeps the brightness of each strand and replaces its hue. Light mode paints it on white.
    internal static void Tint(byte[] bgr, Color accent, bool light)
    {
        for (int i = 0; i < bgr.Length; i += 4)
        {
            double glow = (.25 * bgr[i] + .4 * bgr[i + 1] + .35 * bgr[i + 2]) / 255;
            bgr[i] = Mix(accent.B);
            bgr[i + 1] = Mix(accent.G);
            bgr[i + 2] = Mix(accent.R);

            byte Mix(byte channel) => (byte)Math.Clamp(light
                ? 255 - (255 - channel) * Math.Min(1, glow * 1.5)
                : channel * glow * 1.6 + 255 * Math.Max(0, glow - .55) * .7, 0, 255);
        }
    }

    private static BitmapSource Load(string name)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri("pack://application:,,,/Nothing;component/Views/" + name);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
