using Microsoft.Win32;

namespace LocaLizard.App;

/// <summary>
/// Applies the LocaLizard light/dark palette and keeps appearance preferences
/// separate from build profiles.
/// </summary>
internal static class UiThemeManager
{
    private const string RegistryPath = @"Software\LocaLizard";
    private static readonly Color Accent = Color.FromArgb(0, 142, 101);

    private readonly record struct Palette(
        Color Window, Color Surface, Color Input, Color Border, Color Text,
        Color Muted, Color AccentText, Color Mint, Color Hover);

    public static string Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
            var value = key?.GetValue("UiTheme") as string;
            return value is "Light" or "Dark" ? value : "System";
        }
        catch { return "System"; }
    }

    public static void Save(string theme)
    {
        if (theme is not ("System" or "Light" or "Dark")) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
            key?.SetValue("UiTheme", theme, RegistryValueKind.String);
        }
        catch { /* Appearance preferences must never block startup. */ }
    }

    public static void Apply(Control root, string theme)
    {
        var dark = theme == "Dark" || (theme == "System" && IsWindowsDarkMode());
        var palette = dark
            ? new Palette(Color.FromArgb(16, 21, 28), Color.FromArgb(26, 34, 44),
                Color.FromArgb(20, 27, 35), Color.FromArgb(48, 60, 72),
                Color.FromArgb(237, 244, 250), Color.FromArgb(162, 176, 191),
                Color.FromArgb(16, 31, 26), Color.FromArgb(20, 47, 42),
                Color.FromArgb(31, 43, 53))
            : new Palette(Color.FromArgb(245, 247, 249), Color.White,
                Color.FromArgb(250, 251, 252), Color.FromArgb(227, 232, 237),
                Color.FromArgb(25, 34, 47), Color.FromArgb(105, 117, 134),
                Color.White, Color.FromArgb(243, 252, 248), Color.FromArgb(243, 252, 248));

        ApplyRecursive(root, palette);
        root.Invalidate(true);
    }

    private static void ApplyRecursive(Control control, Palette palette)
    {
        if ((control.Tag as string) == "brand")
        {
            control.BackColor = Accent;
            control.ForeColor = Color.White;
        }
        else if ((control.Tag as string) == "dropzone")
        {
            control.BackColor = palette.Mint;
            control.ForeColor = palette.Text;
            if (control is Panel dropPanel) dropPanel.BorderStyle = BorderStyle.FixedSingle;
        }
        else if (control is Form or TabPage)
        {
            control.BackColor = palette.Window;
            control.ForeColor = palette.Text;
        }
        else if (control is TabControl tabControl)
        {
            tabControl.BackColor = palette.Window;
            tabControl.ForeColor = palette.Text;
        }
        else if (control is GroupBox)
        {
            control.BackColor = palette.Surface;
            control.ForeColor = palette.Text;
        }
        else if (control is TextBoxBase textBox)
        {
            textBox.BackColor = palette.Input;
            textBox.ForeColor = palette.Text;
            textBox.BorderStyle = BorderStyle.FixedSingle;
        }
        else if (control is ComboBox comboBox)
        {
            comboBox.BackColor = palette.Input;
            comboBox.ForeColor = palette.Text;
            comboBox.FlatStyle = FlatStyle.Flat;
        }
        else if (control is Button button)
        {
            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = palette.Border;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = palette.Hover;
            button.BackColor = palette.Surface;
            button.ForeColor = palette.Text;
            button.Padding = new Padding(8, 3, 8, 3);
            if (button.AccessibleName == "primary")
            {
                button.BackColor = Accent;
                button.ForeColor = palette.AccentText;
                button.FlatAppearance.BorderSize = 0;
            }
        }
        else if (control is Label label)
        {
            label.BackColor = Color.Transparent;
            label.ForeColor = (control.Tag as string) switch
            {
                "muted" => palette.Muted,
                "accent" => palette.Text == Color.FromArgb(237, 244, 250)
                    ? Color.FromArgb(70, 214, 166) : Accent,
                "warning" => Color.DarkOrange,
                _ => palette.Text
            };
        }
        else if (control is CheckBox checkBox)
        {
            checkBox.BackColor = Color.Transparent;
            checkBox.ForeColor = palette.Text;
            checkBox.FlatStyle = FlatStyle.Flat;
        }
        else if (control is ListView listView)
        {
            listView.BackColor = palette.Input;
            listView.ForeColor = palette.Text;
            listView.BorderStyle = BorderStyle.FixedSingle;
        }
        else if (control is ListBox listBox)
        {
            listBox.BackColor = palette.Input;
            listBox.ForeColor = palette.Text;
            listBox.BorderStyle = BorderStyle.FixedSingle;
        }
        else if (control is RichTextBox richTextBox)
        {
            richTextBox.BackColor = palette.Input;
            richTextBox.ForeColor = palette.Text;
            richTextBox.BorderStyle = BorderStyle.FixedSingle;
        }
        else if (control is Panel or TableLayoutPanel or FlowLayoutPanel)
        {
            control.BackColor = palette.Window;
            control.ForeColor = palette.Text;
        }
        else
        {
            control.BackColor = palette.Surface;
            control.ForeColor = palette.Text;
        }

        foreach (Control child in control.Controls) ApplyRecursive(child, palette);
    }

    private static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch { return false; }
    }
}
