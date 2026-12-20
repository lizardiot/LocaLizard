using System.Text;

namespace LocaLizard.App;

public sealed class IoTLanguageAssistantForm : Form
{
    private readonly TextBox englishIso = new() { Dock = DockStyle.Fill };
    private readonly TextBox russianIso = new() { Dock = DockStyle.Fill };
    private readonly TextBox cabFile = new() { Dock = DockStyle.Fill };
    private readonly TextBox outputIso = new() { Dock = DockStyle.Fill };
    private readonly Label status = new() { AutoSize = true, ForeColor = Color.DimGray };

    public IoTLanguageAssistantForm()
    {
        Text = "LocaLizard — дополнительные сценарии IoT";
        Width = 900; Height = 670; MinimumSize = new Size(780, 560);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 6) };
        tabs.TabPages.Add(BuildIsoPage());
        tabs.TabPages.Add(BuildOnlinePage());
        Controls.Add(tabs);
    }

    private TabPage BuildIsoPage()
    {
        var page = new TabPage("Установочный ISO") { Padding = new Padding(16), AutoScroll = true };
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 0, Padding = new Padding(4) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddHeading(layout, "Сборка русской Windows IoT Enterprise LTSC",
            "Выберите английский исходный ISO и русский образ-донор. Будет создан отдельный PowerShell-сценарий сборки установочного ISO.");
        AddPathRow(layout, "Исходный ISO IoT (en-US)", englishIso, "ISO (*.iso)|*.iso|Все файлы (*.*)|*.*", false);
        AddPathRow(layout, "Русский ISO-донор (ru-RU)", russianIso, "ISO (*.iso)|*.iso|Все файлы (*.*)|*.*", false);
        AddPathRow(layout, "Client Language Pack CAB (необязательно)", cabFile, "CAB (*.cab)|*.cab|Все файлы (*.*)|*.*", false);
        AddPathRow(layout, "Путь итогового ISO", outputIso, "ISO (*.iso)|*.iso", true);
        AddControl(layout, new Label
        {
            AutoSize = true, MaximumSize = new Size(810, 0), ForeColor = Color.DimGray,
            Text = "Поддерживаются x64-образы одной сборки: IoTEnterpriseS en-US и IoTEnterpriseS ru-RU либо EnterpriseS ru-RU. Редакции Evaluation не поддерживаются. Если CAB отсутствует, русская Windows используется как основа; переход EnterpriseS → IoTEnterpriseS выполняется только когда его разрешает DISM и может требовать действующую лицензию IoT. Нужны Windows ADK Deployment Tools, PowerShell 5.1 x64, права администратора, диск NTFS и не менее 30 ГБ свободного места. Полная локализация не гарантируется; проверяйте ISO в виртуальной машине.",
            Margin = new Padding(4, 12, 4, 12), Tag = "muted"
        });
        var build = new Button { Text = "Создать сценарий сборки ISO", AutoSize = true, Height = 38 };
        build.Click += (_, _) => SaveBuildScript();
        AddControl(layout, build);
        status.Margin = new Padding(4, 8, 4, 0);
        AddControl(layout, status);
        page.Controls.Add(layout);
        return page;
    }

    private TabPage BuildOnlinePage()
    {
        var page = new TabPage("Установленная Windows") { Padding = new Padding(18) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 0, Padding = new Padding(4) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddHeading(layout, "Русский язык для уже установленной IoT Windows",
            "Этот сценарий не меняет ISO и не переустанавливает систему. Он пытается получить ru-RU через Windows Update, затем настраивает язык пользователя и региональные параметры.");
        AddControl(layout, new Label
        {
            AutoSize = true, MaximumSize = new Size(810, 0),
            Text = "Требуются Windows IoT Enterprise LTSC, подключение к интернету, доступность языкового пакета через Windows Update, Windows PowerShell 5.1 x64 и права администратора. Если автоматическая загрузка недоступна, сценарий откроет языковые параметры Windows. После выбора ru-RU потребуется повторный запуск и перезагрузка.",
            Margin = new Padding(4, 10, 4, 16), Tag = "muted"
        });
        var save = new Button { Text = "Сохранить сценарий настройки Windows", AutoSize = true, Height = 38 };
        save.Click += (_, _) => SaveOnlineScript();
        AddControl(layout, save);
        page.Controls.Add(layout);
        return page;
    }

    private static void AddHeading(TableLayoutPanel layout, string heading, string description)
    {
        AddControl(layout, new Label { Text = heading, AutoSize = true, Font = new Font("Segoe UI Semibold", 16F, FontStyle.Bold), Margin = new Padding(4, 4, 4, 8) });
        AddControl(layout, new Label { Text = description, AutoSize = true, MaximumSize = new Size(810, 0), ForeColor = Color.DimGray, Margin = new Padding(4, 0, 4, 16), Tag = "muted" });
    }

    private static void AddControl(TableLayoutPanel layout, Control control)
    {
        var row = layout.RowCount++;
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (control is Button) control.Dock = DockStyle.Left;
        layout.Controls.Add(control, 0, row);
    }

    private static void AddPathRow(TableLayoutPanel layout, string caption, TextBox field, string filter, bool save)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 2, Margin = new Padding(4, 7, 4, 7)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = new Label
        {
            Text = caption, AutoSize = true, Anchor = AnchorStyles.Left,
            Padding = new Padding(0, 0, 4, 4), AccessibleName = caption
        };
        row.Controls.Add(label, 0, 0);
        row.SetColumnSpan(label, 2);
        field.Margin = new Padding(0, 2, 6, 0);
        field.Dock = DockStyle.Fill;
        field.MinimumSize = new Size(80, field.PreferredHeight);
        field.AccessibleName = caption;
        field.AccessibleDescription = $"Путь для параметра: {caption}";
        row.Controls.Add(field, 0, 1);
        var browse = new Button
        {
            Text = save ? "Сохранить как…" : "Обзор…",
            AutoSize = true, MinimumSize = new Size(92, 0), Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 2, 0, 0)
        };
        browse.AccessibleName = save ? $"Выбрать место сохранения: {caption}" : $"Выбрать файл: {caption}";
        browse.Click += (_, _) =>
        {
            if (save)
            {
                using var dialog = new SaveFileDialog { Filter = filter, DefaultExt = "iso", AddExtension = true, FileName = "Windows_IoT_LTSC_ru-RU.iso", Title = caption };
                if (dialog.ShowDialog() == DialogResult.OK) field.Text = dialog.FileName;
            }
            else
            {
                using var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true, Title = caption };
                if (dialog.ShowDialog() == DialogResult.OK) field.Text = dialog.FileName;
            }
        };
        row.Controls.Add(browse, 1, 1);
        AddControl(layout, row);
    }

    private void SaveBuildScript()
    {
        try
        {
            var english = ValidateFile(englishIso.Text, ".iso", "английский исходный ISO");
            var russian = ValidateFile(russianIso.Text, ".iso", "русский ISO-донор");
            if (string.Equals(english, russian, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Для исходного образа и донора выберите два разных файла.");
            var output = Path.GetFullPath(outputIso.Text.Trim());
            if (!output.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Путь итогового образа должен иметь расширение .iso.");
            if (File.Exists(output)) throw new IOException("Файл итогового ISO уже существует. Выберите другое имя.");
            if (string.Equals(output, english, StringComparison.OrdinalIgnoreCase) || string.Equals(output, russian, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Итоговый ISO не может совпадать с входными файлами.");
            var cab = string.IsNullOrWhiteSpace(cabFile.Text) ? "" : ValidateFile(cabFile.Text, ".cab", "языковой пакет CAB");
            var script = ReadEmbeddedScript("Build-RussianIoTIso.ps1")
                .Replace("__ENGLISH_ISO__", PowerShellLiteral(english), StringComparison.Ordinal)
                .Replace("__RUSSIAN_ISO__", PowerShellLiteral(russian), StringComparison.Ordinal)
                .Replace("__LANGUAGE_PACK_CAB__", PowerShellLiteral(cab), StringComparison.Ordinal)
                .Replace("__OUTPUT_ISO__", PowerShellLiteral(output), StringComparison.Ordinal);
            using var dialog = new SaveFileDialog
            {
                Filter = "PowerShell (*.ps1)|*.ps1", DefaultExt = "ps1", AddExtension = true,
                InitialDirectory = Path.GetDirectoryName(output), FileName = "Build-RussianIoTIso.ps1", Title = "Сохранить сценарий сборки"
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            File.WriteAllText(dialog.FileName, script, new UTF8Encoding(true));
            status.Text = "Сценарий сохранён: " + dialog.FileName;
            MessageBox.Show(this, "Сценарий сохранён. Проверьте его содержимое, затем запустите в Windows PowerShell 5.1 x64 от имени администратора. Нужен Windows ADK Deployment Tools. Исходные ISO не изменяются.",
                "LocaLizard", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "LocaLizard", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void SaveOnlineScript()
    {
        try
        {
            var script = ReadEmbeddedScript("Set-InstalledIoTRussian.ps1");
            using var dialog = new SaveFileDialog
            {
                Filter = "PowerShell (*.ps1)|*.ps1", DefaultExt = "ps1", AddExtension = true,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                FileName = "Set-InstalledIoTRussian.ps1", Title = "Сохранить сценарий настройки установленной Windows"
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            File.WriteAllText(dialog.FileName, script, new UTF8Encoding(true));
            status.Text = "Сценарий сохранён: " + dialog.FileName;
            MessageBox.Show(this, "Сценарий сохранён. Запустите его в Windows PowerShell 5.1 x64 от имени администратора на установленной Windows IoT Enterprise LTSC. После применения настроек перезагрузите компьютер.",
                "LocaLizard", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "LocaLizard", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private static string ValidateFile(string value, string extension, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Укажите " + label + ".");
        var fullPath = Path.GetFullPath(value.Trim());
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Не найден " + label + ".", fullPath);
        if (!string.Equals(Path.GetExtension(fullPath), extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Файл «{label}» должен иметь расширение {extension}.");
        return fullPath;
    }

    private static string PowerShellLiteral(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string ReadEmbeddedScript(string fileName)
    {
        var resourceName = fileName switch
        {
            "Build-RussianIoTIso.ps1" => "LocaLizard.App.Scripts.Build-RussianIoTIso.ps1",
            "Set-InstalledIoTRussian.ps1" => "LocaLizard.App.Scripts.Set-InstalledIoTRussian.ps1",
            _ => throw new ArgumentOutOfRangeException(nameof(fileName))
        };
        using var stream = typeof(IoTLanguageAssistantForm).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("В сборке не найден встроенный сценарий: " + fileName);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }
}
