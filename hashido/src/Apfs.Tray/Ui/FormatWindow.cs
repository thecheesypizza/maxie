using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Format;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Tray;

namespace Apfs.Tray.Ui;

/// <summary>
/// "Format a disk for Mac": which disk, which name, which format. No disk is chosen at first, so that nobody erases one by pressing Enter twice. The caller
/// asks once more before anything happens.
/// </summary>
internal sealed class FormatWindow : DialogWindow
{
    private readonly List<(FormatDisk Disk, RadioButton Button)> _disks = [];
    private readonly List<(string Format, RadioButton Button)> _formats = [];
    private readonly TextBox _name = new() { Text = "Untitled", MaxLength = 100 };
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
        body.Children.Add(UiKit.Margin(UiKit.Text("Name", strong: true), 0, 16, 0, 6));
        AutomationProperties.SetName(_name, "Name");
        body.Children.Add(_name);
        body.Children.Add(UiKit.Margin(UiKit.Text("Format", strong: true), 0, 16, 0, 2));
        foreach (var (format, note) in new[]
        {
            (MacFormat.HfsPlus, "Works with every Mac, and is best for hard disks. maxie writes to it right away."),
            (MacFormat.Apfs, "The current format, best for SSDs. Needs macOS 10.13 or later. Press Allow writing in maxie before you copy files to it."),
        })
        {
            string title = MacFormat.DisplayName(format)!;
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(UiKit.Margin(UiKit.Text(note, 12, Role.InkSoft), 0, 2, 0, 0));
            var b = new RadioButton { Content = content, GroupName = "MacFormat", Margin = new Thickness(0, 6, 0, 0), IsChecked = _formats.Count == 0 };
            AutomationProperties.SetName(b, $"{title}. {note}");
            _formats.Add((format, b));
            body.Children.Add(b);
        }
        _error.Margin = new Thickness(0, 12, 0, 0);
        _error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        body.Children.Add(_error);
        Layout(body, Button(WinText.U("Action.CancelDialog"), ButtonKind.Secondary, Close), Button("Continue…", ButtonKind.Accent, Submit));
    }

    private void Submit()
    {
        var disk = _disks.FirstOrDefault(d => d.Button.IsChecked == true).Disk;
        string format = _formats.First(f => f.Button.IsChecked == true).Format;
        string name = _name.Text.Trim();
        string? error = disk is null ? "Choose the disk first." : null;
        if (error is null)
            try { _ = format == MacFormat.Apfs ? ApfsFormat.VolumeName(name) : HfsFormat.VolumeName(name); }
            catch (ArgumentException) { error = "This name can't be used. Choose another one."; }
        if (error is not null)
        {
            _error.Text = error;
            _error.Visibility = Visibility.Visible;
            Refit();
            return;
        }
        _answer = new FormatAnswer(disk!, format, name);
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
