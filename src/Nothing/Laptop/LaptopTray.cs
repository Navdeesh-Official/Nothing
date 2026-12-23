using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Nothing;

internal sealed class LaptopTray : IDisposable
{
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.NotifyIcon _notification;
    private readonly Drawing.Icon _icon;

    public LaptopTray(MainWindow window)
    {
        var resource = Application.GetResourceStream(new Uri("/Nothing;component/Nothing.ico", UriKind.Relative));
        using Stream? source = resource?.Stream;
        _icon = source is null ? (Drawing.Icon)Drawing.SystemIcons.Application.Clone()
            : new Drawing.Icon(source, Forms.SystemInformation.SmallIconSize);

        void Open() => window.Dispatcher.BeginInvoke(() => window.Reveal());
        _menu.Items.Add("Open Nothing", null, (_, _) => Open());
        _menu.Items.Add("Computer Use HUD", null, (_, _) => window.Dispatcher.BeginInvoke(() => window.ToggleComputerUseHud()));
        _menu.Items.Add("Live Call", null, (_, _) => window.Dispatcher.BeginInvoke(() => window.ToggleLiveCall()));
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("Quit Nothing", null, (_, _) => window.Dispatcher.BeginInvoke(() => _ = window.QuitAsync()));
        _notification = new Forms.NotifyIcon { Icon = _icon, Text = "Nothing", ContextMenuStrip = _menu };
        _notification.MouseClick += (_, mouse) =>
        {
            if (mouse.Button == Forms.MouseButtons.Left) Open();
        };
        _notification.Visible = true;
    }

    public void Dispose()
    {
        _notification.Dispose();
        _menu.Dispose();
        _icon.Dispose();
    }
}
