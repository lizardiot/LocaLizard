using System.Text.Json;
using LocaLizard.Core;

namespace LocaLizard.App;

/// <summary>
/// Local JSON profile library. Profile files stay in the current Windows user's
/// LocalAppData directory and do not require a web service or database.
/// </summary>
internal sealed class ProfileManagerControl : UserControl
{
    private readonly Func<RunOptions> getCurrentOptions;
    private readonly Action<RunOptions> applyOptions;
    private readonly Action<string> writeLog;
    private readonly TextBox profileName = new() { Width = 260, Text = "Мой профиль" };
    private readonly ListView profiles = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        HideSelection = false, MultiSelect = false, GridLines = true,
        BorderStyle = BorderStyle.FixedSingle
    };
    private readonly Label message = new()
    {
        AutoSize = true, Text = "Профили хранятся локально на этом компьютере.", Tag = "muted"
    };

    private static string ProfileDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocaLizard", "Profiles");

    public ProfileManagerControl(Func<RunOptions> getCurrentOptions, Action<RunOptions> applyOptions, Action<string> writeLog)
    {
        this.getCurrentOptions = getCurrentOptions;
        this.applyOptions = applyOptions;
        this.writeLog = writeLog;
        BackColor = Color.Transparent;
        Padding = new Padding(12);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
            Padding = new Padding(8), Margin = new Padding(0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var heading = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 1, RowCount = 2,
            AutoSize = true, Margin = new Padding(4, 2, 4, 14)
        };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.Controls.Add(new Label
        {
            Text = "Сохранённые профили", AutoSize = true,
            Font = new Font("Segoe UI Semibold", 18F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 4)
        }, 0, 0);
        heading.Controls.Add(new Label
        {
            Text = "Сохраняйте параметры сборки в JSON, загружайте их повторно или переносите между компьютерами.",
            AutoSize = true, ForeColor = Color.DimGray, Tag = "muted",
            Margin = new Padding(0, 0, 0, 4)
        }, 0, 1);
        layout.Controls.Add(heading, 0, 0);

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(8),
            Margin = new Padding(0, 0, 0, 10)
        };
        toolbar.Controls.Add(new Label { Text = "Имя профиля", AutoSize = true, Padding = new Padding(0, 8, 4, 0) });
        toolbar.Controls.Add(profileName);
        toolbar.Controls.Add(CreateButton("Сохранить текущий", SaveCurrent));
        toolbar.Controls.Add(CreateButton("Импорт JSON", ImportJson));
        layout.Controls.Add(toolbar, 0, 1);

        profiles.Columns.Add("Профиль", 430);
        profiles.Columns.Add("Изменён", 180);
        profiles.DoubleClick += (_, _) => LoadSelected();
        layout.Controls.Add(profiles, 0, 2);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true, Padding = new Padding(4, 10, 4, 2), Margin = new Padding(0)
        };
        footer.Controls.Add(CreateButton("Загрузить", LoadSelected));
        footer.Controls.Add(CreateButton("Экспорт JSON", ExportSelected));
        footer.Controls.Add(CreateButton("Удалить", DeleteSelected));
        footer.Controls.Add(CreateButton("Обновить список", RefreshProfiles));
        footer.Controls.Add(message);
        layout.Controls.Add(footer, 0, 3);
        RefreshProfiles();
    }

    private static Button CreateButton(string caption, Action action)
    {
        var button = new Button { Text = caption, AutoSize = true, Height = 36, Margin = new Padding(4) };
        button.Click += (_, _) => action();
        return button;
    }

    private string? SelectedProfilePath => profiles.SelectedItems.Count == 0
        ? null : profiles.SelectedItems[0].Tag as string;

    private void SaveCurrent()
    {
        var name = profileName.Text.Trim();
        if (name.Length is < 1 or > 80)
        {
            SetMessage("Введите имя профиля длиной от 1 до 80 символов.");
            return;
        }
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safeName = new string(name.Select(ch => invalidCharacters.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(safeName))
        {
            SetMessage("Укажите допустимое имя файла.");
            return;
        }

        try
        {
            Directory.CreateDirectory(ProfileDirectory);
            var path = Path.Combine(ProfileDirectory, safeName + ".json");
            if (File.Exists(path) && MessageBox.Show(this, "Профиль с таким именем уже существует. Перезаписать его?",
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            RunOptionsProfile.WriteAtomic(path, getCurrentOptions());
            profileName.Text = safeName;
            RefreshProfiles();
            SelectPath(path);
            writeLog("Сохранён профиль: " + safeName);
            SetMessage("Профиль сохранён.");
        }
        catch (Exception ex) { SetMessage("Не удалось сохранить профиль: " + ex.Message); }
    }

    private void ImportJson()
    {
        using var dialog = new OpenFileDialog { Filter = "LocaLizard profile (*.json)|*.json", Title = "Импортировать профиль LocaLizard" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var options = RunOptionsProfile.Deserialize(File.ReadAllText(dialog.FileName));
            var name = Path.GetFileNameWithoutExtension(dialog.FileName);
            var invalidCharacters = Path.GetInvalidFileNameChars();
            var safeName = new string(name.Select(ch => invalidCharacters.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(safeName)) throw new InvalidDataException("Не удалось определить имя профиля.");
            Directory.CreateDirectory(ProfileDirectory);
            var destination = Path.Combine(ProfileDirectory, safeName + ".json");
            if (File.Exists(destination) && MessageBox.Show(this, "Профиль с таким именем уже существует. Перезаписать его?",
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            RunOptionsProfile.WriteAtomic(destination, options);
            profileName.Text = safeName;
            RefreshProfiles();
            SelectPath(destination);
            writeLog("Импортирован профиль: " + safeName);
            SetMessage("Профиль импортирован.");
        }
        catch (Exception ex) { SetMessage("Не удалось импортировать профиль: " + ex.Message); }
    }

    private void LoadSelected()
    {
        var path = SelectedProfilePath;
        if (path is null) { SetMessage("Сначала выберите профиль."); return; }
        try
        {
            var options = RunOptionsProfile.Deserialize(File.ReadAllText(path));
            var current = getCurrentOptions();
            var differences = RunOptionsProfile.DescribeDifferences(current, options);
            if (differences.Count > 0)
            {
                var preview = string.Join(Environment.NewLine, differences.Take(14));
                if (differences.Count > 14) preview += Environment.NewLine + $"… ещё {differences.Count - 14} изменений";
                var choice = MessageBox.Show(this,
                    "Отличия профиля (текущие значения → из файла):" + Environment.NewLine + preview +
                    Environment.NewLine + Environment.NewLine +
                    "Да — применить всё, включая пути. Нет — применить параметры сборки, сохранив текущие пути. Отмена — ничего не менять.",
                    AppInfo.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (choice == DialogResult.Cancel) return;
                applyOptions(choice == DialogResult.No
                    ? RunOptionsProfile.PreserveCurrentPaths(options, current)
                    : options);
            }
            else applyOptions(options);
            writeLog("Загружен профиль: " + Path.GetFileNameWithoutExtension(path));
            SetMessage("Профиль загружен в параметры сборки.");
        }
        catch (Exception ex) { SetMessage("Не удалось загрузить профиль: " + ex.Message); }
    }

    private void ExportSelected()
    {
        var path = SelectedProfilePath;
        if (path is null) { SetMessage("Сначала выберите профиль."); return; }
        using var dialog = new SaveFileDialog
        {
            Filter = "LocaLizard profile (*.json)|*.json", DefaultExt = "json",
            FileName = Path.GetFileName(path), Title = "Экспортировать профиль"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var options = RunOptionsProfile.Deserialize(File.ReadAllText(path));
            RunOptionsProfile.WriteAtomic(dialog.FileName, options);
            SetMessage("Профиль экспортирован.");
        }
        catch (Exception ex) { SetMessage("Не удалось экспортировать профиль: " + ex.Message); }
    }

    private void DeleteSelected()
    {
        var path = SelectedProfilePath;
        if (path is null) { SetMessage("Сначала выберите профиль."); return; }
        if (MessageBox.Show(this, "Удалить выбранный профиль?", AppInfo.Name,
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            File.Delete(path);
            writeLog("Удалён профиль: " + Path.GetFileNameWithoutExtension(path));
            RefreshProfiles();
            SetMessage("Профиль удалён.");
        }
        catch (Exception ex) { SetMessage("Не удалось удалить профиль: " + ex.Message); }
    }

    private void RefreshProfiles()
    {
        try
        {
            Directory.CreateDirectory(ProfileDirectory);
            profiles.BeginUpdate();
            profiles.Items.Clear();
            foreach (var file in Directory.EnumerateFiles(ProfileDirectory, "*.json")
                .Select(path => new FileInfo(path)).OrderByDescending(info => info.LastWriteTimeUtc))
            {
                var item = new ListViewItem(Path.GetFileNameWithoutExtension(file.Name)) { Tag = file.FullName };
                item.SubItems.Add(file.LastWriteTime.ToString("g"));
                profiles.Items.Add(item);
            }
            profiles.EndUpdate();
            SetMessage(profiles.Items.Count == 0
                ? "Профилей пока нет. Сохраните параметры или импортируйте JSON."
                : $"Найдено профилей: {profiles.Items.Count}.");
        }
        catch (Exception ex) { SetMessage("Не удалось прочитать список профилей: " + ex.Message); }
    }

    private void SelectPath(string path)
    {
        foreach (ListViewItem item in profiles.Items)
        {
            if (string.Equals(item.Tag as string, path, StringComparison.OrdinalIgnoreCase))
            {
                item.Selected = true;
                item.Focused = true;
                item.EnsureVisible();
                break;
            }
        }
    }

    private void SetMessage(string text) => message.Text = text;
}
