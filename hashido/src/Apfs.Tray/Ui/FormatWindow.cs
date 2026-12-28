using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Format;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Tray;

namespace Apfs.Tray.Ui;

/// <summary>
/// "Format a disk for Mac": which disk, how many partitions with which names and sizes, which format. No disk is chosen at first, so that nobody erases one by pressing Enter twice. The caller
/// asks once more before anything happens.
/// </summary>
internal sealed class FormatWindow : DialogWindow
{
    private readonly List<(FormatDisk Disk, RadioButton Button)> _disks = [];
    private readonly List<(string Format, RadioButton Button)> _formats = [];
    private readonly ComboBox _count = new() { MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly List<(FrameworkElement Row, TextBox Name, TextBox Size, TextBlock Unit)> _parts = [];
    private readonly TextBlock _sizes = UiKit.Text("1 GB is 1,000,000,000 bytes, as on the disk's label. The last partition gets what is left.", 12, Role.InkSoft);
    private readonly StackPanel _secret = new() { Margin = new Thickness(28, 8, 0, 0) };
    private readonly PasswordBox _password = new(), _again = new();
    private readonly TextBox _hint = new() { MaxLength = 100 };
    private readonly TextBlock _error = UiKit.Text("", role: Role.Alert);
    private FormatAnswer? _answer;

    private FormatWindow(Window? owner, IReadOnlyList<FormatDisk> disks) : base("Format a disk for Mac", owner)
    {
        var body = new StackPanel();
        body.Children.Add(UiKit.Heading("Format a disk for Mac", 20));
        body.Children.Add(UiKit.Margin(UiKit.Text("Everything on the disk you choose will be deleted, including partitions that are not shown here. Copy what you still need first.",
            role: Role.InkSoft), 0, 6, 0, 14));
        body.Children.Add(UiKit.Text("Disk", strong: true));
        foreach (var d in disks)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = d.Description, TextWrapping = TextWrapping.Wrap });
            string holds = d.Volumes.Count > 0 ? string.Join(", ", d.Volumes) : "No volume that maxie or Windows can show";
            content.Children.Add(UiKit.Margin(UiKit.Text(holds, 12, Role.InkSoft), 0, 2, 0, 0));
            var b = new RadioButton { Content = content, GroupName = "FormatDisk", Margin = new Thickness(0, 6, 0, 0) };
            AutomationProperties.SetName(b, $"{d.Description}, {holds}");
            _disks.Add((d, b));
            body.Children.Add(b);
        }
        body.Children.Add(UiKit.Margin(UiKit.Text("Partitions", strong: true), 0, 16, 0, 6));
        _count.Items.Add("1 (the whole disk)");
        for (int n = 2; n <= MacFormat.MaxPartitions; n++) _count.Items.Add($"{n}");
        AutomationProperties.SetName(_count, "Partitions");
        Motion.PressOnlyCloses(_count);
        Motion.WinUiDropDown(_count);
        body.Children.Add(_count);
        for (int i = 0; i < MacFormat.MaxPartitions; i++) body.Children.Add(PartitionRow(i));
        body.Children.Add(UiKit.Margin(_sizes, 0, 6, 0, 0));
        _count.SelectedIndex = 0;
        ShowRows();
        _count.SelectionChanged += (_, _) => { ShowRows(); Refit(); };
        body.Children.Add(UiKit.Margin(UiKit.Text("Format", strong: true), 0, 16, 0, 2));
        foreach (var (format, note) in new[]
        {
            (MacFormat.HfsPlus, "Works with every Mac, and is best for hard disks. maxie writes to it right away."),
            (MacFormat.Apfs, "The current format, best for SSDs. Needs macOS 10.13 or later. Press Allow writing in maxie before you copy files to it."),
            (MacFormat.EncryptedApfs, "Like APFS, but nobody can read the files without the password. maxie and the Mac ask for it."),
        })
        {
            string title = MacFormat.DisplayName(format)!;
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(UiKit.Margin(UiKit.Text(note, 12, Role.InkSoft), 0, 2, 0, 0));
            var b = new RadioButton { Content = content, GroupName = "MacFormat", Margin = new Thickness(0, 6, 0, 0), IsChecked = _formats.Count == 0 };
            AutomationProperties.SetName(b, $"{title}. {note}");
            b.Checked += (_, _) => ShowSecret();
            _formats.Add((format, b));
            body.Children.Add(b);
        }
        Field("Password", _password);
        Field("Password again", _again);
        Field("Hint (optional; anyone who has the disk can read it)", _hint);
        _secret.Children.Add(UiKit.Margin(UiKit.Text("Keep the password safe. If you forget it, nobody can open the disk again, and maxie can't either. All partitions get this password.",
            12, Role.InkSoft), 0, 8, 0, 0));
        body.Children.Add(_secret);
        _secret.Visibility = Visibility.Collapsed;
        _error.Margin = new Thickness(0, 12, 0, 0);
        _error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        body.Children.Add(_error);
        Layout(body, Button(WinText.U("Action.CancelDialog"), ButtonKind.Secondary, Close), Button("Continue…", ButtonKind.Accent, Submit));
    }

    private FrameworkElement PartitionRow(int i)
    {
        var name = new TextBox { Text = i == 0 ? "Untitled" : $"Untitled {i + 1}", MaxLength = 100 };
        var size = new TextBox { MaxLength = 12, Width = 90, Margin = new Thickness(8, 0, 0, 0) };
        var rest = UiKit.Text("GB", role: Role.InkSoft);
        rest.Margin = new Thickness(8, 0, 0, 0);
        rest.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(name, $"Name of partition {i + 1}");
        AutomationProperties.SetName(size, $"Size of partition {i + 1} in GB");
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(rest, Dock.Right);
        DockPanel.SetDock(size, Dock.Right);
        row.Children.Add(rest);
        row.Children.Add(size);
        row.Children.Add(name);
        _parts.Add((row, name, size, rest));
        return row;
    }

    private void Field(string label, Control box)
    {
        _secret.Children.Add(UiKit.Margin(UiKit.Text(label, 12), 0, _secret.Children.Count == 0 ? 0 : 8, 0, 4));
        AutomationProperties.SetName(box, label);
        _secret.Children.Add(box);
    }

    private string Format => _formats.First(f => f.Button.IsChecked == true).Format;

    private void ShowSecret()
    {
        _secret.Visibility = UiKit.Vis(Format == MacFormat.EncryptedApfs);
        Refit();
    }

    private int Count => _count.SelectedIndex + 1;

    /// <summary>Only as many rows as partitions; the last one has no size of its own.</summary>
    private void ShowRows()
    {
        for (int i = 0; i < _parts.Count; i++)
        {
            var p = _parts[i];
            p.Row.Visibility = UiKit.Vis(i < Count);
            p.Size.Visibility = UiKit.Vis(i < Count - 1);
            p.Unit.Visibility = UiKit.Vis(Count > 1);
            p.Unit.Text = i < Count - 1 ? "GB" : "the rest";
        }
        _sizes.Visibility = UiKit.Vis(Count > 1);
    }

    /// <returns>What is wrong; null if every row is usable. Whether the disk has room is checked by the service before it erases anything.</returns>
    private string? ReadParts(string format, List<MacPartition> parts)
    {
        for (int i = 0; i < Count; i++)
        {
            string name = _parts[i].Name.Text.Trim();
            if (!MacFormat.NameFits(format, name)) return Count == 1 ? "This name can't be used. Choose another one." : $"The name of partition {i + 1} can't be used. Choose another one.";
            long length = 0;
            if (i < Count - 1)
            {
                if (!decimal.TryParse(_parts[i].Size.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out decimal gb) || gb is <= 0 or > 1_000_000)
                    return $"Type the size of partition {i + 1} in GB, for example 250.";
                length = (long)(gb * 1_000_000_000);
            }
            parts.Add(new(name, length));
        }
        return null;
    }

    private void Submit()
    {
        var disk = _disks.FirstOrDefault(d => d.Button.IsChecked == true).Disk;
        string format = Format;
        bool encrypted = format == MacFormat.EncryptedApfs;
        string? password = encrypted ? _password.Password : null, hint = encrypted ? _hint.Text.Trim() : null;
        var parts = new List<MacPartition>();
        string? error = disk is null ? "Choose the disk first." : null;
        error ??= ReadParts(format, parts);
        error ??= MacFormat.SecretObstacle(format, password, hint);
        if (encrypted) error ??= password != _again.Password ? "The two passwords are different. Type them again." : null;
        if (error is not null)
        {
            _error.Text = error;
            _error.Visibility = Visibility.Visible;
            Refit();
            return;
        }
        _answer = new FormatAnswer(disk!, format, parts, password, string.IsNullOrEmpty(hint) ? null : hint);
        Close();
    }

    protected override void OnEnter() => Submit();

    /// <summary>Cancel, Esc and closing → null.</summary>
    public static async Task<FormatAnswer?> AskAsync(Window? owner, IReadOnlyList<FormatDisk> disks)
    {
        var w = new FormatWindow(owner, disks);
        await w.ShowAndWaitAsync(w._disks[0].Button);
        return w._answer;
    }
}
