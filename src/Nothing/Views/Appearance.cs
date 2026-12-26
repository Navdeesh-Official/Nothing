using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Nothing;

internal sealed record Appearance(bool Light = false, string Accent = "White")
{
    // Each pair keeps text and action buttons legible against its surface.
    internal static readonly Dictionary<string, (string Dark, string Light)> Accents = new()
    {
        ["White"] = ("#FFFFFF", "#191A23"),
        ["Iris"] = ("#C5B7FF", "#5734BB"),
        ["Ocean"] = ("#84CDFF", "#005E99"),
        ["Mint"] = ("#79E1B9", "#006B50"),
        ["Amber"] = ("#FFCC80", "#914400"),
        ["Rose"] = ("#FFA2C1", "#AB1850"),
    };

    internal static readonly Dictionary<string, (string Dark, string Light)> Surfaces = new()
    {
        ["Frame"] = ("#0D0D12", "#F7F8FC"),
        ["Panel"] = ("#16161F", "#FFFFFF"),
        ["Raised"] = ("#20212E", "#EAECF4"),
        ["Hover"] = ("#302E49", "#E0E4F4"),
        ["Line"] = ("#353544", "#CDD1DF"),
        ["Ink"] = ("#FFFFFF", "#161721"),
        ["Secondary"] = ("#E2E0F0", "#32334B"),
        ["Muted"] = ("#ACAABE", "#555973"),
        ["Subtle"] = ("#282837", "#F1F2F7"),
        ["Track"] = ("#101018", "#E8EAF2"),
        ["Danger"] = ("#FF6B6B", "#AA163F"),
        ["AccentInk"] = ("#000000", "#FFFFFF"),
        ["Good"] = ("#6CE596", "#087D4C"),
        ["Warning"] = ("#FFC857", "#8D4C00"),
        ["QuickGlass"] = ("#FA10101A", "#FCF6F7FC"),
        ["QuickField"] = ("#FF1A1A26", "#FFFFFF"),
        ["QuickLine"] = ("#FF48475E", "#C7CAD8"),
    };

    public void Apply()
    {
        if (Application.Current?.TryFindResource("Palette") is Palette palette)
            palette.Update(this);
    }
}

// Explicit binding source keeps brushes shared by XAML templates and code-created controls in sync.
public sealed class Palette : INotifyPropertyChanged
{
    private Appearance _appearance = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Light => _appearance.Light;
    internal bool OriginalArtwork => (_appearance.Accent ?? "White") == "White" || !Appearance.Accents.ContainsKey(_appearance.Accent!);

    public Color this[string key]
    {
        get
        {
            var colors = key == "Accent"
                ? Appearance.Accents.GetValueOrDefault(_appearance.Accent ?? "White", Appearance.Accents["White"])
                : Appearance.Surfaces[key];
            return (Color)ColorConverter.ConvertFromString(_appearance.Light ? colors.Light : colors.Dark);
        }
    }

    internal void Update(Appearance appearance)
    {
        _appearance = appearance;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }
}
